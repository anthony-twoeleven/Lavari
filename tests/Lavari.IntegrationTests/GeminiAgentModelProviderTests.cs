using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using Lavari.Application.Abstractions;
using Lavari.Domain.Errors;
using Lavari.Infrastructure.Integrations;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lavari.IntegrationTests;

public sealed class GeminiAgentModelProviderTests
{
    [Fact]
    public async Task Provider_SendsFunctionDeclarationsAndPreservesMultiTurnParts()
    {
        var toolSchema = Json("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""");
        var request = Request() with
        {
            Contents =
            [
                new AgentModelContent("user", [Json("""{"text":"Find desks"}""")]),
                new AgentModelContent("model",
                [
                    Json("""{"functionCall":{"name":"jobs_search","args":{"query":"desk"},"id":"call-1"},"thoughtSignature":"opaque-signature"}""")
                ]),
                new AgentModelContent("user",
                [
                    Json("""{"functionResponse":{"name":"jobs_search","id":"call-1","response":{"items":[]}}}""")
                ])
            ],
            Tools =
            [
                new AgentToolDefinition
                {
                    Name = "jobs_search",
                    Description = "Search jobs",
                    InputSchema = toolSchema,
                    Permissions = []
                }
            ]
        };
        using var client = new GeminiApiClient("test-key", new StubHandler(async httpRequest =>
        {
            using var body = JsonDocument.Parse(await httpRequest.Content!.ReadAsStringAsync());
            var root = body.RootElement;
            Assert.Equal(2048, root.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
            var declaration = root.GetProperty("tools")[0].GetProperty("functionDeclarations")[0];
            Assert.Equal("jobs_search", declaration.GetProperty("name").GetString());
            Assert.Equal("object", declaration.GetProperty("parametersJsonSchema").GetProperty("type").GetString());
            Assert.Equal("call-1", root.GetProperty("contents")[1].GetProperty("parts")[0]
                .GetProperty("functionCall").GetProperty("id").GetString());
            Assert.Equal("opaque-signature", root.GetProperty("contents")[1].GetProperty("parts")[0]
                .GetProperty("thoughtSignature").GetString());
            Assert.Equal("call-1", root.GetProperty("contents")[2].GetProperty("parts")[0]
                .GetProperty("functionResponse").GetProperty("id").GetString());

            return JsonResponse(
                """{"candidates":[{"finishReason":"STOP","content":{"role":"model","parts":[{"functionCall":{"name":"jobs_search","args":{"query":"desk"},"id":"call-2"},"thoughtSignature":"next-signature"}]}}],"usageMetadata":{"promptTokenCount":23,"candidatesTokenCount":4}}""");
        }));

        var response = await new GeminiAgentModelProvider(client).GenerateAsync(request);
        var call = Assert.Single(response.Calls);
        Assert.Equal("jobs_search", call.Name);
        Assert.Equal("call-2", call.Id);
        Assert.Equal("desk", call.Arguments.GetProperty("query").GetString());
        Assert.Equal("next-signature", response.Content.Parts[0].GetProperty("thoughtSignature").GetString());
        Assert.Null(response.Text);
        Assert.Equal(23, response.InputTokens);
        Assert.Equal(4, response.OutputTokens);
    }

    [Fact]
    public async Task Provider_UsesGenerateContentStructuredJsonConfigurationWithoutTools()
    {
        var schema = Json("""{"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"]}""");
        using var client = new GeminiApiClient("test-key", new StubHandler(async httpRequest =>
        {
            using var body = JsonDocument.Parse(await httpRequest.Content!.ReadAsStringAsync());
            var config = body.RootElement.GetProperty("generationConfig");
            var responseFormat = config.GetProperty("responseFormat").GetProperty("text");
            Assert.Equal("APPLICATION_JSON", responseFormat.GetProperty("mimeType").GetString());
            Assert.Equal("object", responseFormat.GetProperty("schema").GetProperty("type").GetString());
            Assert.False(config.TryGetProperty("responseMimeType", out _));
            Assert.False(config.TryGetProperty("responseJsonSchema", out _));
            Assert.False(body.RootElement.TryGetProperty("tools", out _));
            return JsonResponse("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"{\"answer\":\"ok\"}"}]}}]}""");
        }));

        var response = await new GeminiAgentModelProvider(client).GenerateAsync(Request() with { ResponseSchema = schema });
        Assert.Equal("""{"answer":"ok"}""", response.Text);
        Assert.Empty(response.Calls);
    }

    [Fact]
    public async Task Provider_RejectsOversizedInputsAndStructuredSchemasWithTools()
    {
        using var client = new GeminiApiClient("test-key", new StubHandler(_ =>
            Task.FromResult(JsonResponse("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"ok"}]}}]}"""))));
        var provider = new GeminiAgentModelProvider(client);
        var oversized = Request() with
        {
            Contents = [new AgentModelContent("user", [Json(JsonSerializer.Serialize(new { text = new string('x', 121001) }))])]
        };
        await Assert.ThrowsAsync<ValidationServiceException>(() => provider.GenerateAsync(oversized));

        var toolRequest = Request() with
        {
            ResponseSchema = Json("""{"type":"object"}"""),
            Tools = [new AgentToolDefinition
            {
                Name = "jobs_search",
                Description = "Search jobs",
                InputSchema = Json("""{"type":"object"}"""),
                Permissions = []
            }]
        };
        await Assert.ThrowsAsync<ValidationServiceException>(() => provider.GenerateAsync(toolRequest));
        await Assert.ThrowsAsync<ValidationServiceException>(() =>
            provider.GenerateAsync(Request() with { MaxOutputTokens = 2049 }));
    }

    [Theory]
    [InlineData("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"functionCall":{"name":"unlisted","args":{}}}]}}]}""")]
    [InlineData("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"functionCall":{"name":"jobs_search","args":[]}}]}}]}""")]
    [InlineData("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"functionCall":{"name":"jobs_search","args":{},"id":"same"}},{"functionCall":{"name":"jobs_search","args":{},"id":"same"}}]}}]}""")]
    [InlineData("""{"candidates":[{"finishReason":"STOP","content":{"parts":[{"text":"not json"}]}}]}""")]
    public async Task Provider_RejectsMalformedCallsAndStructuredOutput(string responseBody)
    {
        var request = Request() with
        {
            ResponseSchema = Json("""{"type":"object"}"""),
            Tools = [],
        };
        if (responseBody.Contains("functionCall", StringComparison.Ordinal))
        {
            request = Request() with
            {
                Tools =
                [
                    new AgentToolDefinition
                    {
                        Name = "jobs_search",
                        Description = "Search jobs",
                        InputSchema = Json("""{"type":"object"}"""),
                        Permissions = []
                    }
                ]
            };
        }

        using var client = new GeminiApiClient("test-key", new StubHandler(_ =>
            Task.FromResult(JsonResponse(responseBody))));
        await Assert.ThrowsAsync<ExternalIntegrationServiceException>(() =>
            new GeminiAgentModelProvider(client).GenerateAsync(request));
    }

    private static AgentModelRequest Request() => new()
    {
        Model = "gemini-test",
        SystemInstruction = "Answer carefully.",
        Contents = [new AgentModelContent("user", [Json("""{"text":"Hello"}""")])]
    };

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }
}
