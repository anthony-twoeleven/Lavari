using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lavari.Application.Abstractions;
using Lavari.Application.Services;
using Lavari.Contracts.Agent;
using Lavari.Domain.Errors;
using Lavari.Domain.Money;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lavari.Infrastructure.Agent;

public sealed partial class AgentService(
    LavariDbContext db, ICurrentActorContext actor, ICurrentActorContextScope actorScope,
    IPermissionEvaluator permissions, AgentAuthorization authorization, IIdGenerator ids,
    TimeProvider time, IServiceProvider services, IOptions<AgentOptions> options,
    IAgentAuditContext agentAudit) : IAgentService
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Json)
        ?? throw new ValidationServiceException("The stored agent data is invalid.");

    private Guid RequireUser(string module = ModuleKeys.AgentAssistant, AccessLevel level = AccessLevel.Read)
    {
        permissions.Require(module, level);
        if (actor.IsSystemPrincipal || actor.ActorId is not { } id)
            throw new ForbiddenServiceException("A signed-in user is required.");
        return id;
    }

    public async Task<AgentConversationDto> CreateConversationAsync(CancellationToken ct = default)
    {
        var owner = RequireUser();
        var entity = new AgentConversationEntity { Id = ids.NewId(), OwnerUserId = owner };
        db.AgentConversations.Add(entity);
        await db.SaveChangesAsync(ct);
        return new AgentConversationDto { Id = entity.Id, Title = entity.Title, ConcurrencyToken = entity.ConcurrencyToken };
    }

    public async Task<ImmutableArray<AgentConversationDto>> ListConversationsAsync(CancellationToken ct = default)
    {
        var owner = RequireUser();
        return (await db.AgentConversations.AsNoTracking().Where(c => c.OwnerUserId == owner)
            .OrderByDescending(c => c.UpdatedAtUtc).Take(30)
            .Select(c => new AgentConversationDto { Id = c.Id, Title = c.Title, ConcurrencyToken = c.ConcurrencyToken })
            .ToListAsync(ct)).ToImmutableArray();
    }

    private async Task<AgentConversationEntity> OwnConversationAsync(Guid id, CancellationToken ct)
    {
        var owner = RequireUser();
        return await db.AgentConversations.SingleOrDefaultAsync(c => c.Id == id && c.OwnerUserId == owner, ct)
            ?? throw new NotFoundServiceException("Conversation not found.");
    }

    public async Task<AgentConversationDto> GetConversationAsync(Guid id, CancellationToken ct = default)
    {
        var c = await OwnConversationAsync(id, ct);
        var runs = await db.AgentRuns.AsNoTracking().Where(r => r.ConversationId == id)
            .OrderByDescending(r => r.CreatedAtUtc).Take(30).ToListAsync(ct);
        var result = ImmutableArray.CreateBuilder<AgentRunDto>();
        foreach (var run in runs.OrderBy(r => r.CreatedAtUtc))
            result.Add(await MapRunAsync(run, ct));
        return new AgentConversationDto { Id = c.Id, Title = c.Title, ConcurrencyToken = c.ConcurrencyToken, Runs = result.ToImmutable() };
    }

    public async Task DeleteConversationAsync(Guid id, AgentVersionRequest request, CancellationToken ct = default)
    {
        RequireUser(level: AccessLevel.Delete);
        var c = await OwnConversationAsync(id, ct);
        CheckVersion(c, request.ConcurrencyToken);
        if (await db.AgentRuns.AnyAsync(r => r.ConversationId == id && (r.State == "Queued" || r.State == "Running"), ct))
            throw new ConflictServiceException("Cancel the active run before hiding this conversation.");
        c.DeletedAtUtc = time.GetUtcNow();
        c.DeletedBy = actor.ActorId!.Value.ToString("D");
        await db.SaveChangesAsync(ct);
    }

    public async Task<AgentRunDto> SubmitAsync(Guid conversationId, AgentMessageRequest request, CancellationToken ct = default)
    {
        var owner = RequireUser();
        if (!request.ProviderConsent)
            throw new ValidationServiceException("Confirm consent to send your question and authorized context to Gemini.");
        if (request.ClientRequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.Question) || request.Question.Length > 4000)
            throw new ValidationServiceException("Provide a question of at most 4000 characters and a valid request reference.");
        var settings = options.Value;
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.Model) || settings.MaxModelCalls is < 2 or > 10)
            throw new ExternalIntegrationServiceException("The assistant is not configured.", possibleCause: "Ask an administrator to enable the assistant and review its model and budget.");
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { conversationId, request.Question, request.PageContext }, Json))));
        var current = await authorization.AuthorizeAsync(owner, actor.CorrelationId, $"agent-{request.ClientRequestId:N}", ct: ct);
        using var scoped = actorScope.Use(current);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var c = await db.AgentConversations.SingleOrDefaultAsync(x => x.Id == conversationId && x.OwnerUserId == owner, ct)
            ?? throw new NotFoundServiceException("Conversation not found.");
        var duplicate = await db.AgentRuns.IgnoreQueryFilters().SingleOrDefaultAsync(r =>
            r.InitiatingUserId == owner && r.ClientRequestId == request.ClientRequestId, ct);
        if (duplicate is not null)
        {
            if (duplicate.RequestFingerprint != fingerprint)
                throw new ConflictServiceException("This request reference was already used for another question.");
            await tx.CommitAsync(ct);
            return MapRunHeader(duplicate);
        }
        if (await db.AgentRuns.AnyAsync(r => r.ConversationId == conversationId && (r.State == "Queued" || r.State == "Running"), ct))
            throw new ConflictServiceException("Wait for the current answer or cancel it before sending another message.");
        var context = await ValidateContextAsync(request.PageContext, ct);
        var values = await db.ApplicationVariables.AsNoTracking().Where(v => v.Key.StartsWith("Agent."))
            .ToDictionaryAsync(v => v.Key, v => v.Value, ct);
        if (!values.TryGetValue("Agent.SpendCurrency", out var currency) ||
            !MoneyCents.SupportedTwoDecimalCurrencies.Contains(currency))
            throw new ValidationServiceException("A supported assistant budget currency must be configured.");
        var reservation = Positive(values, "Agent.ReservationCents");
        var daily = Positive(values, "Agent.DailyLimitCents");
        var userDaily = Positive(values, "Agent.UserDailyLimitCents");
        var requests = Positive(values, "Agent.UserDailyRequests");
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var ledger = db.AgentRuns.IgnoreQueryFilters().Where(r => r.BudgetDateUtc == today);
        if (await ledger.AnyAsync(r => r.Currency != currency, ct) ||
            reservation > daily || reservation > userDaily ||
            (await ledger.SumAsync(r => (long?)r.ReservedCents, ct) ?? 0) > daily - reservation ||
            (await ledger.Where(r => r.InitiatingUserId == owner).SumAsync(r => (long?)r.ReservedCents, ct) ?? 0) > userDaily - reservation ||
            await ledger.CountAsync(r => r.InitiatingUserId == owner, ct) >= requests)
            throw new ConflictServiceException("The assistant request or reservation limit has been reached.");
        var run = new AgentRunEntity
        {
            Id = ids.NewId(), ConversationId = c.Id, InitiatingUserId = owner, ClientRequestId = request.ClientRequestId,
            Question = request.Question.Trim(), PageContextJson = JsonSerializer.Serialize(context, Json),
            RequestFingerprint = fingerprint, Model = settings.Model, MaxModelCalls = settings.MaxModelCalls,
            ProviderConsentAtUtc = time.GetUtcNow(), CorrelationId = ids.NewId().ToString("N"),
            BudgetDateUtc = today, Currency = currency, ReservedCents = reservation
        };
        db.AgentRuns.Add(run);
        if (!await db.AgentRuns.AnyAsync(r => r.ConversationId == c.Id, ct))
            c.Title = request.Question.Length <= 80 ? request.Question.Trim() : request.Question[..77].Trim() + "...";
        AddTrace(run, "Run", "submit", "Queued");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return MapRunHeader(run);
    }

    internal async Task<AgentPageContextDto?> ValidateContextAsync(AgentPageContextDto? context, CancellationToken ct)
    {
        if (context is null) return null;
        if (string.IsNullOrWhiteSpace(context.PageKind) || context.PageKind.Length > 40 || context.ActiveSection?.Length > 60)
            throw new ValidationServiceException("Invalid page context.");
        // IDs are hints, never authority; reject mismatched or inaccessible context.
        var registry = services.GetRequiredService<IAgentToolRegistry>();
        foreach (var (kind, id) in new[] { ("client", context.ClientId), ("job", context.JobId),
            ("job_line_item", context.FocusedLineItemId), ("product", context.ProductId), ("supplier", context.SupplierId) })
            if (id.HasValue) await registry.HydrateAsync(kind, id.Value, ct);
        if (context.JobId.HasValue && context.ClientId.HasValue &&
            !await db.Jobs.AnyAsync(j => j.Id == context.JobId && j.ClientId == context.ClientId, ct))
            throw new ValidationServiceException("The page context's job and client do not match.");
        if (context.FocusedLineItemId.HasValue &&
            !await db.JobLineItems.AnyAsync(i => i.Id == context.FocusedLineItemId && i.JobId == context.JobId, ct))
            throw new ValidationServiceException("The selected item is not on the context job.");
        return context;
    }

    public async Task<AgentRunDto> GetRunAsync(Guid id, CancellationToken ct = default)
    {
        var owner = RequireUser();
        var run = await db.AgentRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id && r.InitiatingUserId == owner &&
            r.Conversation.DeletedAtUtc == null, ct) ?? throw new NotFoundServiceException("Run not found.");
        return await MapRunAsync(run, ct);
    }

    public async Task<AgentRunDto> CancelAsync(Guid id, CancellationToken ct = default)
    {
        var owner = RequireUser();
        var run = await db.AgentRuns.SingleOrDefaultAsync(r => r.Id == id && r.InitiatingUserId == owner, ct)
            ?? throw new NotFoundServiceException("Run not found.");
        if (run.State is "Queued" or "Running")
        {
            run.State = "Cancelled";
            run.ClaimId = null;
            AddTrace(run, "Run", "cancel", "Cancelled");
            await db.SaveChangesAsync(ct);
        }
        return MapRunHeader(run);
    }

    internal void AddTrace(AgentRunEntity run, string kind, string name, string outcome,
        string? errorCode = null, Guid? planId = null, int? input = null, int? output = null)
        => db.AgentTraces.Add(new AgentTraceEntity { Id = ids.NewId(), RunId = run.Id, Kind = kind,
            Name = name, Outcome = outcome, ErrorCode = errorCode, PlanId = planId, CorrelationId = run.CorrelationId,
            OccurredAtUtc = time.GetUtcNow(), InputTokens = input, OutputTokens = output });

    internal void AddFailure(AgentRunEntity run, string category, string message)
        => db.AgentFailures.Add(new AgentFailureEntity { Id = ids.NewId(), RunId = run.Id,
            Category = category, Message = message.Length > 500 ? message[..500] : message });

    private static long Positive(IReadOnlyDictionary<string, string> values, string key)
        => values.TryGetValue(key, out var value) && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
           number is > 0 and <= MoneyCents.MaxSafeJsInteger ? number :
           throw new ValidationServiceException("Configure valid positive assistant budget values.");

    internal static void CheckVersion(AuditableSoftDeletableEntity entity, string? version)
    {
        if (string.IsNullOrWhiteSpace(version) || entity.ConcurrencyToken != version)
            throw new ConflictServiceException("This record changed. Reload and review it again.");
    }

    internal static AgentRunDto MapRunHeader(AgentRunEntity r) => new()
    {
        Id = r.Id, ConversationId = r.ConversationId, State = r.State, Question = r.Question,
        CorrelationId = r.CorrelationId, CreatedAtUtc = r.CreatedAtUtc, Model = r.Model,
        InputTokens = r.InputTokens, OutputTokens = r.OutputTokens, ReservedCents = r.ReservedCents,
        Currency = r.Currency, ErrorCode = r.ErrorCode, ErrorMessage = r.ErrorMessage
    };
}
