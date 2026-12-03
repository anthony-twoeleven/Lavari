using System.Collections.Frozen;
using Lavari.Application.Abstractions;
using Lavari.Application.Services;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Lavari.Infrastructure.Agent;

public sealed class AgentAuthorization(LavariDbContext db, IAuthService auth)
{
    public const string PrincipalEmail = "agent-assistant@system.lavari.local";
    public const string RoleName = "Agent Assistant Service";

    public static readonly FrozenDictionary<string, AccessLevel> MaximumGrants = new Dictionary<string, AccessLevel>
    {
        [ModuleKeys.AgentAssistant] = AccessLevel.Alter,
        [ModuleKeys.LlmAdministration] = AccessLevel.Read,
        [ModuleKeys.Clients] = AccessLevel.Read,
        [ModuleKeys.JobGroups] = AccessLevel.Read,
        [ModuleKeys.Jobs] = AccessLevel.Delete,
        [ModuleKeys.JobLineItems] = AccessLevel.Delete,
        [ModuleKeys.Procurement] = AccessLevel.Delete,
        [ModuleKeys.ImageLibrary] = AccessLevel.Delete,
        [ModuleKeys.ProductCatalog] = AccessLevel.Read,
        [ModuleKeys.Suppliers] = AccessLevel.Read,
        [ModuleKeys.JobDates] = AccessLevel.Read,
        [ModuleKeys.TimeTracking] = AccessLevel.Read,
        [ModuleKeys.Quotes] = AccessLevel.Read,
        [ModuleKeys.Invoices] = AccessLevel.Read,
        [ModuleKeys.FinancialForecasting] = AccessLevel.Read
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public async Task<ICurrentActorContext> AuthorizeAsync(Guid userId, string correlationId,
        string sessionId, AccessLevel assistantLevel = AccessLevel.Read, CancellationToken ct = default)
    {
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId && u.IsActive && !u.IsSystemPrincipal, ct)
            ?? throw new ForbiddenServiceException("The initiating user is no longer authorized.");
        var userGrants = await auth.LoadEffectivePermissionsAsync(user.Id, ct);
        Require(userGrants, ModuleKeys.AgentAssistant, assistantLevel);
        Require(userGrants, ModuleKeys.LlmAdministration, AccessLevel.Read);
        var service = await AuthorizeServiceAsync(correlationId, sessionId, ct);
        var serviceGrants = service.EffectivePermissions;
        Require(serviceGrants, ModuleKeys.AgentAssistant, assistantLevel);
        Require(serviceGrants, ModuleKeys.LlmAdministration, AccessLevel.Read);
        var effective = ModuleKeys.All.ToFrozenDictionary(key => key,
            key => (AccessLevel)Math.Min((int)userGrants.GetValueOrDefault(key), (int)serviceGrants.GetValueOrDefault(key)),
            StringComparer.Ordinal);
        return new AgentActor(service.ActorId!.Value, correlationId, sessionId, effective);
    }

    public async Task<ICurrentActorContext> AuthorizeServiceAsync(string correlationId, string sessionId, CancellationToken ct = default)
    {
        var principal = await db.Users.AsNoTracking().SingleOrDefaultAsync(u =>
            u.NormalizedEmail == PrincipalEmail.ToUpperInvariant() && u.IsActive && u.IsSystemPrincipal, ct)
            ?? throw new ForbiddenServiceException("The assistant service is not authorized.");
        var serviceGrants = await auth.LoadEffectivePermissionsAsync(principal.Id, ct);
        if (await db.UserRoles.AnyAsync(ur => ur.UserId == principal.Id && ur.Role.IsFullAccess, ct) ||
            serviceGrants.Any(g => g.Value > MaximumGrants.GetValueOrDefault(g.Key, AccessLevel.None)))
            throw new ForbiddenServiceException("The assistant service permissions exceed its approved scope.");
        Require(serviceGrants, ModuleKeys.AgentAssistant, AccessLevel.Read);
        Require(serviceGrants, ModuleKeys.LlmAdministration, AccessLevel.Read);
        return new AgentActor(principal.Id, correlationId, sessionId, serviceGrants);
    }

    public static void Require(IReadOnlyDictionary<string, AccessLevel> grants, string module, AccessLevel level)
    {
        if (!PermissionRegistry.Satisfies(grants, module, level))
            throw new ForbiddenServiceException("The assistant does not have permission for this operation.");
    }

    private sealed class AgentActor(Guid id, string correlationId, string sessionId,
        IReadOnlyDictionary<string, AccessLevel> grants) : ICurrentActorContext
    {
        public bool IsAuthenticated => true;
        public bool IsSystemPrincipal => true;
        public Guid? ActorId => id;
        public string ActorDisplayName => "Lavari AI Assistant";
        public string CorrelationId => correlationId;
        public string EditingSessionId => sessionId;
        public bool IsFullAccess => false;
        public IReadOnlyDictionary<string, AccessLevel> EffectivePermissions => grants;
    }
}

public sealed class AgentAuditContext : IAgentAuditContext
{
    public Guid? InitiatingUserId { get; private set; }
    public Guid? ActionId { get; private set; }

    public IDisposable Use(Guid initiatingUserId, Guid actionId)
    {
        var scope = new Scope(this, InitiatingUserId, ActionId);
        InitiatingUserId = initiatingUserId;
        ActionId = actionId;
        return scope;
    }

    private sealed class Scope(AgentAuditContext owner, Guid? user, Guid? action) : IDisposable
    {
        public void Dispose()
        {
            owner.InitiatingUserId = user;
            owner.ActionId = action;
        }
    }
}

public sealed class AgentOptions
{
    public bool Enabled { get; set; }
    public string Model { get; set; } = string.Empty;
    public int MaxModelCalls { get; set; } = 6;
}
