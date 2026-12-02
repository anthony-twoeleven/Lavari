using System.Text.Json;
using Lavari.Application.Abstractions;
using Lavari.Domain.Errors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lavari.Infrastructure.Integrations;

internal sealed class GeminiTextProvider : IGenerativeTextProvider
{
    private const int MaxResponseBytes = 131072;
    private readonly GeminiApiClient _client;
    private readonly ILogger<GeminiTextProvider> _logger;

    public GeminiTextProvider(GeminiApiClient client)
        : this(client, NullLogger<GeminiTextProvider>.Instance)
    {
    }

    public GeminiTextProvider(GeminiApiClient client, ILogger<GeminiTextProvider> logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task<GenerativeTextResponse> GenerateAsync(GenerativeTextRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SystemInstruction) || request.SystemInstruction.Length > 8000 ||
            string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 121000 ||
            (request.ResponseSchema.HasValue && request.ResponseSchema.Value.ValueKind != JsonValueKind.Object) ||
            request.MaxOutputTokens is < 1 or > 2048)
            throw new ValidationServiceException("Invalid AI generation request.");

        object generationConfig = request.ResponseSchema.HasValue
            ? new
            {
                maxOutputTokens = request.MaxOutputTokens,
                responseFormat = new { text = new { mimeType = "APPLICATION_JSON", schema = request.ResponseSchema.Value } }
            }
            : new { maxOutputTokens = request.MaxOutputTokens };
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = request.SystemInstruction } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = request.Input } } } },
            generationConfig
        };

        try
        {
            using var document = await _client.GenerateAsync(request.Model, body, MaxResponseBytes, ct);
            var root = document.RootElement;
            var parts = GeminiApiClient.GetCandidateParts(root);
            if (parts.GetArrayLength() != 1 || !parts[0].TryGetProperty("text", out var textElement) ||
                textElement.ValueKind != JsonValueKind.String)
                throw GeminiApiClient.Failure();
            var text = textElement.GetString();
            if (string.IsNullOrWhiteSpace(text) || text.Length > 20000)
                throw GeminiApiClient.Failure();

            return new GenerativeTextResponse
            {
                Text = text,
                InputTokens = GeminiApiClient.ReadTokens(root, "promptTokenCount"),
                OutputTokens = GeminiApiClient.ReadTokens(root, "candidatesTokenCount"),
                ReasoningTokens = GeminiApiClient.ReadTokens(root, "thoughtsTokenCount"),
                TotalTokens = GeminiApiClient.ReadTokens(root, "totalTokenCount")
            };
        }
        catch (InvalidOperationException ex)
        {
            var failure = GeminiApiClient.Failure(externalExceptionType: ex.GetType().Name);
            LogFailure(failure, ex.GetType().Name);
            throw failure;
        }
        catch (ExternalIntegrationServiceException ex)
        {
            LogFailure(ex, ex.GetType().Name);
            throw;
        }
    }

    private void LogFailure(ExternalIntegrationServiceException exception, string? exceptionType)
        => ExternalServiceLogging.LogFailure(
            _logger, "Gemini", "GenerateText",
            exception.FailureClassification,
            statusCode: exception.StatusCode,
            exceptionType: exception.ExternalExceptionType ?? exceptionType);
}
