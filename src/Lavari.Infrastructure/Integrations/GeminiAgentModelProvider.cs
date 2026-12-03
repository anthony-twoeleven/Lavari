using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lavari.Application.Abstractions;
using Lavari.Domain.Errors;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lavari.Infrastructure.Integrations;

internal sealed partial class GeminiAgentModelProvider : IAgentModelProvider
{
    private const int MaxContentsCharacters = 121000;
    private const int MaxSystemInstructionCharacters = 8000;
    private const int MaxResponseBytes = 131072;
    private const int MaxTextCharacters = 20000;
    private const int MaxCalls = 32;

    private readonly GeminiApiClient _client;
    private readonly ILogger<GeminiAgentModelProvider> _logger;

    public GeminiAgentModelProvider(GeminiApiClient client)
        : this(client, NullLogger<GeminiAgentModelProvider>.Instance)
    {
    }

    public GeminiAgentModelProvider(
        GeminiApiClient client,
        ILogger<GeminiAgentModelProvider> logger)
    {
        _client = client;
        _logger = logger;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionNamePattern();

    public async Task<AgentModelResponse> GenerateAsync(AgentModelRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        var body = CreateRequestBody(request);
        try
        {
            using var document = await _client.GenerateAsync(request.Model, body, MaxResponseBytes, ct);
            return ParseResponse(document.RootElement, request);
        }
        catch (InvalidOperationException ex)
        {
            var failure = GeminiApiClient.Failure(externalExceptionType: ex.GetType().Name);
            LogFailure(failure, ex.GetType().Name);
            throw failure;
        }
        catch (ExternalIntegrationServiceException ex)
        {
            LogFailure(ex, ex.ExternalExceptionType ?? ex.GetType().Name);
            throw;
        }
    }

    private static void ValidateRequest(AgentModelRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SystemInstruction) ||
            request.SystemInstruction.Length > MaxSystemInstructionCharacters ||
            request.Contents.IsDefaultOrEmpty ||
            request.MaxOutputTokens is < 1 or > 2048 ||
            (request.ResponseSchema.HasValue &&
             (request.ResponseSchema.Value.ValueKind != JsonValueKind.Object || !request.Tools.IsEmpty)))
            throw new ValidationServiceException("Invalid AI generation request.");

        long contentsCharacters = 0;
        foreach (var content in request.Contents)
        {
            if (content.Role is not ("user" or "model") || content.Parts.IsDefaultOrEmpty)
                throw new ValidationServiceException("Invalid AI conversation content.");

            contentsCharacters += content.Role.Length;
            foreach (var part in content.Parts)
            {
                if (part.ValueKind != JsonValueKind.Object)
                    throw new ValidationServiceException("Invalid AI conversation content.");
                contentsCharacters += part.GetRawText().Length;
                if (contentsCharacters > MaxContentsCharacters)
                    throw new ValidationServiceException("AI conversation content exceeded the configured limit.");
            }
        }

        if (contentsCharacters > MaxContentsCharacters)
            throw new ValidationServiceException("AI conversation content exceeded the configured limit.");

        if (request.Tools.IsDefault || request.Tools.Length > MaxCalls)
            throw new ValidationServiceException("Invalid AI tool declarations.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in request.Tools)
        {
            if (tool is null ||
                string.IsNullOrEmpty(tool.Name) ||
                !FunctionNamePattern().IsMatch(tool.Name) ||
                string.IsNullOrWhiteSpace(tool.Description) ||
                tool.Description.Length > 1024 ||
                tool.InputSchema.ValueKind != JsonValueKind.Object ||
                !names.Add(tool.Name))
                throw new ValidationServiceException("Invalid AI tool declarations.");
        }
    }

    private static object CreateRequestBody(AgentModelRequest request)
    {
        var body = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["systemInstruction"] = new
            {
                parts = new[] { new { text = request.SystemInstruction } }
            },
            ["contents"] = request.Contents.Select(content => new
            {
                role = content.Role,
                parts = content.Parts
            }).ToArray(),
            ["generationConfig"] = request.ResponseSchema.HasValue
                ? new
                {
                    maxOutputTokens = request.MaxOutputTokens,
                    responseFormat = new
                    {
                        text = new
                        {
                            mimeType = "APPLICATION_JSON",
                            schema = request.ResponseSchema.Value
                        }
                    }
                }
                : new
                {
                    maxOutputTokens = request.MaxOutputTokens
                }
        };

        if (!request.Tools.IsEmpty)
        {
            body["tools"] = new[]
            {
                new
                {
                    functionDeclarations = request.Tools.Select(tool => new
                    {
                        name = tool.Name,
                        description = tool.Description,
                        parametersJsonSchema = tool.InputSchema
                    }).ToArray()
                }
            };
        }

        return body;
    }

    private static AgentModelResponse ParseResponse(JsonElement root, AgentModelRequest request)
    {
        var parts = GeminiApiClient.GetCandidateParts(root);
        if (parts.GetArrayLength() is 0 or > MaxCalls)
            throw GeminiApiClient.Failure();

        var calls = ImmutableArray.CreateBuilder<AgentFunctionCall>();
        var text = new StringBuilder();
        var callIds = new HashSet<string>(StringComparer.Ordinal);
        var knownTools = request.Tools.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var hasRecognizedOutput = false;

        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
                throw GeminiApiClient.Failure();

            if (part.TryGetProperty("text", out var textPart))
            {
                if (textPart.ValueKind != JsonValueKind.String)
                    throw GeminiApiClient.Failure();

                var partText = textPart.GetString();
                var separatorLength = text.Length > 0 ? Environment.NewLine.Length : 0;
                if (partText is null || text.Length + separatorLength + partText.Length > MaxTextCharacters)
                    throw GeminiApiClient.Failure();
                if (partText.Length > 0)
                {
                    if (text.Length > 0)
                        text.AppendLine();
                    text.Append(partText);
                    hasRecognizedOutput = true;
                }
            }

            if (!part.TryGetProperty("functionCall", out var functionCall))
                continue;
            if (functionCall.ValueKind != JsonValueKind.Object ||
                !functionCall.TryGetProperty("name", out var nameElement) ||
                nameElement.ValueKind != JsonValueKind.String ||
                !functionCall.TryGetProperty("args", out var arguments) ||
                arguments.ValueKind != JsonValueKind.Object)
                throw GeminiApiClient.Failure();

            var name = nameElement.GetString();
            if (name is null || !FunctionNamePattern().IsMatch(name) ||
                !knownTools.Contains(name) || calls.Count >= MaxCalls)
                throw GeminiApiClient.Failure();

            string? id = null;
            if (functionCall.TryGetProperty("id", out var idElement))
            {
                if (idElement.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(id = idElement.GetString()) ||
                    id.Length > 256 || !callIds.Add(id))
                    throw GeminiApiClient.Failure();
            }

            calls.Add(new AgentFunctionCall(name, arguments.Clone(), id));
            hasRecognizedOutput = true;
        }

        if (!hasRecognizedOutput || calls.Count > 0 && request.Tools.IsEmpty)
            throw GeminiApiClient.Failure();

        var resultText = text.Length == 0 ? null : text.ToString();
        if (request.ResponseSchema.HasValue &&
            (resultText is null || !IsValidJson(resultText)))
            throw GeminiApiClient.Failure();

        return new AgentModelResponse
        {
            Content = new AgentModelContent("model", parts.EnumerateArray().Select(part => part.Clone()).ToImmutableArray()),
            Calls = calls.ToImmutable(),
            Text = resultText,
            InputTokens = GeminiApiClient.ReadTokens(root, "promptTokenCount"),
            OutputTokens = GeminiApiClient.ReadTokens(root, "candidatesTokenCount")
        };
    }

    private static bool IsValidJson(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind != JsonValueKind.Undefined;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void LogFailure(ExternalIntegrationServiceException exception, string? exceptionType)
        => ExternalServiceLogging.LogFailure(
            _logger, "Gemini", "GenerateAgentResponse",
            exception.FailureClassification,
            statusCode: exception.StatusCode,
            exceptionType: exception.ExternalExceptionType ?? exceptionType);
}
