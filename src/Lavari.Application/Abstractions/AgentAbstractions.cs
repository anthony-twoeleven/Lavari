using System.Collections.Immutable;
using System.Text.Json;
using Lavari.Contracts.Agent;
using Lavari.Contracts.Business;
using Lavari.Domain.Security;

namespace Lavari.Application.Abstractions;

public interface IAgentModelProvider
{
    Task<AgentModelResponse> GenerateAsync(AgentModelRequest request, CancellationToken ct = default);
}

public sealed record AgentModelRequest
{
    public required string Model { get; init; }
    public required string SystemInstruction { get; init; }
    public required ImmutableArray<AgentModelContent> Contents { get; init; }
    public ImmutableArray<AgentToolDefinition> Tools { get; init; } = [];
    public JsonElement? ResponseSchema { get; init; }
    public int MaxOutputTokens { get; init; } = 2048;
}

// Parts are provider-neutral JSON text, functionCall/functionResponse, and opaque
// thoughtSignature fields; preserve model parts unchanged during a tool cycle.
public sealed record AgentModelContent(string Role, ImmutableArray<JsonElement> Parts);
public sealed record AgentFunctionCall(string Name, JsonElement Arguments, string? Id = null);
public sealed record AgentModelResponse
{
    public required AgentModelContent Content { get; init; }
    public required ImmutableArray<AgentFunctionCall> Calls { get; init; }
    public string? Text { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
}

public sealed record AgentPermission(string ModuleKey, AccessLevel Level);
public sealed record AgentToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required JsonElement InputSchema { get; init; }
    public required ImmutableArray<AgentPermission> Permissions { get; init; }
    public bool ProposesAction { get; init; }
}

public sealed record AgentSource(string EntityType, Guid EntityId, string Version);
public sealed record AgentToolResult
{
    public required JsonElement Data { get; init; }
    public ImmutableArray<AgentSource> Sources { get; init; } = [];
    public ImmutableArray<string> ExternalUrls { get; init; } = [];
    public Guid? PlanId { get; init; }
}

public interface IAgentToolRegistry
{
    ImmutableArray<AgentToolDefinition> Definitions { get; }
    Task<AgentToolResult> ExecuteAsync(Guid runId, string name, JsonElement arguments, CancellationToken ct = default);
    Task<AgentEntityDto> HydrateAsync(string entityType, Guid id, CancellationToken ct = default);
}

public interface IAgentService
{
    Task<AgentConversationDto> CreateConversationAsync(CancellationToken ct = default);
    Task<ImmutableArray<AgentConversationDto>> ListConversationsAsync(CancellationToken ct = default);
    Task<AgentConversationDto> GetConversationAsync(Guid id, CancellationToken ct = default);
    Task DeleteConversationAsync(Guid id, AgentVersionRequest request, CancellationToken ct = default);
    Task<AgentRunDto> SubmitAsync(Guid conversationId, AgentMessageRequest request, CancellationToken ct = default);
    Task<AgentRunDto> GetRunAsync(Guid id, CancellationToken ct = default);
    Task<AgentRunDto> CancelAsync(Guid id, CancellationToken ct = default);
    Task<AgentPlanDto> ProposeTransferAsync(Guid runId, AgentTransferRequest request, CancellationToken ct = default);
    Task<AgentPlanDto> ProposeJobAsync(Guid runId, UpsertJobRequest request, CancellationToken ct = default);
    Task<AgentPlanDto> ProposeLineItemAsync(Guid runId, AgentLineItemRequest request, CancellationToken ct = default);
    Task<AgentPlanDto> ProposeProcurementAsync(Guid runId, AgentProcurementRequest request, CancellationToken ct = default);
    Task<AgentPlanDto> GetPlanAsync(Guid id, CancellationToken ct = default);
    Task<AgentPlanDto> ApproveAsync(Guid id, AgentVersionRequest request, CancellationToken ct = default);
    Task<AgentPlanDto> RejectAsync(Guid id, AgentVersionRequest request, CancellationToken ct = default);
    Task<AgentPlanDto> RevertAsync(Guid id, AgentVersionRequest request, CancellationToken ct = default);
    Task<AgentRevertPreviewDto> PreviewRevertAsync(Guid id, CancellationToken ct = default);
    Task<ImmutableArray<AgentRunDto>> ListRunsAsync(int page = 1, CancellationToken ct = default);
    Task<ImmutableArray<AgentTraceDto>> GetTraceAsync(Guid runId, CancellationToken ct = default);
    Task<ImmutableArray<AgentFailureDto>> ListFailuresAsync(int page = 1, CancellationToken ct = default);
    Task<ImmutableArray<AgentGuidanceDto>> ListGuidanceAsync(bool includeDeleted = false, CancellationToken ct = default);
    Task<AgentGuidanceDto> SaveGuidanceAsync(Guid? id, AgentGuidanceRequest request, CancellationToken ct = default);
    Task SetGuidanceDeletedAsync(Guid id, bool deleted, AgentVersionRequest request, CancellationToken ct = default);
}

public interface IAgentRunProcessor
{
    Task<bool> ProcessNextAsync(CancellationToken ct = default);
}

public interface IAgentAuditContext
{
    Guid? InitiatingUserId { get; }
    Guid? ActionId { get; }
    IDisposable Use(Guid initiatingUserId, Guid actionId);
}
