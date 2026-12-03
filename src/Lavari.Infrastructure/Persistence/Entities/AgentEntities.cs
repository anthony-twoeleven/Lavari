namespace Lavari.Infrastructure.Persistence.Entities;

public sealed class AgentConversationEntity : AuditableSoftDeletableEntity
{
    public Guid OwnerUserId { get; set; }
    [ExcludeFromAudit] public string Title { get; set; } = "New conversation";
}

public sealed class AgentRunEntity : AuditableSoftDeletableEntity
{
    public Guid ConversationId { get; set; }
    public AgentConversationEntity Conversation { get; set; } = null!;
    public Guid InitiatingUserId { get; set; }
    public Guid ClientRequestId { get; set; }
    [ExcludeFromAudit] public string Question { get; set; } = string.Empty;
    [ExcludeFromAudit] public string RequestFingerprint { get; set; } = string.Empty;
    [ExcludeFromAudit] public string PageContextJson { get; set; } = "null";
    [ExcludeFromAudit] public string? ResponseJson { get; set; }
    [ExcludeFromAudit] public string SourcesJson { get; set; } = "[]";
    public string RequiredModulesJson { get; set; } = "[]";
    public string AppliedGuidanceJson { get; set; } = "[]";
    public string State { get; set; } = "Queued";
    public string Model { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public DateTimeOffset ProviderConsentAtUtc { get; set; }
    public DateOnly BudgetDateUtc { get; set; }
    public string Currency { get; set; } = "AUD";
    public long ReservedCents { get; set; }
    public int MaxModelCalls { get; set; }
    public int ModelCalls { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public Guid? ClaimId { get; set; }
    public DateTimeOffset? ClaimExpiresAtUtc { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed class AgentActionPlanEntity : AuditableSoftDeletableEntity
{
    public Guid RunId { get; set; }
    public AgentRunEntity Run { get; set; } = null!;
    public Guid InitiatingUserId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string State { get; set; } = "Proposed";
    public string Summary { get; set; } = string.Empty;
    [ExcludeFromAudit] public string RequestJson { get; set; } = "{}";
    [ExcludeFromAudit] public string PreviewJson { get; set; } = "{}";
    [ExcludeFromAudit] public string BeforeJson { get; set; } = "{}";
    [ExcludeFromAudit] public string AfterJson { get; set; } = "{}";
    public DateTimeOffset ExpiresAtUtc { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public DateTimeOffset? ApprovedAtUtc { get; set; }
    public Guid? RevertedByUserId { get; set; }
    public DateTimeOffset? RevertedAtUtc { get; set; }
    public string? RevertReason { get; set; }
    public string? ErrorMessage { get; set; }
}

public sealed class AgentTraceEntity : IAppendOnlyEntity
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public AgentRunEntity Run { get; set; } = null!;
    public Guid? PlanId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public string? ErrorCode { get; set; }
    public string CorrelationId { get; set; } = string.Empty;
    public DateTimeOffset OccurredAtUtc { get; set; }
    public int? InputTokens { get; set; }
    public int? OutputTokens { get; set; }
}

public sealed class AgentFailureEntity : AuditableSoftDeletableEntity
{
    public Guid RunId { get; set; }
    public AgentRunEntity Run { get; set; } = null!;
    public string Category { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string State { get; set; } = "New";
    public Guid? GuidanceId { get; set; }
}

public sealed class AgentGuidanceEntity : AuditableSoftDeletableEntity
{
    public string Title { get; set; } = string.Empty;
    public string Instruction { get; set; } = string.Empty;
    public string ModuleKey { get; set; } = string.Empty;
    public Guid? JobId { get; set; }
    public bool IsActive { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public DateTimeOffset? ApprovedAtUtc { get; set; }
    public Guid? SourceFailureId { get; set; }
}
