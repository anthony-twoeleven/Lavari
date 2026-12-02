using Lavari.Application.Abstractions;
using Lavari.Application.Services;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Lavari.Infrastructure.Integrations;

// Rechecks both the initiating user and least-privilege supplier media processor principal at execution boundaries.
public sealed class SupplierMediaAuthorization(LavariDbContext db, IAuthService auth)
{
    private static readonly IReadOnlyDictionary<string, AccessLevel> MaxServiceGrants =
        new Dictionary<string, AccessLevel>(StringComparer.Ordinal)
        {
            [ModuleKeys.Clients] = AccessLevel.Read,
            [ModuleKeys.Jobs] = AccessLevel.Alter,
            [ModuleKeys.JobLineItems] = AccessLevel.Alter,
            [ModuleKeys.ProductCatalog] = AccessLevel.Read,
            [ModuleKeys.ImageLibrary] = AccessLevel.Alter
        };

    public async Task VerifyInitiatingUserAsync(
        Guid initiatingUserId,
        Guid clientId,
        Guid jobId,
        Guid? productId,
        CancellationToken ct = default)
    {
        var userActive = await db.Users.AsNoTracking()
            .AnyAsync(u => u.Id == initiatingUserId && u.IsActive && !u.IsSystemPrincipal, ct);
        if (!userActive)
        {
            throw Denied();
        }

        var userGrants = await auth.LoadEffectivePermissionsAsync(initiatingUserId, ct);
        Require(userGrants, ModuleKeys.ImageLibrary, AccessLevel.Alter);
        Require(userGrants, ModuleKeys.JobLineItems, AccessLevel.Alter);
        Require(userGrants, ModuleKeys.Jobs, AccessLevel.Read);
        Require(userGrants, ModuleKeys.Clients, AccessLevel.Read);
        if (productId.HasValue)
        {
            Require(userGrants, ModuleKeys.ProductCatalog, AccessLevel.Read);
        }

        var jobMatchesClient = await db.Jobs.AsNoTracking()
            .AnyAsync(j => j.Id == jobId && j.ClientId == clientId &&
                db.Clients.Any(c => c.Id == j.ClientId) &&
                db.JobGroups.Any(g => g.Id == j.JobGroupId && g.ClientId == j.ClientId), ct);
        if (!jobMatchesClient)
        {
            throw new NotFoundServiceException("Associated job is no longer active.");
        }
    }

    public async Task VerifyProductInitiatingUserAsync(Guid initiatingUserId, CancellationToken ct = default)
    {
        var userActive = await db.Users.AsNoTracking()
            .AnyAsync(u => u.Id == initiatingUserId && u.IsActive && !u.IsSystemPrincipal, ct);
        if (!userActive)
        {
            throw Denied();
        }

        var userGrants = await auth.LoadEffectivePermissionsAsync(initiatingUserId, ct);
        Require(userGrants, ModuleKeys.SupplierCapture, AccessLevel.Alter);
        Require(userGrants, ModuleKeys.ProductCatalog, AccessLevel.Alter);
        Require(userGrants, ModuleKeys.ImageLibrary, AccessLevel.Alter);
    }

    public async Task<ICurrentActorContext> AuthorizeServicePrincipalAsync(
        string correlationId,
        string editingSessionId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(correlationId) || correlationId.Length > 128)
        {
            throw new ValidationServiceException("A valid operation reference is required.");
        }

        var normalized = DatabaseSeeder.SupplierMediaPrincipalEmail.ToUpperInvariant();
        var principal = await db.Users.AsNoTracking()
            .Where(u => u.NormalizedEmail == normalized && u.IsActive && u.IsSystemPrincipal)
            .Select(u => new { u.Id, u.DisplayName })
            .SingleOrDefaultAsync(ct);
        if (principal is null)
        {
            throw Denied();
        }

        var serviceGrants = await auth.LoadEffectivePermissionsAsync(principal.Id, ct);
        foreach (var (module, required) in MaxServiceGrants)
        {
            Require(serviceGrants, module, required);
        }

        if (serviceGrants.Any(grant =>
            grant.Value > (MaxServiceGrants.TryGetValue(grant.Key, out var maxLevel) ? maxLevel : AccessLevel.None)))
        {
            throw Denied();
        }

        return new SupplierMediaActorContext(principal.Id, principal.DisplayName, correlationId, editingSessionId, serviceGrants);
    }

    private static void Require(IReadOnlyDictionary<string, AccessLevel> grants, string module, AccessLevel level)
    {
        if (!PermissionRegistry.Satisfies(grants, module, level))
        {
            throw Denied();
        }
    }

    private static ForbiddenServiceException Denied() => new(
        "Background supplier image import is not authorized.",
        possibleCause: "Check the initiating user's and supplier media processor service's permissions.");

    private sealed class SupplierMediaActorContext(
        Guid id,
        string name,
        string correlationId,
        string editingSessionId,
        IReadOnlyDictionary<string, AccessLevel> grants) : ICurrentActorContext
    {
        public bool IsAuthenticated => true;
        public bool IsSystemPrincipal => true;
        public Guid? ActorId => id;
        public string ActorDisplayName => name;
        public string CorrelationId => correlationId;
        public string EditingSessionId => editingSessionId;
        public bool IsFullAccess => false;
        public IReadOnlyDictionary<string, AccessLevel> EffectivePermissions => grants;
    }
}
