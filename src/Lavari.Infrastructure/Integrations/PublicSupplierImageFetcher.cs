using System.Net;
using System.Net.Sockets;
using Lavari.Application.Abstractions;
using Lavari.Domain.Errors;
using Lavari.Infrastructure.Media;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lavari.Infrastructure.Integrations;

internal sealed class PublicSupplierImageFetcher : ISupplierImageFetcher
{
    private const int MaxImageBytes = SkiaImageProcessingService.MaxRawUploadBytes;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly HttpClient SharedClient = PublicSupplierPageFetcher.CreatePublicPinnedClient();
    private static readonly HashSet<string> AllowedMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/jpg",
        "image/png",
        "image/webp",
        "application/octet-stream"
    };

    private readonly HttpMessageInvoker _client;
    private readonly ILogger<PublicSupplierImageFetcher> _logger;

    public PublicSupplierImageFetcher(ILogger<PublicSupplierImageFetcher> logger)
        : this(SharedClient, logger)
    {
    }

    internal PublicSupplierImageFetcher(HttpMessageInvoker client)
        : this(client, NullLogger<PublicSupplierImageFetcher>.Instance)
    {
    }

    internal PublicSupplierImageFetcher(
        HttpMessageInvoker client,
        ILogger<PublicSupplierImageFetcher> logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task<FetchedSupplierImage> FetchImageAsync(Uri imageUri, CancellationToken ct = default)
    {
        if (imageUri is null || !PublicSupplierPageFetcher.IsSafePublicImageUri(imageUri))
        {
            throw new ValidationServiceException(
                "Only public HTTP(S) supplier image URLs on default ports without credentials or private tokens can be imported.",
                ErrorCodes.InvalidImageUpload);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, imageUri);
        request.Headers.UserAgent.ParseAdd("LavariSupplierImageImport/1.0");
        request.Headers.Accept.ParseAdd("image/webp,image/png,image/jpeg,*/*;q=0.1");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using var response = await _client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;

            if (statusCode is >= 300 and < 400)
            {
                ExternalServiceLogging.LogFailure(
                    _logger, "SupplierImage", "FetchImage", "redirect_rejected",
                    statusCode, level: LogLevel.Warning);
                throw new ValidationServiceException(
                    "Supplier image URL redirected; redirects are not followed for security.",
                    ErrorCodes.InvalidImageUpload);
            }

            if (statusCode is 400 or 401 or 403 or 404 or 410 or 451)
            {
                ExternalServiceLogging.LogFailure(
                    _logger, "SupplierImage", "FetchImage", "http_status",
                    statusCode, level: LogLevel.Warning);
                throw new ValidationServiceException(
                    $"Supplier image could not be retrieved (HTTP {statusCode}).",
                    ErrorCodes.InvalidImageUpload);
            }

            if (!response.IsSuccessStatusCode)
            {
                ExternalServiceLogging.LogFailure(
                    _logger, "SupplierImage", "FetchImage", "http_status", statusCode);
                throw new ExternalIntegrationServiceException(
                    $"Supplier image host returned HTTP {statusCode}.",
                    possibleCause: "The supplier host may be temporarily unavailable; import will retry automatically.");
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType) && !AllowedMediaTypes.Contains(mediaType))
            {
                ExternalServiceLogging.LogFailure(
                    _logger, "SupplierImage", "FetchImage", "unsupported_content_type",
                    statusCode, level: LogLevel.Warning);
                throw new ValidationServiceException(
                    $"Unsupported supplier image content type '{mediaType}'. Only static JPEG, PNG, and WebP images are allowed.",
                    ErrorCodes.InvalidImageUpload);
            }

            if (response.Content.Headers.ContentLength > MaxImageBytes)
            {
                ExternalServiceLogging.LogFailure(
                    _logger, "SupplierImage", "FetchImage", "response_too_large",
                    statusCode, level: LogLevel.Warning);
                throw new ValidationServiceException(
                    "Supplier image exceeds the maximum supported size (25 MB).",
                    ErrorCodes.InvalidImageUpload);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) != 0)
            {
                if (buffer.Length + read > MaxImageBytes)
                {
                    ExternalServiceLogging.LogFailure(
                        _logger, "SupplierImage", "FetchImage", "response_too_large",
                        statusCode, level: LogLevel.Warning);
                    throw new ValidationServiceException(
                        "Supplier image exceeds the maximum supported size (25 MB).",
                        ErrorCodes.InvalidImageUpload);
                }
                await buffer.WriteAsync(chunk.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
            }

            if (buffer.Length == 0)
            {
                ExternalServiceLogging.LogFailure(
                    _logger, "SupplierImage", "FetchImage", "empty_response",
                    statusCode, level: LogLevel.Warning);
                throw new ValidationServiceException(
                    "Supplier image response was empty.",
                    ErrorCodes.InvalidImageUpload);
            }

            return new FetchedSupplierImage(buffer.ToArray(), mediaType);
        }
        catch (ValidationServiceException)
        {
            throw;
        }
        catch (ExternalIntegrationServiceException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            ExternalServiceLogging.LogFailure(_logger, "SupplierImage", "FetchImage", "timeout");
            throw new ExternalIntegrationServiceException(
                "Timed out while retrieving the supplier image.",
                possibleCause: "The supplier host did not respond in time; import will retry automatically.");
        }
        catch (HttpRequestException ex)
        {
            ExternalServiceLogging.LogFailure(
                _logger, "SupplierImage", "FetchImage", "transport",
                exceptionType: ex.GetType().Name);
            throw new ExternalIntegrationServiceException(
                "Could not retrieve the supplier image from the remote host.",
                possibleCause: "The supplier host may be unreachable or resolved to a non-public address.",
                technicalDetails: ex.GetType().Name);
        }
        catch (SocketException ex)
        {
            ExternalServiceLogging.LogFailure(
                _logger, "SupplierImage", "FetchImage", "transport",
                exceptionType: ex.GetType().Name);
            throw new ExternalIntegrationServiceException(
                "Could not retrieve the supplier image from the remote host.",
                possibleCause: "The supplier host may be unreachable or resolved to a non-public address.",
                technicalDetails: ex.GetType().Name);
        }
        catch (IOException ex)
        {
            ExternalServiceLogging.LogFailure(
                _logger, "SupplierImage", "FetchImage", "response_read",
                exceptionType: ex.GetType().Name);
            throw new ExternalIntegrationServiceException(
                "Connection failed while downloading the supplier image.",
                possibleCause: "A transient network error occurred; import will retry automatically.",
                technicalDetails: ex.GetType().Name);
        }
    }
}
