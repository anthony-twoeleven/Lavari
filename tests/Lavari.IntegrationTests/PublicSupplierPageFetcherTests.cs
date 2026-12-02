using System.Net;
using System.Net.Http.Headers;
using Lavari.Domain.Errors;
using Lavari.Infrastructure.Integrations;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lavari.IntegrationTests;

public sealed class PublicSupplierPageFetcherTests
{
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Levels.Add(logLevel);
            Messages.Add(formatter(state, exception));
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    [Fact]
    public void ExtractProductText_RemovesActiveMarkupAndRetainsProductAndImageDetails()
    {
        const string imageUrl = "https://supplier.example/images/magnus.jpg?width=600";
        const string html = """
            <html><head><title>Ignored page title</title><script>private script content</script></head>
            <body><h1>Magnus Console Table</h1><p>RRP AUD $2,275.00</p>
            <div>Porcelain top &amp; timber frame</div>
            <img src="/images/magnus.jpg?width=600">
            <img src="https://images.example.test/private.jpg?token=secret"></body></html>
            """;

        var text = PublicSupplierPageFetcher.ExtractProductText(html, new Uri("https://supplier.example/products/magnus"));

        Assert.Contains("Magnus Console Table", text);
        Assert.Contains("RRP AUD $2,275.00", text);
        Assert.Contains("Porcelain top & timber frame", text);
        Assert.Contains(imageUrl, text);
        Assert.DoesNotContain("private script content", text);
        Assert.DoesNotContain("Ignored page title", text);
        Assert.DoesNotContain("token=secret", text);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("::1", false)]
    [InlineData("fc00::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    public void IsPublicAddress_RejectsPrivateAndSpecialDestinations(string value, bool expected)
        => Assert.Equal(expected, PublicSupplierPageFetcher.IsPublicAddress(IPAddress.Parse(value)));

    [Theory]
    [InlineData("https://supplier.example:8443/img.jpg")]
    [InlineData("https://user:pass@supplier.example/img.jpg")]
    [InlineData("https://supplier.example/img.jpg?access_token=abc")]
    [InlineData("https://supplier.example/img.jpg#frag")]
    [InlineData("file:///etc/passwd")]
    public async Task PublicSupplierImageFetcher_RejectsUnsafeUrls(string url)
    {
        using var client = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var fetcher = new PublicSupplierImageFetcher(client);
        await Assert.ThrowsAsync<ValidationServiceException>(() => fetcher.FetchImageAsync(new Uri(url)));
    }

    [Fact]
    public async Task PublicSupplierImageFetcher_ClassifiesRedirectsUnsupportedTypesAndTransientErrors()
    {
        using var redirectClient = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)));
        await Assert.ThrowsAsync<ValidationServiceException>(() =>
            new PublicSupplierImageFetcher(redirectClient).FetchImageAsync(new Uri("https://supplier.example/a.jpg")));

        using var svgClient = new HttpClient(new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/svg+xml");
            return resp;
        }));
        await Assert.ThrowsAsync<ValidationServiceException>(() =>
            new PublicSupplierImageFetcher(svgClient).FetchImageAsync(new Uri("https://supplier.example/a.svg")));

        using var notFoundClient = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        await Assert.ThrowsAsync<ValidationServiceException>(() =>
            new PublicSupplierImageFetcher(notFoundClient).FetchImageAsync(new Uri("https://supplier.example/missing.jpg")));

        using var unavailableClient = new HttpClient(new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        await Assert.ThrowsAsync<ExternalIntegrationServiceException>(() =>
            new PublicSupplierImageFetcher(unavailableClient).FetchImageAsync(new Uri("https://supplier.example/busy.jpg")));

        using var okClient = new HttpClient(new StubHttpHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xFF, 0xD8, 0xFF]) };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            return resp;
        }));
        var fetched = await new PublicSupplierImageFetcher(okClient).FetchImageAsync(new Uri("https://supplier.example/ok.jpg"));
        Assert.Equal("image/jpeg", fetched.ContentType);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, fetched.Bytes);
    }

    [Fact]
    public async Task PublicSupplierImageFetcher_LogsSafeFailureMetadata()
    {
        var logger = new CapturingLogger<PublicSupplierImageFetcher>();
        using var client = new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var fetcher = new PublicSupplierImageFetcher(client, logger);

        await Assert.ThrowsAsync<ExternalIntegrationServiceException>(() =>
            fetcher.FetchImageAsync(new Uri("https://supplier.example/private-path-secret.jpg")));

        var log = Assert.Single(logger.Messages);
        Assert.Equal(LogLevel.Error, Assert.Single(logger.Levels));
        Assert.Contains("Service=SupplierImage", log);
        Assert.Contains("StatusCode=503", log);
        Assert.DoesNotContain("private-path-secret", log);
    }

    [Fact]
    public async Task PublicSupplierPageFetcher_LogsSafeFailureMetadata()
    {
        var logger = new CapturingLogger<PublicSupplierPageFetcher>();
        using var client = new HttpClient(new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var fetcher = new PublicSupplierPageFetcher(client, logger);

        await Assert.ThrowsAsync<ExternalIntegrationServiceException>(() =>
            fetcher.FetchTextAsync(new Uri("https://supplier.example/private-path-secret")));

        var log = Assert.Single(logger.Messages);
        Assert.Equal(LogLevel.Error, Assert.Single(logger.Levels));
        Assert.Contains("Service=SupplierPage", log);
        Assert.Contains("StatusCode=503", log);
        Assert.DoesNotContain("private-path-secret", log);
    }
}
