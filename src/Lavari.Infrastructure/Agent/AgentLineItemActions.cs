using System.Collections.Immutable;
using System.Text.Json;
using Lavari.Application.Abstractions;
using Lavari.Application.Services;
using Lavari.Contracts.Agent;
using Lavari.Contracts.Business;
using Lavari.Domain.Errors;
using Lavari.Domain.Money;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Persistence.Entities;
using Lavari.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Lavari.Infrastructure.Agent;

public sealed partial class AgentService
{
    public async Task<AgentPlanDto> ProposeLineItemAsync(Guid runId, AgentLineItemRequest request, CancellationToken ct = default)
    {
        var run = await RunForPlanAsync(runId, ct);
        var snapshot = await LineItemSnapshotAsync(request, ct);
        var kind = request.LineItemId.HasValue ? "UpdateLineItem" : "AddLineItem";
        var plan = new AgentActionPlanEntity
        {
            Id = ids.NewId(), RunId = runId, InitiatingUserId = run.InitiatingUserId, Kind = kind,
            Summary = $"{(request.LineItemId.HasValue ? "Update" : "Add")} line item {request.Item.Title}.",
            RequestJson = JsonSerializer.Serialize(request, Json), BeforeJson = JsonSerializer.Serialize(snapshot, Json),
            PreviewJson = JsonSerializer.Serialize(new
            {
                Before = snapshot.SourceItemJson is null ? null : Read<UpsertJobLineItemRequest>(snapshot.SourceItemJson),
                After = request.Item,
                Warning = "Review every field and all old/new amounts. This changes only the job item. Catalog records, orders, payments and issued documents are unchanged; financial drafts may need review."
            }, Json), ExpiresAtUtc = time.GetUtcNow().AddMinutes(15)
        };
        await SavePlanAsync(run, plan, ct);
        return MapPlan(plan);
    }

    public async Task<AgentPlanDto> ProposeProcurementAsync(Guid runId, AgentProcurementRequest request, CancellationToken ct = default)
    {
        var run = await RunForPlanAsync(runId, ct);
        var snapshot = await ProcurementSnapshotAsync(request, ct);
        var plan = new AgentActionPlanEntity
        {
            Id = ids.NewId(), RunId = runId, InitiatingUserId = run.InitiatingUserId, Kind = "UpdateProcurement",
            Summary = "Update the line item's procurement indicators.",
            RequestJson = JsonSerializer.Serialize(request, Json), BeforeJson = JsonSerializer.Serialize(snapshot, Json),
            PreviewJson = JsonSerializer.Serialize(new
            {
                Before = snapshot.ProcurementJson is null ? null : Read<UpdateLineItemProcurementRequest>(snapshot.ProcurementJson),
                After = request.State, Warning = "This records indicators only; it never orders goods, sends messages or creates a payment."
            }, Json), ExpiresAtUtc = time.GetUtcNow().AddMinutes(15)
        };
        await SavePlanAsync(run, plan, ct);
        return MapPlan(plan);
    }

    private async Task<PlanSnapshot> JobSnapshotAsync(Guid jobId, CancellationToken ct)
    {
        permissions.Require(ModuleKeys.Jobs, AccessLevel.Alter);
        permissions.Require(ModuleKeys.Clients, AccessLevel.Read);
        permissions.Require(ModuleKeys.JobGroups, AccessLevel.Read);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct)
            ?? throw new NotFoundServiceException("Job not found.");
        var group = await db.JobGroups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == job.JobGroupId && g.ClientId == job.ClientId, ct)
            ?? throw new ConflictServiceException("The job's group is inactive.");
        var client = await db.Clients.AsNoTracking().SingleOrDefaultAsync(c => c.Id == job.ClientId, ct)
            ?? throw new ConflictServiceException("The job's client is inactive.");
        return new PlanSnapshot { SourceJobId = job.Id, SourceJobVersion = job.ConcurrencyToken,
            ClientId = client.Id, ClientVersion = client.ConcurrencyToken, GroupId = group.Id, GroupVersion = group.ConcurrencyToken };
    }

    private async Task<PlanSnapshot> LineItemSnapshotAsync(AgentLineItemRequest request, CancellationToken ct)
    {
        permissions.Require(ModuleKeys.JobLineItems, AccessLevel.Alter);
        var snapshot = await JobSnapshotAsync(request.JobId, ct);
        var item = request.Item ?? throw new ValidationServiceException("Provide line item details.");
        ProductAndLineItemService.ValidateLineItemRequest(item);
        if (item.Title.Length > 500 || item.Description?.Length > 4000 || item.Notes?.Length > 4000 ||
            item.RequirementsNote?.Length > 4000 || item.RoomOrArea?.Length > 200 || item.Unit?.Length > 50 ||
            item.QuantityMilli > MoneyCents.MaxSafeJsInteger || item.SourceImageUrls.Count != 0 ||
            item.LeaseId.HasValue || item.FencingVersion.HasValue)
            throw new ValidationServiceException("Use bounded item fields; supplier fetching and client lease hints are not accepted in agent plans.");
        if (item.ClientId.HasValue && item.ClientId != snapshot.ClientId)
            throw new ValidationServiceException("The line item's client does not match its job.");
        if (item.ProductId.HasValue || item.ProductVariantId.HasValue)
        {
            permissions.Require(ModuleKeys.ProductCatalog, AccessLevel.Read);
            if (!item.ProductId.HasValue || !await db.Products.AnyAsync(p => p.Id == item.ProductId, ct) ||
                (item.ProductVariantId.HasValue && !await db.ProductVariants.AnyAsync(v => v.Id == item.ProductVariantId && v.ProductId == item.ProductId, ct)))
                throw new ValidationServiceException("Select an active product and a matching variant.");
        }
        if (item.ImageAssetId.HasValue)
        {
            permissions.Require(ModuleKeys.ImageLibrary, AccessLevel.Alter);
            await services.GetRequiredService<IImageLibraryService>().ReadImageBytesAsync(item.ImageAssetId.Value, true, ct);
        }
        if (!request.LineItemId.HasValue) return snapshot;
        var existing = await db.JobLineItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == request.LineItemId && i.JobId == request.JobId, ct)
            ?? throw new NotFoundServiceException("Line item not found on the selected job.");
        CheckVersion(existing, item.ConcurrencyToken);
        return snapshot with
        {
            SourceItemId = existing.Id, SourceVersion = existing.ConcurrencyToken, SourceQuantity = existing.QuantityMilli,
            SourceItemJson = JsonSerializer.Serialize(ItemRequest(existing), Json),
            SourceAttributesJson = existing.SelectedAttributesJson,
            FinancialVersions = (await db.LineItemFinancialLinks.Where(l => l.JobLineItemId == existing.Id).OrderBy(l => l.Id)
                .Select(l => l.Id + ":" + l.ConcurrencyToken).ToListAsync(ct)).ToImmutableArray()
        };
    }

    private async Task<PlanSnapshot> ProcurementSnapshotAsync(AgentProcurementRequest request, CancellationToken ct)
    {
        permissions.Require(ModuleKeys.JobLineItems, AccessLevel.Read);
        permissions.Require(ModuleKeys.Procurement, AccessLevel.Alter);
        if (request.State is null || request.State.ProcurementNotes?.Length > 2000 ||
            request.State.UnavailableReason?.Length > 2000 ||
            (request.State.IsUnavailable && string.IsNullOrWhiteSpace(request.State.UnavailableReason)) ||
            request.State.LeaseId.HasValue || request.State.FencingVersion.HasValue)
            throw new ValidationServiceException("Provide valid indicators and an unavailability reason when required.");
        var item = await db.JobLineItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == request.LineItemId, ct)
            ?? throw new NotFoundServiceException("Line item not found.");
        var snapshot = await JobSnapshotAsync(item.JobId, ct);
        var current = await db.LineItemProcurements.AsNoTracking().SingleOrDefaultAsync(p => p.JobLineItemId == item.Id, ct);
        if (current is null && await db.LineItemProcurements.IgnoreQueryFilters().AnyAsync(p => p.JobLineItemId == item.Id, ct))
            throw new ConflictServiceException("The procurement indicators were deleted. Restore them through an authorized reviewed workflow before proposing an update.");
        if (current is not null) CheckVersion(current, request.State.ConcurrencyToken);
        else if (request.State.ConcurrencyToken is not null) throw new ConflictServiceException("The procurement state changed.");
        return snapshot with { SourceItemId = item.Id, SourceVersion = item.ConcurrencyToken,
            SourceQuantity = item.QuantityMilli, ProcurementId = current?.Id, ProcurementVersion = current?.ConcurrencyToken,
            ProcurementJson = current is null ? null : JsonSerializer.Serialize(ProcurementRequest(current), Json) };
    }

    private static UpsertJobLineItemRequest ItemRequest(JobLineItemEntity source) => new()
    {
        ProductId = source.ProductId, ProductVariantId = source.ProductVariantId,
        Title = source.Title, Description = source.Description, RoomOrArea = source.RoomOrArea, SourceUrl = source.SourceUrl,
        Sku = source.Sku, SelectedAttributes = Read<ProductAttributeDto[]>(source.SelectedAttributesJson),
        RequirementsNote = source.RequirementsNote, QuantityMilli = source.QuantityMilli, Unit = source.Unit,
        Currency = source.Currency, CostCents = source.CostCents, RrpCents = source.RrpCents,
        UnitSellPriceCents = source.UnitSellPriceCents, ImageAssetId = source.ImageAssetId, Notes = source.Notes, SortOrder = source.SortOrder
    };

    private static void ApplyItem(JobLineItemEntity item, UpsertJobLineItemRequest request)
    {
        var normalized = request with
        {
            Title = request.Title.Trim(), Description = request.Description?.Trim(), RoomOrArea = request.RoomOrArea?.Trim(),
            SourceUrl = request.SourceUrl?.Trim(),
            Sku = ProductAndLineItemService.NormalizeSku(request.Sku) ??
                ProductAndLineItemService.NormalizeSku(ProductAndLineItemService.LegacySku(request.SelectedAttributes)),
            RequirementsNote = request.RequirementsNote?.Trim(),
            Unit = string.IsNullOrWhiteSpace(request.Unit) ? "ea" : request.Unit.Trim(),
            Currency = MoneyCents.NormalizeAndValidateCurrency(request.Currency), Notes = request.Notes?.Trim()
        };
        AssignItem(item, normalized, JsonSerializer.Serialize(ProductAndLineItemService.WithoutLegacySku(request.SelectedAttributes), Json));
    }

    private static void AssignItem(JobLineItemEntity item, UpsertJobLineItemRequest request, string attributesJson)
    {
        item.ProductId = request.ProductId; item.ProductVariantId = request.ProductVariantId;
        item.Title = request.Title; item.Description = request.Description;
        item.RoomOrArea = request.RoomOrArea; item.SourceUrl = request.SourceUrl; item.Sku = request.Sku;
        item.SelectedAttributesJson = attributesJson;
        item.RequirementsNote = request.RequirementsNote; item.QuantityMilli = request.QuantityMilli;
        item.Unit = request.Unit; item.Currency = request.Currency;
        item.CostCents = request.CostCents; item.RrpCents = request.RrpCents; item.UnitSellPriceCents = request.UnitSellPriceCents;
        item.ImageAssetId = request.ImageAssetId; item.Notes = request.Notes; item.SortOrder = request.SortOrder;
    }

    private static UpdateLineItemProcurementRequest ProcurementRequest(LineItemProcurementEntity p) => new()
    {
        IsProcured = p.IsProcured, IsUnavailable = p.IsUnavailable, ProcurementNotes = p.ProcurementNotes,
        UnavailableReason = p.UnavailableReason, EstimatedArrivalDate = p.EstimatedArrivalDate
    };

    private static void ApplyProcurement(LineItemProcurementEntity p, UpdateLineItemProcurementRequest request)
    {
        p.IsProcured = request.IsProcured; p.IsUnavailable = request.IsUnavailable;
        p.ProcurementNotes = request.ProcurementNotes?.Trim(); p.UnavailableReason = request.UnavailableReason?.Trim();
        p.EstimatedArrivalDate = request.EstimatedArrivalDate;
    }

    private async Task<PlanSnapshot> ApplyLineActionAsync(AgentActionPlanEntity plan, PlanSnapshot before, CancellationToken ct)
    {
        if (plan.Kind == "UpdateProcurement")
        {
            var request = Read<AgentProcurementRequest>(plan.RequestJson);
            var p = await db.LineItemProcurements.SingleOrDefaultAsync(p => p.JobLineItemId == request.LineItemId, ct);
            if (p is null)
            {
                p = new LineItemProcurementEntity { Id = ids.NewId(), JobLineItemId = request.LineItemId };
                db.LineItemProcurements.Add(p);
            }
            ApplyProcurement(p, request.State);
            return new PlanSnapshot { SourceItemId = request.LineItemId, SourceQuantity = before.SourceQuantity,
                CreatedProcurementId = before.ProcurementId.HasValue ? null : p.Id, ProcurementId = p.Id };
        }
        var itemRequest = Read<AgentLineItemRequest>(plan.RequestJson);
        var item = itemRequest.LineItemId.HasValue ? await db.JobLineItems.SingleAsync(i => i.Id == itemRequest.LineItemId, ct) :
            new JobLineItemEntity { Id = ids.NewId(), JobId = itemRequest.JobId };
        if (!itemRequest.LineItemId.HasValue) db.JobLineItems.Add(item);
        ApplyItem(item, itemRequest.Item);
        var after = new PlanSnapshot { SourceItemId = itemRequest.LineItemId, CreatedItemId = itemRequest.LineItemId.HasValue ? null : item.Id,
            SourceQuantity = before.SourceQuantity, TargetJobId = item.JobId };
        if (!itemRequest.LineItemId.HasValue && item.ImageAssetId.HasValue)
        {
            var association = new ImageAssociationEntity { Id = ids.NewId(), ImageAssetId = item.ImageAssetId.Value,
                JobId = item.JobId, ClientId = before.ClientId, JobLineItemId = item.Id, AssociationType = Lavari.Contracts.Common.ImageAssociationType.JobLineItem };
            db.ImageAssociations.Add(association);
            after = after with { CreatedAssociationIds = [association.Id] };
        }
        return after;
    }
}
