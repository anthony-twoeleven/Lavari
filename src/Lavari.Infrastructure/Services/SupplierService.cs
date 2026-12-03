using Lavari.Application.Abstractions;
using Lavari.Application.Services;
using Lavari.Contracts.Admin;
using Lavari.Contracts.Business;
using Lavari.Contracts.Caching;
using Lavari.Contracts.Common;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace Lavari.Infrastructure.Services;

public sealed class SupplierService(
    LavariDbContext db,
    ICurrentActorContext actor,
    IPermissionEvaluator permissions,
    IAppCacheService cache,
    TimeProvider time,
    IIdGenerator ids,
    IRealtimeNotifier notifier) : ISupplierService
{
    public async Task<PagedResult<SupplierDto>> ListAsync(PagedRequest request, CancellationToken ct = default)
    {
        permissions.Require(ModuleKeys.Suppliers, request.IncludeDeleted ? AccessLevel.Delete : AccessLevel.Read);
        var query = (request.IncludeDeleted ? db.Suppliers.IgnoreQueryFilters() : db.Suppliers).AsNoTracking();
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var search = request.Search.Trim().ToLowerInvariant();
            query = query.Where(s => s.Name.ToLower().Contains(search) ||
                (s.Contacts != null && s.Contacts.ToLower().Contains(search)) ||
                (s.Address != null && s.Address.ToLower().Contains(search)));
        }
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(s => s.Name).ThenBy(s => s.Id)
            .Skip(Offset(request)).Take(request.NormalizedPageSize).ToListAsync(ct);
        return Page(rows.Select(Map).ToArray(), total, request);
    }

    public async Task<SupplierDto> CreateAsync(UpsertSupplierRequest request, CancellationToken ct = default)
    {
        permissions.Require(ModuleKeys.Suppliers, AccessLevel.Alter);
        Validate(request);
        var entity = new SupplierEntity { Id = ids.NewId() };
        Apply(entity, request);
        db.Suppliers.Add(entity);
        await db.SaveChangesAsync(ct);
        await ChangedAsync(entity.Id, "supplier.created", ct);
        return Map(entity);
    }

    public async Task<SupplierDto> UpdateAsync(Guid id, UpsertSupplierRequest request, CancellationToken ct = default)
    {
        permissions.Require(ModuleKeys.Suppliers, AccessLevel.Alter);
        Validate(request);
        var entity = await db.Suppliers.FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new NotFoundServiceException("Supplier not found.");
        CheckToken(entity, request.ConcurrencyToken);
        Apply(entity, request);
        await db.SaveChangesAsync(ct);
        await ChangedAsync(id, "supplier.updated", ct);
        return Map(entity);
    }

    public async Task SoftDeleteAsync(Guid id, string concurrencyToken, CancellationToken ct = default)
    {
        permissions.Require(ModuleKeys.Suppliers, AccessLevel.Delete);
        var entity = await db.Suppliers.FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new NotFoundServiceException("Supplier not found.");
        CheckToken(entity, concurrencyToken);
        entity.DeletedAtUtc = time.GetUtcNow();
        entity.DeletedBy = actor.ActorId?.ToString("D") ?? "system";
        await db.SaveChangesAsync(ct);
        await ChangedAsync(id, "supplier.deleted", ct);
    }

    public async Task RestoreAsync(Guid id, string concurrencyToken, CancellationToken ct = default)
    {
        permissions.Require(ModuleKeys.Suppliers, AccessLevel.Delete);
        var entity = await db.Suppliers.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new NotFoundServiceException("Supplier not found.");
        CheckToken(entity, concurrencyToken);
        if (!entity.IsDeleted) throw new ConflictServiceException("Supplier is not deleted.");
        entity.DeletedAtUtc = null;
        entity.DeletedBy = null;
        await db.SaveChangesAsync(ct);
        await ChangedAsync(id, "supplier.restored", ct);
    }

    public async Task<PagedResult<SupplierProductDto>> ListProductsAsync(Guid supplierId, PagedRequest request, CancellationToken ct = default)
    {
        permissions.Require(ModuleKeys.Suppliers, AccessLevel.Read);
        permissions.Require(ModuleKeys.ProductCatalog, AccessLevel.Read);
        if (!await db.Suppliers.AnyAsync(s => s.Id == supplierId, ct))
            throw new NotFoundServiceException("Supplier not found.");
        var query = db.Products.AsNoTracking().Where(p => p.SupplierId == supplierId);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Skip(Offset(request)).Take(request.NormalizedPageSize)
            .Select(p => new SupplierProductDto { Id = p.Id, Name = p.Name, ConcurrencyToken = p.ConcurrencyToken })
            .ToListAsync(ct);
        return Page(rows, total, request);
    }

    public async Task SetProductSupplierAsync(Guid productId, SetProductSupplierRequest request, CancellationToken ct = default)
    {
        permissions.Require(ModuleKeys.Suppliers, AccessLevel.Read);
        permissions.Require(ModuleKeys.ProductCatalog, AccessLevel.Alter);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var product = await db.Products.FirstOrDefaultAsync(p => p.Id == productId, ct)
            ?? throw new NotFoundServiceException("Product not found.");
        CheckToken(product, request.ConcurrencyToken);
        if (request.SupplierId.HasValue && !await db.Suppliers.AnyAsync(s => s.Id == request.SupplierId.Value, ct))
            throw new ConflictServiceException("The selected supplier is inactive or does not exist.", ErrorCodes.ParentInactive);
        product.SupplierId = request.SupplierId;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        cache.InvalidateScope(CacheScope.ForModule(ModuleKeys.ProductCatalog));
        await notifier.NotifyRecordChangedAsync(ModuleKeys.ProductCatalog, "Product", productId, "product.updated", ct);
    }

    public async Task<SupplierProductMatchesDto> ListProductMatchesAsync(Guid supplierId, int offset, int pageSize, CancellationToken ct = default)
    {
        permissions.Require(ModuleKeys.Suppliers, AccessLevel.Read);
        permissions.Require(ModuleKeys.ProductCatalog, AccessLevel.Read);
        const int batchSize = 200;
        const int maxScanned = 2000;
        if (offset < 0 || offset > int.MaxValue - maxScanned)
            throw new ValidationServiceException("Invalid match search offset.");
        pageSize = Math.Clamp(pageSize, 1, 100);
        var supplier = await db.Suppliers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == supplierId, ct)
            ?? throw new NotFoundServiceException("Supplier not found.");
        var matches = new List<SupplierProductMatchDto>(pageSize);
        if (string.IsNullOrWhiteSpace(supplier.Links)) return new SupplierProductMatchesDto { Items = matches };
        var candidates = db.Products.AsNoTracking()
            .Where(p => p.SupplierId == null && p.SupplierUrl != null)
            .OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Select(p => new { p.Id, p.Name, p.SupplierUrl, p.ConcurrencyToken });
        var cursor = offset;
        while (cursor - offset < maxScanned)
        {
            var rows = await candidates.Skip(cursor).Take(batchSize).ToListAsync(ct);
            for (var index = 0; index < rows.Count; index++)
            {
                var product = rows[index];
                if (!SupplierUrlMatcher.Matches(supplier.Links, product.SupplierUrl)) continue;
                matches.Add(new SupplierProductMatchDto
                {
                    Id = product.Id, Name = product.Name, SupplierUrl = product.SupplierUrl!, ConcurrencyToken = product.ConcurrencyToken
                });
                if (matches.Count == pageSize)
                    return new SupplierProductMatchesDto
                    {
                        Items = matches,
                        NextOffset = index + 1 < rows.Count || rows.Count == batchSize ? cursor + index + 1 : null
                    };
            }
            cursor += rows.Count;
            if (rows.Count < batchSize) return new SupplierProductMatchesDto { Items = matches };
        }
        return new SupplierProductMatchesDto { Items = matches, NextOffset = cursor };
    }

    public async Task<PagedResult<AuditEntryDto>> HistoryAsync(Guid id, PagedRequest request, CancellationToken ct = default)
    {
        permissions.Require(ModuleKeys.Suppliers, AccessLevel.Read);
        var supplier = await db.Suppliers.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw new NotFoundServiceException("Supplier not found.");
        if (supplier.IsDeleted) permissions.Require(ModuleKeys.Suppliers, AccessLevel.Delete);
        var entityId = id.ToString("D");
        var query = db.AuditEntries.AsNoTracking().Where(a => a.EntityType == nameof(SupplierEntity) && a.EntityId == entityId);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(a => a.OccurredAtUtc).ThenByDescending(a => a.Id)
            .Skip(Offset(request)).Take(request.NormalizedPageSize)
            .Select(a => new AuditEntryDto
            {
                Id = a.Id, EntityType = a.EntityType, EntityId = a.EntityId, Operation = a.Operation,
                OccurredAtUtc = a.OccurredAtUtc, ActorId = a.ActorId, ActorDisplayName = a.ActorDisplayName,
                CorrelationId = a.CorrelationId, TransactionId = a.TransactionId, SchemaVersion = a.SchemaVersion,
                BeforeJson = a.BeforeJson, AfterJson = a.AfterJson,
                InitiatingUserId = a.InitiatingUserId, AgentActionId = a.AgentActionId
            }).ToListAsync(ct);
        return Page(rows, total, request);
    }

    private async Task ChangedAsync(Guid id, string eventType, CancellationToken ct)
    {
        cache.InvalidateScope(CacheScope.ForModule(ModuleKeys.Suppliers));
        await notifier.NotifyRecordChangedAsync(ModuleKeys.Suppliers, "Supplier", id, eventType, ct);
    }

    private static void CheckToken(AuditableSoftDeletableEntity entity, string? token)
    {
        if (string.IsNullOrEmpty(token) || !string.Equals(entity.ConcurrencyToken, token, StringComparison.Ordinal))
            throw new ConflictServiceException("The record was modified by another user.");
    }

    private static void Validate(UpsertSupplierRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 200 ||
            request.Name.Contains('\r') || request.Name.Contains('\n'))
            throw new ValidationServiceException("Supplier name is required and must be at most 200 characters on one line.");
        if (request.Address?.Length > 2000 || request.Contacts?.Length > 4000 ||
            request.Notes?.Length > 4000 || request.Links?.Length > 10000)
            throw new ValidationServiceException("Supplier details exceed the allowed length.");
        var links = (request.Links ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (links.Length > 10 || links.Any(link => link.Length > 2000 ||
            !Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(uri.UserInfo)))
            throw new ValidationServiceException("Enter up to 10 absolute HTTP(S) links without credentials, one per line.");
    }

    private static void Apply(SupplierEntity entity, UpsertSupplierRequest request)
    {
        entity.Name = request.Name.Trim();
        entity.Address = request.Address?.Trim();
        entity.Contacts = request.Contacts?.Trim();
        entity.Links = request.Links?.Trim();
        entity.Notes = request.Notes?.Trim();
    }

    private static SupplierDto Map(SupplierEntity s) => new()
    {
        Id = s.Id, Name = s.Name, Address = s.Address, Contacts = s.Contacts, Links = s.Links,
        Notes = s.Notes, ConcurrencyToken = s.ConcurrencyToken, IsDeleted = s.IsDeleted
    };

    private static int Offset(PagedRequest request) =>
        (int)Math.Min((long)(request.NormalizedPage - 1) * request.NormalizedPageSize, int.MaxValue);

    private static PagedResult<T> Page<T>(IReadOnlyList<T> rows, int total, PagedRequest request) => new()
    {
        Items = rows, TotalCount = total, Page = request.NormalizedPage, PageSize = request.NormalizedPageSize
    };
}
