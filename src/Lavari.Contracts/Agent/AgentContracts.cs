using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lavari.Contracts.Business;

namespace Lavari.Contracts.Agent;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentPageContextDto
{
    public string PageKind { get; init; } = "Home";
    public string? ActiveSection { get; init; }
    public Guid? ClientId { get; init; }
    public Guid? JobId { get; init; }
    public Guid? FocusedLineItemId { get; init; }
    public Guid? ProductId { get; init; }
    public Guid? SupplierId { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentResponseDto
{
    public int SchemaVersion { get; init; } = 1;
    public ImmutableArray<AgentBlockDto> Blocks { get; init; } = [];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentBlockDto
{
    public required string Type { get; init; }
    public string? Text { get; init; }
    public string? EntityType { get; init; }
    public Guid? EntityId { get; init; }
    public ImmutableArray<AgentLinkDto> Links { get; init; } = [];
    public ImmutableArray<AgentEntityReferenceDto> Items { get; init; } = [];
    public ImmutableArray<AgentValueDto> Values { get; init; } = [];
    public string? FormKind { get; init; }
    public Guid? PlanId { get; init; }
    // Authoritative data is supplied by the server, never by the model.
    public AgentEntityDto? Entity { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentEntityReferenceDto
{
    public required string EntityType { get; init; }
    public required Guid EntityId { get; init; }
    public AgentEntityDto? Entity { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentLinkDto
{
    public required string Label { get; init; }
    public string? EntityType { get; init; }
    public Guid? EntityId { get; init; }
    public string? Url { get; init; }
}

public sealed record AgentValueDto
{
    public required string Label { get; init; }
    public required string Value { get; init; }
}

public sealed record AgentEntityDto
{
    public required string EntityType { get; init; }
    public required Guid EntityId { get; init; }
    public required string Title { get; init; }
    public required string Url { get; init; }
    public string? Detail { get; init; }
    public string? Version { get; init; }
    public JobLineItemDto? LineItem { get; init; }
    public LineItemProcurementDto? Procurement { get; init; }
}

public sealed record AgentConversationDto
{
    public required Guid Id { get; init; }
    public required string Title { get; init; }
    public required string ConcurrencyToken { get; init; }
    public ImmutableArray<AgentRunDto> Runs { get; init; } = [];
}

public sealed record AgentRunDto
{
    public required Guid Id { get; init; }
    public required Guid ConversationId { get; init; }
    public required string State { get; init; }
    public required string Question { get; init; }
    public AgentResponseDto? Response { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public required string CorrelationId { get; init; }
    public required DateTimeOffset CreatedAtUtc { get; init; }
    public string? Model { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    public long ReservedCents { get; init; }
    public string Currency { get; init; } = "AUD";
    public ImmutableArray<AgentPlanDto> Plans { get; init; } = [];
}

public sealed record AgentMessageRequest
{
    public required Guid ClientRequestId { get; init; }
    public required string Question { get; init; }
    public required bool ProviderConsent { get; init; }
    public AgentPageContextDto? PageContext { get; init; }
}

public sealed record AgentVersionRequest
{
    public required string ConcurrencyToken { get; init; }
    public string? Reason { get; init; }
}

public sealed record AgentPlanDto
{
    public required Guid Id { get; init; }
    public required Guid RunId { get; init; }
    public required string Kind { get; init; }
    public required string State { get; init; }
    public required string Summary { get; init; }
    public required string ConcurrencyToken { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public required JsonElement Preview { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed record AgentRevertPreviewDto
{
    public required Guid PlanId { get; init; }
    public required string ConcurrencyToken { get; init; }
    public required bool CanRevert { get; init; }
    public required JsonElement Preview { get; init; }
    public string? Blocker { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentTransferRequest
{
    public required Guid SourceLineItemId { get; init; }
    public Guid? TargetJobId { get; init; }
    public UpsertJobRequest? NewJob { get; init; }
    public required long QuantityMilli { get; init; }
    public bool CopyProcurementState { get; init; }
    public bool CopyQuoteExclusion { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentLineItemRequest
{
    public required Guid JobId { get; init; }
    public Guid? LineItemId { get; init; }
    public required UpsertJobLineItemRequest Item { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentProcurementRequest
{
    public required Guid LineItemId { get; init; }
    public required UpdateLineItemProcurementRequest State { get; init; }
}

public sealed record AgentTraceDto
{
    public required Guid Id { get; init; }
    public required Guid RunId { get; init; }
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public required string Outcome { get; init; }
    public string? ErrorCode { get; init; }
    public Guid? PlanId { get; init; }
    public required string CorrelationId { get; init; }
    public required DateTimeOffset OccurredAtUtc { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
}

public sealed record AgentFailureDto
{
    public required Guid Id { get; init; }
    public required Guid RunId { get; init; }
    public required string Category { get; init; }
    public required string Message { get; init; }
    public required string ConcurrencyToken { get; init; }
    public required string State { get; init; }
    public Guid? GuidanceId { get; init; }
}

public sealed record AgentGuidanceDto
{
    public required Guid Id { get; init; }
    public required string Title { get; init; }
    public required string Instruction { get; init; }
    public required string ModuleKey { get; init; }
    public Guid? JobId { get; init; }
    public required bool IsActive { get; init; }
    public required bool IsDeleted { get; init; }
    public required string ConcurrencyToken { get; init; }
}

public sealed record AgentGuidanceRequest
{
    public required string Title { get; init; }
    public required string Instruction { get; init; }
    public required string ModuleKey { get; init; }
    public Guid? JobId { get; init; }
    public bool IsActive { get; init; }
    public string? ConcurrencyToken { get; init; }
    public Guid? SourceFailureId { get; init; }
}
