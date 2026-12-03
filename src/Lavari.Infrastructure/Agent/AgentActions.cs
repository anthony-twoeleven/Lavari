using System.Collections.Immutable;
using System.Text.Json;
using Lavari.Application.Abstractions;
using Lavari.Application.Locking;
using Lavari.Application.Services;
using Lavari.Contracts.Agent;
using Lavari.Contracts.Business;
using Lavari.Contracts.Common;
using Lavari.Contracts.Locking;
using Lavari.Domain.Errors;
using Lavari.Domain.Money;
using Lavari.Domain.Security;
using Lavari.Domain.Time;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lavari.Infrastructure.Agent;

public sealed partial class AgentService
{
    private sealed record PlanSnapshot
    {
        public Guid? SourceItemId { get; init; }
        public Guid? SourceJobId { get; init; }
        public Guid? TargetJobId { get; init; }
        public Guid? GroupId { get; init; }
        public Guid? ClientId { get; init; }
        public string? SourceVersion { get; init; }
        public string? SourceJobVersion { get; init; }
        public string? TargetJobVersion { get; init; }
        public string? GroupVersion { get; init; }
        public string? ClientVersion { get; init; }
        public long SourceQuantity { get; init; }
        public string? ProcurementVersion { get; init; }
        public Guid? ProcurementId { get; init; }
        public string? ProcurementJson { get; init; }
        public string? SourceItemJson { get; init; }
        public string? SourceAttributesJson { get; init; }
        public ImmutableArray<string> ImageVersions { get; init; } = [];
        public int ImageAssetCount { get; init; }
        public ImmutableArray<string> FinancialVersions { get; init; } = [];
        public Guid? CreatedItemId { get; init; }
        public string? CreatedItemVersion { get; init; }
        public Guid? CreatedJobId { get; init; }
        public string? CreatedJobVersion { get; init; }
        public Guid? CreatedProcurementId { get; init; }
        public string? CreatedProcurementVersion { get; init; }
        public ImmutableArray<Guid> CreatedAssociationIds { get; init; } = [];
    }

    private async Task<AgentRunEntity> RunForPlanAsync(Guid id, CancellationToken ct)
    {
        permissions.Require(ModuleKeys.AgentAssistant, AccessLevel.Alter);
        var run = await db.AgentRuns.SingleOrDefaultAsync(r => r.Id == id && r.Conversation.DeletedAtUtc == null, ct)
            ?? throw new NotFoundServiceException("Run not found.");
        if ((!actor.IsSystemPrincipal && run.InitiatingUserId != actor.ActorId) ||
            (actor.IsSystemPrincipal && (run.State != "Running" || !run.ClaimId.HasValue)))
            throw new ForbiddenServiceException("This run cannot propose actions.");
        return run;
    }

    public async Task<AgentPlanDto> ProposeTransferAsync(Guid runId, AgentTransferRequest request, CancellationToken ct = default)
    {
        var run = await RunForPlanAsync(runId, ct);
        var snapshot = await TransferSnapshotAsync(request, ct);
        var item = await db.JobLineItems.AsNoTracking().SingleAsync(i => i.Id == request.SourceLineItemId, ct);
        var plan = new AgentActionPlanEntity
        {
            Id = ids.NewId(), RunId = run.Id, InitiatingUserId = run.InitiatingUserId, Kind = "TransferLineItem",
            Summary = $"Reassign {request.QuantityMilli / 1000m:0.###} {item.Unit} of {item.Title} to {(request.NewJob?.Name ?? "the selected job")}.",
            RequestJson = JsonSerializer.Serialize(request, Json), BeforeJson = JsonSerializer.Serialize(snapshot, Json),
            PreviewJson = JsonSerializer.Serialize(new
            {
                SourceLineItemId = item.Id, item.Title, item.Sku, item.SelectedAttributesJson, item.Unit,
                QuantityBeforeMilli = item.QuantityMilli,
                QuantityAfterMilli = checked(item.QuantityMilli - request.QuantityMilli),
                TargetQuantityMilli = request.QuantityMilli, request.TargetJobId, request.NewJob,
                item.Currency, item.CostCents, item.RrpCents, item.UnitSellPriceCents,
                request.CopyProcurementState, PreservesImageReferences = snapshot.ImageAssetCount,
                Warning = "This reassigns a quantity, not a stock purchase. Unit prices, attributes, requirements and notes are copied exactly. Issued quotes, invoices, orders, receipts and payments are never copied or changed. Review room, availability and pricing for the target job.",
                IssuedDocumentWarning = snapshot.FinancialVersions.Length > 0
                    ? "The source has financial links. Issued snapshots stay unchanged; review requoting and invoice corrections separately." : null
            }, Json),
            ExpiresAtUtc = time.GetUtcNow().AddMinutes(15)
        };
        await SavePlanAsync(run, plan, ct);
        return MapPlan(plan);
    }

    public async Task<AgentPlanDto> ProposeJobAsync(Guid runId, UpsertJobRequest request, CancellationToken ct = default)
    {
        var run = await RunForPlanAsync(runId, ct);
        var snapshot = await NewJobSnapshotAsync(request, ct);
        var plan = new AgentActionPlanEntity
        {
            Id = ids.NewId(), RunId = run.Id, InitiatingUserId = run.InitiatingUserId, Kind = "CreateJob",
            Summary = $"Create job {request.Name.Trim()}.",
            RequestJson = JsonSerializer.Serialize(request, Json), BeforeJson = JsonSerializer.Serialize(snapshot, Json),
            PreviewJson = JsonSerializer.Serialize(request, Json), ExpiresAtUtc = time.GetUtcNow().AddMinutes(15)
        };
        await SavePlanAsync(run, plan, ct);
        return MapPlan(plan);
    }

    private async Task SavePlanAsync(AgentRunEntity run, AgentActionPlanEntity plan, CancellationToken ct)
    {
        if (await db.AgentActionPlans.CountAsync(p => p.RunId == run.Id, ct) >= 3)
            throw new ConflictServiceException("This turn already has the maximum number of proposed plans.");
        db.AgentActionPlans.Add(plan);
        var snapshot = Read<PlanSnapshot>(plan.BeforeJson);
        var existingSources = Read<AgentSource[]>(run.SourcesJson).ToList();
        if (snapshot.SourceItemId.HasValue)
            existingSources.Add(new AgentSource("job_line_item", snapshot.SourceItemId.Value, snapshot.SourceVersion!));
        if (snapshot.SourceJobId.HasValue)
            existingSources.Add(new AgentSource("job", snapshot.SourceJobId.Value, snapshot.SourceJobVersion!));
        if (snapshot.TargetJobId.HasValue)
            existingSources.Add(new AgentSource("job", snapshot.TargetJobId.Value, snapshot.TargetJobVersion!));
        if (snapshot.ClientId.HasValue)
            existingSources.Add(new AgentSource("client", snapshot.ClientId.Value, snapshot.ClientVersion!));
        run.SourcesJson = JsonSerializer.Serialize(existingSources.DistinctBy(s => (s.EntityType, s.EntityId)), Json);
        var modules = Read<string[]>(run.RequiredModulesJson).ToHashSet(StringComparer.Ordinal);
        foreach (var module in new[] { ModuleKeys.Clients, ModuleKeys.JobGroups, ModuleKeys.Jobs })
            modules.Add(module);
        if (plan.Kind is "TransferLineItem" or "AddLineItem" or "UpdateLineItem" or "UpdateProcurement")
        {
            modules.Add(ModuleKeys.JobLineItems);
            if (plan.Kind == "TransferLineItem" && Read<AgentTransferRequest>(plan.RequestJson).CopyProcurementState ||
                plan.Kind == "UpdateProcurement") modules.Add(ModuleKeys.Procurement);
            if (snapshot.ImageAssetCount > 0 || !snapshot.ImageVersions.IsEmpty) modules.Add(ModuleKeys.ImageLibrary);
            if (plan.Kind is "AddLineItem" or "UpdateLineItem")
            {
                var item = Read<AgentLineItemRequest>(plan.RequestJson).Item;
                var original = snapshot.SourceItemJson is null ? null : Read<UpsertJobLineItemRequest>(snapshot.SourceItemJson);
                if (item.ImageAssetId.HasValue || original?.ImageAssetId is not null) modules.Add(ModuleKeys.ImageLibrary);
                if (item.ProductId.HasValue || original?.ProductId is not null) modules.Add(ModuleKeys.ProductCatalog);
            }
        }
        run.RequiredModulesJson = JsonSerializer.Serialize(modules, Json);
        AddTrace(run, "Plan", plan.Kind, "Proposed", planId: plan.Id);
        await db.SaveChangesAsync(ct);
    }

    private async Task<PlanSnapshot> NewJobSnapshotAsync(UpsertJobRequest request, CancellationToken ct)
    {
        permissions.Require(ModuleKeys.Jobs, AccessLevel.Alter);
        permissions.Require(ModuleKeys.JobGroups, AccessLevel.Read);
        permissions.Require(ModuleKeys.Clients, AccessLevel.Read);
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 200 || request.Description?.Length > 4000 ||
            request.Notes?.Length > 4000 || request.PoNumber?.Length > 200 ||
            request.Status is not ("Active" or "Planned" or "Completed" or "OnHold"))
            throw new ValidationServiceException("Provide a job name, supported status and bounded job details.");
        _ = JobTimeZone.Create(request.TimeZoneIana);
        var currency = MoneyCents.NormalizeAndValidateCurrency(request.DefaultCurrency);
        _ = new MoneyCents(request.DefaultHourlyRateCents, currency);
        if (request.InternalHourlyCostCents.HasValue) _ = new MoneyCents(request.InternalHourlyCostCents.Value, currency);
        var group = await db.JobGroups.AsNoTracking().Include(g => g.Client).SingleOrDefaultAsync(g => g.Id == request.JobGroupId, ct)
            ?? throw new NotFoundServiceException("An active job group is required.");
        if (group.Client.IsDeleted) throw new ConflictServiceException("The client is inactive.");
        if (await db.Jobs.AnyAsync(j => j.JobGroupId == group.Id && j.Name == request.Name.Trim(), ct))
            throw new ConflictServiceException("A job with this name already exists in that group. Select the existing job.");
        return new PlanSnapshot { GroupId = group.Id, GroupVersion = group.ConcurrencyToken,
            ClientId = group.ClientId, ClientVersion = group.Client.ConcurrencyToken };
    }

    private async Task<PlanSnapshot> TransferSnapshotAsync(AgentTransferRequest request, CancellationToken ct)
    {
        permissions.Require(ModuleKeys.Jobs, AccessLevel.Alter);
        permissions.Require(ModuleKeys.JobLineItems, AccessLevel.Alter);
        permissions.Require(ModuleKeys.Clients, AccessLevel.Read);
        permissions.Require(ModuleKeys.JobGroups, AccessLevel.Read);
        if (request.SourceLineItemId == Guid.Empty || request.QuantityMilli <= 0 ||
            request.TargetJobId.HasValue == (request.NewJob is not null))
            throw new ValidationServiceException("Select a source item, a positive quantity and exactly one destination.");
        if (request.CopyQuoteExclusion)
            throw new ValidationServiceException("Quote exclusions are not inherited. Review quoting on the destination job separately.");
        var item = await db.JobLineItems.AsNoTracking().Include(i => i.Job).SingleOrDefaultAsync(i =>
            i.Id == request.SourceLineItemId && i.Job.DeletedAtUtc == null, ct)
            ?? throw new NotFoundServiceException("Source line item not found.");
        if (request.QuantityMilli >= item.QuantityMilli)
            throw new ValidationServiceException("A partial transfer must leave a positive quantity on the source job.");
        if (request.TargetJobId == item.JobId)
            throw new ValidationServiceException("Choose a different destination job.");
        var sourceGroup = await db.JobGroups.AsNoTracking().SingleOrDefaultAsync(g => g.Id == item.Job.JobGroupId, ct)
            ?? throw new NotFoundServiceException("The source job group is inactive.");
        var sourceClient = await db.Clients.AsNoTracking().SingleOrDefaultAsync(c => c.Id == item.Job.ClientId, ct)
            ?? throw new NotFoundServiceException("The source client is inactive.");
        var parent = request.NewJob is not null ? await NewJobSnapshotAsync(request.NewJob, ct) :
            new PlanSnapshot { GroupId = sourceGroup.Id, GroupVersion = sourceGroup.ConcurrencyToken,
                ClientId = sourceClient.Id, ClientVersion = sourceClient.ConcurrencyToken };
        JobEntity? target = null;
        if (request.TargetJobId.HasValue)
        {
            target = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == request.TargetJobId, ct)
                ?? throw new NotFoundServiceException("Destination job not found.");
            if (!await db.JobGroups.AnyAsync(g => g.Id == target.JobGroupId && g.ClientId == target.ClientId, ct))
                throw new ConflictServiceException("The destination job group is inactive.");
        }
        if ((target?.ClientId ?? parent.ClientId) != item.Job.ClientId)
            throw new ValidationServiceException("Cross-client transfers require a separately reviewed workflow.");
        if ((target?.DefaultCurrency ?? request.NewJob?.DefaultCurrency) != item.Currency)
            throw new ValidationServiceException("The destination job must use the line item's currency.");
        var associations = await db.ImageAssociations.AsNoTracking().Where(a => a.JobLineItemId == item.Id).ToListAsync(ct);
        var imageIds = associations.Select(a => a.ImageAssetId).Append(item.ImageAssetId ?? Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (imageIds.Length > 0)
        {
            permissions.Require(ModuleKeys.ImageLibrary, AccessLevel.Alter);
            var images = services.GetRequiredService<IImageLibraryService>();
            foreach (var imageId in imageIds)
                await images.ReadImageBytesAsync(imageId, true, ct);
        }
        if (request.CopyProcurementState) permissions.Require(ModuleKeys.Procurement, AccessLevel.Alter);
        var procurement = request.CopyProcurementState ? await db.LineItemProcurements.AsNoTracking()
            .SingleOrDefaultAsync(p => p.JobLineItemId == item.Id, ct) : null;
        // Detect all financial dependencies without exposing their details to an unauthorized caller.
        var hasLinks = await db.LineItemFinancialLinks.AnyAsync(l => l.JobLineItemId == item.Id, ct);
        if (hasLinks)
        {
            permissions.Require(ModuleKeys.Quotes, AccessLevel.Read);
            permissions.Require(ModuleKeys.Invoices, AccessLevel.Read);
        }
        var links = await db.LineItemFinancialLinks.AsNoTracking().Where(l => l.JobLineItemId == item.Id)
            .OrderBy(l => l.Id).Select(l => l.Id + ":" + l.ConcurrencyToken).ToListAsync(ct);
        return parent with
        {
            SourceItemId = item.Id, SourceJobId = item.JobId, SourceVersion = item.ConcurrencyToken,
            SourceJobVersion = item.Job.ConcurrencyToken, SourceQuantity = item.QuantityMilli,
            TargetJobId = target?.Id, TargetJobVersion = target?.ConcurrencyToken, ProcurementVersion = procurement?.ConcurrencyToken,
            ImageVersions = associations.OrderBy(a => a.Id).Select(a => $"{a.Id}:{a.ConcurrencyToken}").ToImmutableArray(),
            ImageAssetCount = imageIds.Length,
            FinancialVersions = links.ToImmutableArray()
        };
    }

    private static JobEntity CreateJobEntity(UpsertJobRequest request, Guid clientId, Guid id) => new()
    {
        Id = id, ClientId = clientId, JobGroupId = request.JobGroupId, Name = request.Name.Trim(),
        Description = request.Description?.Trim(), Status = request.Status,
        TimeZoneIana = JobTimeZone.Create(request.TimeZoneIana).IanaId,
        DefaultCurrency = MoneyCents.NormalizeAndValidateCurrency(request.DefaultCurrency),
        DefaultHourlyRateCents = request.DefaultHourlyRateCents, InternalHourlyCostCents = request.InternalHourlyCostCents,
        Notes = request.Notes?.Trim(), PoNumber = request.PoNumber?.Trim()
    };

    private async Task<AgentActionPlanEntity> PlanForUserAsync(Guid id, bool controller, CancellationToken ct)
    {
        var user = RequireUser(controller ? ModuleKeys.AgentGovernance : ModuleKeys.AgentAssistant,
            controller ? AccessLevel.Alter : AccessLevel.Read);
        return await db.AgentActionPlans.Include(p => p.Run).SingleOrDefaultAsync(p => p.Id == id &&
            (controller || p.InitiatingUserId == user) && p.Run.Conversation.DeletedAtUtc == null, ct)
            ?? throw new NotFoundServiceException("Action plan not found.");
    }

    public async Task<AgentPlanDto> GetPlanAsync(Guid id, CancellationToken ct = default)
    {
        var user = RequireUser();
        var p = await db.AgentActionPlans.Include(p => p.Run).SingleOrDefaultAsync(p => p.Id == id &&
            p.Run.Conversation.DeletedAtUtc == null, ct) ?? throw new NotFoundServiceException("Action plan not found.");
        if (p.InitiatingUserId != user) permissions.Require(ModuleKeys.AgentGovernance, AccessLevel.Read);
        await EnsureRunAccessAsync(p.Run, ct);
        return MapPlan(p);
    }

    public async Task<AgentPlanDto> RejectAsync(Guid id, AgentVersionRequest request, CancellationToken ct = default)
    {
        RequireUser(level: AccessLevel.Alter);
        var plan = await PlanForUserAsync(id, false, ct);
        CheckVersion(plan, request.ConcurrencyToken);
        await EnsureRunAccessAsync(plan.Run, ct);
        if (plan.State != "Proposed") throw new ConflictServiceException("Only a proposed plan can be rejected.");
        RequireReason(request.Reason);
        plan.State = "Rejected";
        AddTrace(plan.Run, "Plan", "reject", "Rejected", planId: plan.Id);
        AddFailure(plan.Run, "UserRejectedPlan", request.Reason!);
        await db.SaveChangesAsync(ct);
        return MapPlan(plan);
    }

    public Task<AgentPlanDto> ApproveAsync(Guid id, AgentVersionRequest request, CancellationToken ct = default)
        => ExecutePlanAsync(id, request, false, ct);

    public Task<AgentPlanDto> RevertAsync(Guid id, AgentVersionRequest request, CancellationToken ct = default)
        => ExecutePlanAsync(id, request, true, ct);

    public async Task<AgentRevertPreviewDto> PreviewRevertAsync(Guid id, CancellationToken ct = default)
    {
        var user = RequireUser(ModuleKeys.AgentGovernance, AccessLevel.Alter);
        var plan = await PlanForUserAsync(id, true, ct);
        await EnsureRunAccessAsync(plan.Run, ct);
        if (plan.State != "Completed") throw new ConflictServiceException("Only completed actions can be reverted.");
        var before = Read<PlanSnapshot>(plan.BeforeJson);
        var after = Read<PlanSnapshot>(plan.AfterJson);
        var context = await authorization.AuthorizeAsync(user, plan.Run.CorrelationId, $"agent-plan-{id:N}", AccessLevel.Alter, ct);
        using var scoped = actorScope.Use(context);
        await EnsureRunAccessAsync(plan.Run, ct);
        var result = new AgentRevertPreviewDto
        {
            PlanId = plan.Id, ConcurrencyToken = plan.ConcurrencyToken, CanRevert = true,
            Preview = JsonSerializer.SerializeToElement(new
            {
                RestoreSourceItemId = after.SourceItemId, RestoreSourceQuantityMilli = before.SourceQuantity,
                RestoreItem = before.SourceItemJson is null ? null : Read<UpsertJobLineItemRequest>(before.SourceItemJson),
                RestoreProcurement = before.ProcurementJson is null ? null : Read<UpdateLineItemProcurementRequest>(before.ProcurementJson),
                SoftDeleteItemId = after.CreatedItemId, SoftDeleteJobId = after.CreatedJobId,
                Warning = "This adds compensating history; it never erases the original action. The server rechecks drift and edit leases when you confirm."
            }, Json)
        };
        try
        {
            permissions.Require(ModuleKeys.Jobs, after.CreatedJobId.HasValue ? AccessLevel.Delete : AccessLevel.Alter);
            await CompensateAsync(plan, before, after, ct, apply: false);
        }
        catch (ServiceException ex) when (ex is ForbiddenServiceException or ConflictServiceException)
        {
            return result with { CanRevert = false, Blocker = ex.UserMessage };
        }
        return result;
    }

    private async Task<AgentPlanDto> ExecutePlanAsync(Guid id, AgentVersionRequest request, bool revert, CancellationToken ct)
    {
        var userId = RequireUser(revert ? ModuleKeys.AgentGovernance : ModuleKeys.AgentAssistant, AccessLevel.Alter);
        var plan = await PlanForUserAsync(id, revert, ct);
        await EnsureRunAccessAsync(plan.Run, ct);
        if ((!revert && plan.State == "Completed") || (revert && plan.State == "Reverted"))
            return MapPlan(plan);
        CheckVersion(plan, request.ConcurrencyToken);
        if (plan.State != (revert ? "Completed" : "Proposed") || (!revert && plan.ExpiresAtUtc <= time.GetUtcNow()))
            throw new ConflictServiceException("This action plan is no longer executable. Request a fresh preview.");
        if (!revert && plan.Run.State != "Completed")
            throw new ConflictServiceException("Wait for a successful answer before approving its action plan.");
        if (revert) RequireReason(request.Reason);
        var actionActor = await authorization.AuthorizeAsync(userId, plan.Run.CorrelationId, $"agent-plan-{id:N}", AccessLevel.Alter, ct);
        using var scoped = actorScope.Use(actionActor);
        using var attribution = agentAudit.Use(userId, plan.Id);
        var locks = services.GetRequiredService<IEditLockService>();
        var held = new List<EditLockStatusDto>();
        var before = Read<PlanSnapshot>(plan.BeforeJson);
        var after = Read<PlanSnapshot>(plan.AfterJson);
        var jobs = new[] { before.SourceJobId, before.TargetJobId, revert ? after.CreatedJobId : null }
            .Where(j => j.HasValue).Select(j => j!.Value).Distinct().Order().ToArray();
        try
        {
            permissions.Require(ModuleKeys.Jobs, revert && after.CreatedJobId.HasValue ? AccessLevel.Delete : AccessLevel.Alter);
            foreach (var jobId in jobs)
            {
                var status = await locks.RequestModifyAsync(LockableRecordType.Job, jobId, ct);
                if (!status.IsHeldByCurrentSession)
                {
                    await locks.CancelQueueEntryAsync(LockableRecordType.Job, jobId, ct);
                    throw new ConflictServiceException("An affected job is being edited or reserved. Finish editing and request a fresh plan.");
                }
                held.Add(status);
            }
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Entry(plan).ReloadAsync(ct);
            CheckVersion(plan, request.ConcurrencyToken);
            foreach (var lease in held)
                await locks.EnsureActiveLeaseHeldAsync(LockableRecordType.Job, lease.RecordId, lease.LeaseId, lease.FencingVersion, ct);
            if (revert)
            {
                await CompensateAsync(plan, before, after, ct);
                plan.State = "Reverted";
                plan.RevertedByUserId = userId;
                plan.RevertedAtUtc = time.GetUtcNow();
                plan.RevertReason = request.Reason;
                AddFailure(plan.Run, "UserRevertedAction", request.Reason!);
            }
            else
            {
                PlanSnapshot current = plan.Kind switch
                {
                    "TransferLineItem" => await TransferSnapshotAsync(Read<AgentTransferRequest>(plan.RequestJson), ct),
                    "CreateJob" => await NewJobSnapshotAsync(Read<UpsertJobRequest>(plan.RequestJson), ct),
                    "AddLineItem" or "UpdateLineItem" => await LineItemSnapshotAsync(Read<AgentLineItemRequest>(plan.RequestJson), ct),
                    "UpdateProcurement" => await ProcurementSnapshotAsync(Read<AgentProcurementRequest>(plan.RequestJson), ct),
                    _ => throw new ValidationServiceException("Unknown action plan kind.")
                };
                if (JsonSerializer.Serialize(current, Json) != plan.BeforeJson)
                    throw new ConflictServiceException("The proposed records or dependencies changed. Request a fresh preview.");
                after = plan.Kind is "AddLineItem" or "UpdateLineItem" or "UpdateProcurement" ?
                    await ApplyLineActionAsync(plan, before, ct) : await ApplyPlanAsync(plan, before, held, ct);
                plan.State = "Completed";
                plan.ApprovedByUserId = userId;
                plan.ApprovedAtUtc = time.GetUtcNow();
            }
            AddTrace(plan.Run, "Action", plan.Kind, plan.State, planId: plan.Id);
            await db.SaveChangesAsync(ct);
            if (!revert)
            {
                after = await CaptureAfterAsync(after, ct);
                plan.AfterJson = JsonSerializer.Serialize(after, Json);
                await db.SaveChangesAsync(ct);
            }
            // Fences and permissions are checked again in the same write transaction.
            var commitActor = await authorization.AuthorizeAsync(userId, plan.Run.CorrelationId, actor.EditingSessionId, AccessLevel.Alter, ct);
            using var commitScope = actorScope.Use(commitActor);
            if (revert)
            {
                var grants = await services.GetRequiredService<IAuthService>().LoadEffectivePermissionsAsync(userId, ct);
                AgentAuthorization.Require(grants, ModuleKeys.AgentGovernance, AccessLevel.Alter);
            }
            await EnsureRunAccessAsync(plan.Run, ct);
            permissions.Require(ModuleKeys.Jobs, revert && after.CreatedJobId.HasValue ? AccessLevel.Delete : AccessLevel.Alter);
            if (plan.Kind is "TransferLineItem" or "AddLineItem" or "UpdateLineItem")
                permissions.Require(ModuleKeys.JobLineItems,
                    revert && after.CreatedItemId.HasValue ? AccessLevel.Delete : AccessLevel.Alter);
            if (plan.Kind == "UpdateProcurement" || after.CreatedProcurementId.HasValue)
                permissions.Require(ModuleKeys.Procurement,
                    revert && after.CreatedProcurementId.HasValue ? AccessLevel.Delete : AccessLevel.Alter);
            if (!after.CreatedAssociationIds.IsEmpty)
                permissions.Require(ModuleKeys.ImageLibrary, revert ? AccessLevel.Delete : AccessLevel.Alter);
            if (plan.Kind is "AddLineItem" or "UpdateLineItem")
            {
                var item = Read<AgentLineItemRequest>(plan.RequestJson).Item;
                var original = before.SourceItemJson is null ? null : Read<UpsertJobLineItemRequest>(before.SourceItemJson);
                if (item.ImageAssetId.HasValue || revert && original?.ImageAssetId is not null)
                    permissions.Require(ModuleKeys.ImageLibrary, AccessLevel.Alter);
            }
            foreach (var lease in held)
                await locks.EnsureActiveLeaseHeldAsync(LockableRecordType.Job, lease.RecordId, lease.LeaseId, lease.FencingVersion, ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is ServiceException or DbUpdateException or InvalidOperationException)
        {
            db.ChangeTracker.Clear();
            var code = ex is ServiceException se ? se.ErrorCode : "AGENT_ACTION_FAILED";
            var message = ex is ServiceException safe ? safe.UserMessage : "The action failed and its transaction was rolled back.";
            try
            {
                var failedRun = await db.AgentRuns.SingleAsync(r => r.Id == plan.RunId, CancellationToken.None);
                AddTrace(failedRun, "Action", plan.Kind, "Failed", code, plan.Id);
                AddFailure(failedRun, code, message);
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception logFailure) when (logFailure is DbUpdateException or ServiceException or InvalidOperationException)
            {
                db.ChangeTracker.Clear();
                services.GetRequiredService<ILogger<AgentService>>().LogError(
                    "Agent action/failure persistence failed. Plan={PlanId}, Correlation={CorrelationId}, Code={Code}, Type={ExceptionType}",
                    plan.Id, plan.Run.CorrelationId, code, logFailure.GetType().Name);
            }
            throw;
        }
        finally
        {
            foreach (var lease in held.AsEnumerable().Reverse())
            {
                // If the business transaction rolled back, these pre-acquired leases still exist.
                if (await db.EditLeases.AnyAsync(l => l.Id == lease.LeaseId, CancellationToken.None))
                    await locks.ReleaseLeaseAsync(LockableRecordType.Job, lease.RecordId, lease.LeaseId, lease.FencingVersion, CancellationToken.None);
            }
        }
        try { await PublishCommittedAsync(jobs.Append(after.CreatedJobId ?? Guid.Empty), ct); }
        catch (Exception ex) when (ex is ServiceException or InvalidOperationException or IOException)
        {
            services.GetRequiredService<ILogger<AgentService>>().LogError(
                "Agent action committed but refresh failed. Plan={PlanId}, Type={ExceptionType}", plan.Id, ex.GetType().Name);
            return MapPlan(plan) with { ErrorMessage = "The action was saved. Refresh affected pages; notification delivery failed." };
        }
        return MapPlan(plan);
    }

    private async Task<PlanSnapshot> ApplyPlanAsync(AgentActionPlanEntity plan, PlanSnapshot before,
        List<EditLockStatusDto> held, CancellationToken ct)
    {
        var after = new PlanSnapshot();
        AgentTransferRequest? transfer = plan.Kind == "TransferLineItem" ? Read<AgentTransferRequest>(plan.RequestJson) : null;
        var newJob = transfer?.NewJob ?? (plan.Kind == "CreateJob" ? Read<UpsertJobRequest>(plan.RequestJson) : null);
        Guid targetId;
        if (newJob is not null)
        {
            var job = CreateJobEntity(newJob, before.ClientId!.Value, ids.NewId());
            db.Jobs.Add(job);
            var lease = new EditLeaseEntity { Id = ids.NewId(), RecordId = job.Id, RecordType = LockableRecordType.Job,
                ActorId = actor.ActorId!.Value, ActorDisplayName = actor.ActorDisplayName, EditingSessionId = actor.EditingSessionId,
                State = "Active", FencingVersion = 1, AcquiredAtUtc = time.GetUtcNow(), LastRenewedAtUtc = time.GetUtcNow(),
                ExpiresAtUtc = time.GetUtcNow().AddMinutes(2) };
            db.EditLeases.Add(lease);
            // The new job and its first lease are created within the same transaction.
            await db.SaveChangesAsync(ct);
            held.Add(new EditLockStatusDto { RecordId = job.Id, RecordType = LockableRecordType.Job,
                IsLocked = true, IsHeldByCurrentSession = true, IsReservedForCurrentSession = false,
                IsCurrentSessionQueued = false, WaitingCount = 0, LeaseId = lease.Id, FencingVersion = 1 });
            targetId = job.Id;
            after = after with { CreatedJobId = job.Id };
        }
        else targetId = before.TargetJobId!.Value;
        if (transfer is null) return after;
        var source = await db.JobLineItems.SingleAsync(i => i.Id == transfer.SourceLineItemId, ct);
        CheckVersion(source, before.SourceVersion);
        source.QuantityMilli = checked(source.QuantityMilli - transfer.QuantityMilli);
        var copy = new JobLineItemEntity
        {
            Id = ids.NewId(), JobId = targetId, ProductId = source.ProductId, ProductVariantId = source.ProductVariantId,
            Title = source.Title, Description = source.Description, RoomOrArea = source.RoomOrArea, SourceUrl = source.SourceUrl,
            Sku = source.Sku, SelectedAttributesJson = source.SelectedAttributesJson, RequirementsNote = source.RequirementsNote,
            QuantityMilli = transfer.QuantityMilli, Unit = source.Unit, Currency = source.Currency, CostCents = source.CostCents,
            RrpCents = source.RrpCents, UnitSellPriceCents = source.UnitSellPriceCents, ImageAssetId = source.ImageAssetId,
            Notes = source.Notes, SortOrder = source.SortOrder
        };
        db.JobLineItems.Add(copy);
        after = after with { SourceItemId = source.Id, SourceQuantity = before.SourceQuantity,
            CreatedItemId = copy.Id, TargetJobId = targetId };
        if (transfer.CopyProcurementState)
        {
            var p = await db.LineItemProcurements.SingleOrDefaultAsync(p => p.JobLineItemId == source.Id, ct);
            if (p is not null)
            {
                var copyState = new LineItemProcurementEntity
                {
                    Id = ids.NewId(), JobLineItemId = copy.Id, IsProcured = p.IsProcured,
                    IsUnavailable = p.IsUnavailable, ProcurementNotes = p.ProcurementNotes,
                    UnavailableReason = p.UnavailableReason, EstimatedArrivalDate = p.EstimatedArrivalDate
                };
                db.LineItemProcurements.Add(copyState);
                after = after with { CreatedProcurementId = copyState.Id };
            }
        }
        var associations = await db.ImageAssociations.Where(a => a.JobLineItemId == source.Id).ToListAsync(ct);
        var associationIds = ImmutableArray.CreateBuilder<Guid>();
        foreach (var imageId in associations.Select(a => a.ImageAssetId).Append(source.ImageAssetId ?? Guid.Empty)
            .Where(id => id != Guid.Empty).Distinct())
        {
            var association = new ImageAssociationEntity { Id = ids.NewId(), ImageAssetId = imageId,
                JobLineItemId = copy.Id, JobId = targetId, ClientId = before.ClientId, ProductId = copy.ProductId,
                AssociationType = ImageAssociationType.JobLineItem };
            db.ImageAssociations.Add(association);
            associationIds.Add(association.Id);
        }
        return after with { CreatedAssociationIds = associationIds.ToImmutable() };
    }

    private async Task<PlanSnapshot> CaptureAfterAsync(PlanSnapshot snapshot, CancellationToken ct)
    {
        var sourceVersion = snapshot.SourceItemId.HasValue ? await db.JobLineItems.Where(i => i.Id == snapshot.SourceItemId)
            .Select(i => i.ConcurrencyToken).SingleAsync(ct) : null;
        var itemVersion = snapshot.CreatedItemId.HasValue ? await db.JobLineItems.Where(i => i.Id == snapshot.CreatedItemId)
            .Select(i => i.ConcurrencyToken).SingleAsync(ct) : null;
        var jobVersion = snapshot.CreatedJobId.HasValue ? await db.Jobs.Where(j => j.Id == snapshot.CreatedJobId)
            .Select(j => j.ConcurrencyToken).SingleAsync(ct) : null;
        var procurementVersion = snapshot.CreatedProcurementId.HasValue ? await db.LineItemProcurements.Where(p => p.Id == snapshot.CreatedProcurementId)
            .Select(p => p.ConcurrencyToken).SingleAsync(ct) : null;
        var updatedProcurementVersion = snapshot.ProcurementId.HasValue ? await db.LineItemProcurements.Where(p => p.Id == snapshot.ProcurementId)
            .Select(p => p.ConcurrencyToken).SingleAsync(ct) : null;
        var associations = await db.ImageAssociations.AsNoTracking().Where(a => snapshot.CreatedAssociationIds.Contains(a.Id))
            .OrderBy(a => a.Id).ToListAsync(ct);
        return snapshot with { SourceVersion = sourceVersion, CreatedItemVersion = itemVersion,
            CreatedJobVersion = jobVersion, CreatedProcurementVersion = procurementVersion,
            ProcurementVersion = updatedProcurementVersion,
            ImageVersions = associations.Select(a => $"{a.Id}:{a.ConcurrencyToken}").ToImmutableArray() };
    }

    private async Task CompensateAsync(AgentActionPlanEntity plan, PlanSnapshot before, PlanSnapshot after, CancellationToken ct, bool apply = true)
    {
        if (after.SourceItemId.HasValue)
        {
            permissions.Require(ModuleKeys.JobLineItems, plan.Kind == "TransferLineItem" ? AccessLevel.Alter : AccessLevel.Read);
            var source = await db.JobLineItems.SingleOrDefaultAsync(i => i.Id == after.SourceItemId, ct)
                ?? throw new ConflictServiceException("The source item is no longer active.");
            CheckVersion(source, after.SourceVersion);
            var linked = await db.LineItemFinancialLinks.Where(l => l.JobLineItemId == source.Id).OrderBy(l => l.Id)
                .Select(l => l.Id + ":" + l.ConcurrencyToken).ToListAsync(ct);
            if (plan.Kind != "UpdateProcurement" && !linked.SequenceEqual(before.FinancialVersions))
                throw new ConflictServiceException("Financial links changed after this transfer. Review the correction manually.");
            if (plan.Kind == "UpdateLineItem")
            {
                permissions.Require(ModuleKeys.JobLineItems, AccessLevel.Alter);
                var restore = Read<UpsertJobLineItemRequest>(before.SourceItemJson!);
                if (restore.ImageAssetId.HasValue)
                {
                    permissions.Require(ModuleKeys.ImageLibrary, AccessLevel.Alter);
                    await services.GetRequiredService<IImageLibraryService>().ReadImageBytesAsync(restore.ImageAssetId.Value, true, ct);
                }
                if (restore.ProductId.HasValue && (!await db.Products.AnyAsync(p => p.Id == restore.ProductId, ct) ||
                    restore.ProductVariantId.HasValue && !await db.ProductVariants.AnyAsync(v => v.Id == restore.ProductVariantId && v.ProductId == restore.ProductId, ct)))
                    throw new ConflictServiceException("The original catalog reference is no longer active. Review the correction manually.");
                if (apply) AssignItem(source, restore, before.SourceAttributesJson!);
            }
            else if (plan.Kind == "TransferLineItem" && apply) source.QuantityMilli = before.SourceQuantity;
        }
        if (plan.Kind == "UpdateProcurement")
        {
            var p = await db.LineItemProcurements.SingleOrDefaultAsync(p => p.Id == after.ProcurementId, ct)
                ?? throw new ConflictServiceException("The procurement indicators are no longer active.");
            CheckVersion(p, after.ProcurementVersion);
            if (before.ProcurementId.HasValue)
            {
                permissions.Require(ModuleKeys.Procurement, AccessLevel.Alter);
                if (apply) ApplyProcurement(p, Read<UpdateLineItemProcurementRequest>(before.ProcurementJson!));
            }
            else
            {
                permissions.Require(ModuleKeys.Procurement, AccessLevel.Delete);
                if (apply) SoftDelete(p);
            }
        }
        if (after.CreatedItemId.HasValue)
        {
            permissions.Require(ModuleKeys.JobLineItems, AccessLevel.Delete);
            var item = await db.JobLineItems.SingleOrDefaultAsync(i => i.Id == after.CreatedItemId, ct)
                ?? throw new ConflictServiceException("The transferred item is no longer active.");
            CheckVersion(item, after.CreatedItemVersion);
            if (await db.LineItemFinancialLinks.AnyAsync(l => l.JobLineItemId == item.Id, ct) ||
                await db.ProcurementItems.AnyAsync(p => p.JobLineItemId == item.Id, ct) ||
                await db.Receipts.AnyAsync(r => r.JobLineItemId == item.Id, ct) ||
                await db.LineItemQuoteSettings.AnyAsync(q => q.JobLineItemId == item.Id, ct))
                throw new ConflictServiceException("The transferred item now has dependent records. Revert requires manual review.");
            var procurement = await db.LineItemProcurements.SingleOrDefaultAsync(p => p.JobLineItemId == item.Id, ct);
            if (procurement is null && after.CreatedProcurementId.HasValue)
                throw new ConflictServiceException("Procurement was removed after the action. Review the correction manually.");
            if (procurement is not null)
            {
                permissions.Require(ModuleKeys.Procurement, AccessLevel.Delete);
                if (procurement.Id != after.CreatedProcurementId) throw new ConflictServiceException("Procurement was added after the transfer.");
                CheckVersion(procurement, after.CreatedProcurementVersion);
                if (apply) SoftDelete(procurement);
            }
            var associations = await db.ImageAssociations.Where(a => a.JobLineItemId == item.Id).ToListAsync(ct);
            if (!associations.Select(a => a.Id).Order().SequenceEqual(after.CreatedAssociationIds.Order()))
                throw new ConflictServiceException("Image associations changed after the transfer.");
            if (!associations.OrderBy(a => a.Id).Select(a => $"{a.Id}:{a.ConcurrencyToken}").SequenceEqual(after.ImageVersions))
                throw new ConflictServiceException("An image association was modified after the transfer.");
            if (associations.Count > 0) permissions.Require(ModuleKeys.ImageLibrary, AccessLevel.Delete);
            if (apply)
            {
                foreach (var association in associations) SoftDelete(association);
                SoftDelete(item);
            }
        }
        if (after.CreatedJobId.HasValue)
        {
            var job = await db.Jobs.SingleOrDefaultAsync(j => j.Id == after.CreatedJobId, ct)
                ?? throw new ConflictServiceException("The created job is no longer active.");
            CheckVersion(job, after.CreatedJobVersion);
            if (await db.JobLineItems.AnyAsync(i => i.JobId == job.Id && i.Id != after.CreatedItemId, ct) ||
                await db.JobDates.AnyAsync(d => d.JobId == job.Id, ct) ||
                await db.TimeEntries.AnyAsync(t => t.JobId == job.Id, ct) ||
                await db.MoodBoards.AnyAsync(b => b.JobId == job.Id, ct) ||
                await db.FinancialDocuments.AnyAsync(d => d.JobId == job.Id, ct) ||
                await db.ProcurementItems.AnyAsync(p => p.JobId == job.Id, ct) ||
                await db.Receipts.AnyAsync(r => r.JobId == job.Id, ct) ||
                await db.JobEmailLabels.AnyAsync(e => e.JobId == job.Id, ct) ||
                await db.GeneratedArtifacts.AnyAsync(a => a.JobId == job.Id, ct) ||
                await db.ForecastSnapshots.AnyAsync(f => f.JobId == job.Id, ct) ||
                await db.ImageAssociations.AnyAsync(a => a.JobId == job.Id && a.JobLineItemId != after.CreatedItemId, ct))
                throw new ConflictServiceException("The new job now has other records. It cannot be automatically reverted.");
            if (apply) SoftDelete(job);
        }
    }

    private void SoftDelete(AuditableSoftDeletableEntity entity)
    {
        entity.DeletedAtUtc = time.GetUtcNow();
        entity.DeletedBy = actor.ActorId!.Value.ToString("D");
    }

    private async Task PublishCommittedAsync(IEnumerable<Guid> jobs, CancellationToken ct)
    {
        var cache = services.GetRequiredService<IAppCacheService>();
        var notifier = services.GetRequiredService<IRealtimeNotifier>();
        foreach (var module in new[] { ModuleKeys.Jobs, ModuleKeys.JobLineItems, ModuleKeys.Procurement, ModuleKeys.ImageLibrary })
            cache.InvalidateScope(Lavari.Contracts.Caching.CacheScope.ForModule(module));
        foreach (var job in jobs.Where(j => j != Guid.Empty).Distinct())
            await notifier.NotifyRecordChangedAsync(ModuleKeys.Jobs, "Job", job, "agent.action", ct);
    }

    private static void RequireReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
            throw new ValidationServiceException("Provide a reason of at most 500 characters.");
    }

    private static AgentPlanDto MapPlan(AgentActionPlanEntity p) => new()
    {
        Id = p.Id, RunId = p.RunId, Kind = p.Kind, State = p.State, Summary = p.Summary,
        ConcurrencyToken = p.ConcurrencyToken, ExpiresAtUtc = p.ExpiresAtUtc,
        Preview = JsonDocument.Parse(p.PreviewJson).RootElement.Clone(), ErrorMessage = p.ErrorMessage
    };
}
