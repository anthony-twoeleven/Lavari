using System.Text.Json;
using Lavari.Application.Abstractions;
using Lavari.Application.Locking;
using Lavari.Application.Services;
using Lavari.Contracts.Common;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Integrations;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lavari.Infrastructure.Scheduling;

public sealed class LineItemImageImportProcessor : ILineItemImageImportProcessor
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ClaimLeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan[] BackoffSchedule =
    [
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(45),
        TimeSpan.FromSeconds(120),
        TimeSpan.FromSeconds(300)
    ];

    private sealed class UrlImportEntry
    {
        public string Url { get; set; } = string.Empty;
        public string Status { get; set; } = "Pending"; // Pending, Imported, TransientFailure, PermanentFailure
        public Guid? ImageAssetId { get; set; }
        public string? ErrorSummary { get; set; }
    }

    private readonly LavariDbContext _db;
    private readonly SupplierMediaAuthorization _authorization;
    private readonly ICurrentActorContextScope _actorScope;
    private readonly ISupplierImageFetcher _imageFetcher;
    private readonly IImageLibraryService _imageLibrary;
    private readonly IEditLockService _editLocks;
    private readonly IRealtimeNotifier _notifier;
    private readonly IBackgroundJobScheduler _scheduler;
    private readonly TimeProvider _timeProvider;
    private readonly IIdGenerator _ids;
    private readonly ILogger<LineItemImageImportProcessor> _logger;

    public LineItemImageImportProcessor(
        LavariDbContext db,
        SupplierMediaAuthorization authorization,
        ICurrentActorContextScope actorScope,
        ISupplierImageFetcher imageFetcher,
        IImageLibraryService imageLibrary,
        IEditLockService editLocks,
        IRealtimeNotifier notifier,
        IBackgroundJobScheduler scheduler,
        TimeProvider timeProvider,
        IIdGenerator ids,
        ILogger<LineItemImageImportProcessor> logger)
    {
        _db = db;
        _authorization = authorization;
        _actorScope = actorScope;
        _imageFetcher = imageFetcher;
        _imageLibrary = imageLibrary;
        _editLocks = editLocks;
        _notifier = notifier;
        _scheduler = scheduler;
        _timeProvider = timeProvider;
        _ids = ids;
        _logger = logger;
    }

    public async Task<int> ProcessDueWorkItemsAsync(int maxBatchSize = 10, CancellationToken ct = default)
    {
        var now = _timeProvider.GetUtcNow();
        var take = Math.Clamp(maxBatchSize, 1, 50);

        var dueIds = await _db.LineItemImageImportWork.AsNoTracking()
            .Where(w =>
                ((w.State == "Queued" || w.State == "RetryPending") && w.NextAttemptAtUtc <= now) ||
                (w.State == "Processing" && w.LeaseExpiresAtUtc != null && w.LeaseExpiresAtUtc < now))
            .OrderBy(w => w.NextAttemptAtUtc)
            .Select(w => w.Id)
            .Take(take)
            .ToListAsync(ct);

        var processed = 0;
        foreach (var workId in dueIds)
        {
            ct.ThrowIfCancellationRequested();
            await ProcessWorkItemAsync(workId, ct);
            processed++;
        }

        return processed;
    }

    public async Task<LineItemImageImportRunResult> ProcessWorkItemAsync(Guid workId, CancellationToken ct = default)
    {
        var peek = await _db.LineItemImageImportWork.AsNoTracking()
            .Where(w => w.Id == workId)
            .Select(w => new { w.Id, w.CorrelationId, w.State, w.NextAttemptAtUtc, w.LeaseExpiresAtUtc })
            .FirstOrDefaultAsync(ct);

        if (peek is null)
        {
            return new LineItemImageImportRunResult("NotFound", 0, 0, false);
        }

        var now = _timeProvider.GetUtcNow();
        var claimable =
            ((peek.State is "Queued" or "RetryPending") && peek.NextAttemptAtUtc <= now) ||
            (peek.State == "Processing" && peek.LeaseExpiresAtUtc.HasValue && peek.LeaseExpiresAtUtc.Value < now);
        if (!claimable)
        {
            return new LineItemImageImportRunResult(peek.State, 0, 0, false);
        }

        var correlationId = string.IsNullOrWhiteSpace(peek.CorrelationId)
            ? _ids.NewId().ToString("N")
            : peek.CorrelationId;
        var editingSessionId = $"supplier-media-{workId:N}";
        var serviceActor = await _authorization.AuthorizeServicePrincipalAsync(correlationId, editingSessionId, ct);

        using (_actorScope.Use(serviceActor))
        {
            var claimId = _ids.NewId().ToString("N");
            var work = await TryClaimWorkItemAsync(workId, claimId, now, ct);
            if (work is null)
            {
                var currentState = await _db.LineItemImageImportWork.AsNoTracking()
                    .Where(w => w.Id == workId)
                    .Select(w => w.State)
                    .FirstOrDefaultAsync(ct) ?? "NotFound";
                return new LineItemImageImportRunResult(currentState, 0, 0, false);
            }

            using var loggingScope = _logger.BeginScope(new Dictionary<string, object?>
            {
                ["CorrelationId"] = correlationId,
                ["WorkId"] = work.Id
            });

            try
            {
                return await ExecuteClaimedWorkAsync(work, claimId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    "Unexpected failure while processing line-item image import work {WorkId} (CorrelationId={CorrelationId}, ExceptionType={ExceptionType}).",
                    work.Id,
                    correlationId,
                    ex.GetType().Name);

                await RecordUnexpectedFailureAsync(work, claimId, ex.GetType().Name, CancellationToken.None);
                return new LineItemImageImportRunResult(work.State, 0, 0, work.PrimaryImageLinked);
            }
        }
    }

    private async Task<LineItemImageImportWorkEntity?> TryClaimWorkItemAsync(
        Guid workId,
        string claimId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var work = await _db.LineItemImageImportWork.FirstOrDefaultAsync(w => w.Id == workId, ct);
        if (work is null)
        {
            return null;
        }

        var claimable =
            ((work.State is "Queued" or "RetryPending") && work.NextAttemptAtUtc <= now) ||
            (work.State == "Processing" && work.LeaseExpiresAtUtc.HasValue && work.LeaseExpiresAtUtc.Value < now);
        if (!claimable)
        {
            return null;
        }

        work.State = "Processing";
        work.AttemptCount += 1;
        work.WorkerClaimId = claimId;
        work.LeaseExpiresAtUtc = now.Add(ClaimLeaseDuration);

        try
        {
            await _db.SaveChangesAsync(ct);
            return work;
        }
        catch (ConflictServiceException)
        {
            _db.ChangeTracker.Clear();
            return null;
        }
    }

    private async Task<LineItemImageImportRunResult> ExecuteClaimedWorkAsync(
        LineItemImageImportWorkEntity work,
        string claimId,
        CancellationToken ct)
    {
        // 1. Recheck initiating user authorization and target existence.
        try
        {
            await _authorization.VerifyInitiatingUserAsync(
                work.InitiatingUserId,
                work.ClientId,
                work.JobId,
                work.ProductId,
                ct);
        }
        catch (ServiceException ex) when (ex is ForbiddenServiceException or NotFoundServiceException or UnauthorizedServiceException)
        {
            work.State = "Cancelled";
            work.LastErrorSummary = Truncate(ex.Message, 500);
            work.WorkerClaimId = null;
            work.LeaseExpiresAtUtc = null;
            await _db.SaveChangesAsync(ct);
            return new LineItemImageImportRunResult("Cancelled", 0, 0, work.PrimaryImageLinked);
        }

        var lineItem = await _db.JobLineItems.AsNoTracking()
            .Where(l => l.Id == work.JobLineItemId && l.JobId == work.JobId)
            .Select(l => new { l.Id, l.Title, l.ImageAssetId })
            .FirstOrDefaultAsync(ct);
        if (lineItem is null)
        {
            work.State = "Cancelled";
            work.LastErrorSummary = "Target job line item is no longer active.";
            work.WorkerClaimId = null;
            work.LeaseExpiresAtUtc = null;
            await _db.SaveChangesAsync(ct);
            return new LineItemImageImportRunResult("Cancelled", 0, 0, work.PrimaryImageLinked);
        }

        var sourceUrls = Deserialize<List<string>>(work.SourceImageUrlsJson) ?? [];
        var results = Deserialize<List<UrlImportEntry>>(work.ImportedResultsJson) ?? [];
        var resultsByUrl = results.ToDictionary(r => r.Url, StringComparer.Ordinal);
        foreach (var url in sourceUrls)
        {
            if (!resultsByUrl.ContainsKey(url))
            {
                var entry = new UrlImportEntry { Url = url, Status = "Pending" };
                results.Add(entry);
                resultsByUrl[url] = entry;
            }
        }

        // 2. Process each image URL idempotently.
        var baseTitle = string.IsNullOrWhiteSpace(lineItem.Title) ? work.LineItemTitle : lineItem.Title;
        if (string.IsNullOrWhiteSpace(baseTitle))
        {
            baseTitle = "Supplier image";
        }

        var importedInThisRun = 0;
        var transientErrors = 0;
        for (var i = 0; i < results.Count; i++)
        {
            var entry = results[i];
            if (entry.Status is "Imported" or "PermanentFailure")
            {
                continue;
            }

            // Renew worker claim lease before each image download/upload.
            if (!string.Equals(work.WorkerClaimId, claimId, StringComparison.Ordinal))
            {
                return new LineItemImageImportRunResult(work.State, importedInThisRun, transientErrors, work.PrimaryImageLinked);
            }

            try
            {
                if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) ||
                    !PublicSupplierPageFetcher.IsSafePublicImageUri(uri))
                {
                    entry.Status = "PermanentFailure";
                    entry.ErrorSummary = "Supplier image URL is not an allowed public HTTP(S) image address.";
                }
                else
                {
                    Guid? assetId = null;
                    var existingProductImageId = await FindExistingProductImageAsync(work.ProductId, entry.Url, ct);
                    if (existingProductImageId.HasValue)
                    {
                        try
                        {
                            await _imageLibrary.AddLineItemAssociationAsync(
                                existingProductImageId.Value,
                                work.ClientId,
                                work.JobId,
                                work.ProductId,
                                work.JobLineItemId,
                                ct);
                            assetId = existingProductImageId.Value;
                        }
                        catch (NotFoundServiceException)
                        {
                            assetId = null;
                        }
                    }

                    if (!assetId.HasValue)
                    {
                        var fetched = await _imageFetcher.FetchImageAsync(uri, ct);
                        var imageTitle = results.Count > 1
                            ? Truncate($"{baseTitle} ({i + 1})", 200)
                            : Truncate(baseTitle, 200);
                        var uploaded = await _imageLibrary.UploadForLineItemAsync(
                            title: imageTitle,
                            description: Truncate($"Imported from supplier page for line item '{baseTitle}'.", 500),
                            sourceProvenance: Truncate(entry.Url, 2000),
                            rightsConfirmed: true,
                            isGlobalLibrary: false,
                            clientId: work.ClientId,
                            jobId: work.JobId,
                            productId: work.ProductId,
                            jobLineItemId: work.JobLineItemId,
                            rawBytes: fetched.Bytes,
                            declaredContentType: fetched.ContentType,
                            ct: ct);
                        assetId = uploaded.Id;
                    }

                    entry.Status = "Imported";
                    entry.ImageAssetId = assetId.Value;
                    entry.ErrorSummary = null;
                    importedInThisRun++;
                }
            }
            catch (ValidationServiceException ex)
            {
                entry.Status = "PermanentFailure";
                entry.ErrorSummary = Truncate(ex.Message, 300);
            }
            catch (ExternalIntegrationServiceException ex)
            {
                entry.Status = "TransientFailure";
                entry.ErrorSummary = Truncate(ex.Message, 300);
                transientErrors++;
            }

            work.ImportedResultsJson = JsonSerializer.Serialize(results, JsonOpts);
            work.LeaseExpiresAtUtc = _timeProvider.GetUtcNow().Add(ClaimLeaseDuration);
            await _db.SaveChangesAsync(ct);
        }

        // 3. Link primary image onto JobLineItemEntity under an exclusive Job edit lease.
        var firstImportedAssetId = results
            .Where(r => r.Status == "Imported" && r.ImageAssetId.HasValue)
            .Select(r => r.ImageAssetId!.Value)
            .FirstOrDefault();

        var waitingForEditLock = false;
        if (!work.PrimaryImageLinked && firstImportedAssetId != Guid.Empty)
        {
            waitingForEditLock = !await TryLinkPrimaryImageUnderEditLockAsync(work, firstImportedAssetId, ct);
        }

        // 4. Finalize state and schedule retry if needed.
        var totalImported = results.Count(r => r.Status == "Imported");
        var totalPermanentFailures = results.Count(r => r.Status == "PermanentFailure");
        var hasTransientFailures = results.Any(r => r.Status == "TransientFailure");
        var needsRetry = hasTransientFailures || waitingForEditLock;

        if (needsRetry && work.AttemptCount < work.MaxAttempts)
        {
            var delay = waitingForEditLock && !hasTransientFailures && work.AttemptCount == 1
                ? TimeSpan.FromSeconds(5)
                : ComputeBackoff(work.AttemptCount);
            work.State = "RetryPending";
            work.NextAttemptAtUtc = _timeProvider.GetUtcNow().Add(delay);
            work.LastErrorSummary = waitingForEditLock
                ? "Waiting for job edit lock to link the primary line-item image."
                : Truncate(results.FirstOrDefault(r => r.Status == "TransientFailure")?.ErrorSummary ?? "Transient supplier image fetch failure.", 500);
            work.WorkerClaimId = null;
            work.LeaseExpiresAtUtc = null;
            await _db.SaveChangesAsync(ct);

            await TryScheduleRetryAsync(work.Id, work.NextAttemptAtUtc, ct);
        }
        else
        {
            work.State = totalImported > 0
                ? (totalPermanentFailures == 0 && !needsRetry ? "Completed" : "CompletedWithErrors")
                : "Failed";
            work.LastErrorSummary = work.State == "Completed"
                ? null
                : Truncate(
                    waitingForEditLock
                        ? "Images were added to the media library, but the job edit lock remained busy."
                        : results.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.ErrorSummary))?.ErrorSummary
                          ?? "One or more supplier images could not be imported.",
                    500);
            work.WorkerClaimId = null;
            work.LeaseExpiresAtUtc = null;
            await _db.SaveChangesAsync(ct);
        }

        if (totalImported > 0 && firstImportedAssetId != Guid.Empty)
        {
            await _notifier.NotifyRecordChangedAsync(
                ModuleKeys.ImageLibrary,
                nameof(ImageAssetEntity),
                firstImportedAssetId,
                "image.imported",
                ct);
            await _notifier.NotifyRecordChangedAsync(
                ModuleKeys.JobLineItems,
                nameof(JobLineItemEntity),
                work.JobLineItemId,
                "lineitem.images.linked",
                ct);
        }

        var failedCount = totalPermanentFailures + results.Count(r => r.Status == "TransientFailure");
        return new LineItemImageImportRunResult(work.State, totalImported, failedCount, work.PrimaryImageLinked);
    }

    private async Task<Guid?> FindExistingProductImageAsync(Guid? productId, string sourceUrl, CancellationToken ct)
    {
        if (!productId.HasValue)
        {
            return null;
        }

        return await _db.ImageAssets.AsNoTracking()
            .Where(i => i.SourceProvenance == sourceUrl &&
                i.Associations.Any(a => a.DeletedAtUtc == null && a.ProductId == productId.Value))
            .OrderBy(i => i.CreatedAtUtc)
            .Select(i => (Guid?)i.Id)
            .FirstOrDefaultAsync(ct);
    }

    private async Task<bool> TryLinkPrimaryImageUnderEditLockAsync(
        LineItemImageImportWorkEntity work,
        Guid primaryImageAssetId,
        CancellationToken ct)
    {
        var currentLineItemImage = await _db.JobLineItems.AsNoTracking()
            .Where(l => l.Id == work.JobLineItemId && l.JobId == work.JobId)
            .Select(l => new { l.ImageAssetId })
            .FirstOrDefaultAsync(ct);
        if (currentLineItemImage is null)
        {
            return true;
        }

        if (currentLineItemImage.ImageAssetId.HasValue)
        {
            work.PrimaryImageLinked = true;
            return true;
        }

        var lease = await _editLocks.RequestModifyAsync(LockableRecordType.Job, work.JobId, ct);
        if (!lease.IsHeldByCurrentSession || !lease.LeaseId.HasValue || !lease.FencingVersion.HasValue)
        {
            if (lease.IsCurrentSessionQueued)
            {
                await _editLocks.CancelQueueEntryAsync(LockableRecordType.Job, work.JobId, ct);
            }
            return false;
        }

        try
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(ct);
            await _editLocks.EnsureActiveLeaseHeldAsync(
                LockableRecordType.Job,
                work.JobId,
                lease.LeaseId,
                lease.FencingVersion,
                ct);

            var entity = await _db.JobLineItems
                .FirstOrDefaultAsync(l => l.Id == work.JobLineItemId && l.JobId == work.JobId, ct);
            if (entity is not null && !entity.ImageAssetId.HasValue)
            {
                entity.ImageAssetId = primaryImageAssetId;
                await _db.SaveChangesAsync(ct);
            }

            await _editLocks.EnsureActiveLeaseHeldAsync(
                LockableRecordType.Job,
                work.JobId,
                lease.LeaseId,
                lease.FencingVersion,
                ct);
            await transaction.CommitAsync(ct);
            work.PrimaryImageLinked = true;
            return true;
        }
        finally
        {
            try
            {
                await _editLocks.ReleaseLeaseAsync(
                    LockableRecordType.Job,
                    work.JobId,
                    lease.LeaseId,
                    lease.FencingVersion,
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Could not release job edit lease after linking images for line item {LineItemId}.",
                    work.JobLineItemId);
            }
        }
    }

    private async Task RecordUnexpectedFailureAsync(
        LineItemImageImportWorkEntity work,
        string claimId,
        string errorMessage,
        CancellationToken ct)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var tracked = await _db.LineItemImageImportWork.FirstOrDefaultAsync(w => w.Id == work.Id, ct);
            if (tracked is null || !string.Equals(tracked.WorkerClaimId, claimId, StringComparison.Ordinal))
            {
                return;
            }

            if (tracked.AttemptCount < tracked.MaxAttempts)
            {
                tracked.State = "RetryPending";
                tracked.NextAttemptAtUtc = _timeProvider.GetUtcNow().Add(ComputeBackoff(tracked.AttemptCount));
            }
            else
            {
                tracked.State = "Failed";
            }
            tracked.LastErrorSummary = Truncate(errorMessage, 500);
            tracked.WorkerClaimId = null;
            tracked.LeaseExpiresAtUtc = null;
            await _db.SaveChangesAsync(ct);
            work.State = tracked.State;
        }
        catch (Exception saveEx)
        {
            _logger.LogError(saveEx, "Could not record failure state for image import work {WorkId}.", work.Id);
        }
    }

    private async Task TryScheduleRetryAsync(Guid workId, DateTimeOffset executeAtUtc, CancellationToken ct)
    {
        try
        {
            await _scheduler.ScheduleOneTimeAsync(
                ScheduledJobNames.ProcessLineItemImages,
                new ProcessLineItemImagesJobPayload(workId),
                executeAtUtc,
                $"Retry supplier image import for work {workId:D}",
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not schedule immediate TickerQ retry for work {WorkId}; sweep job will pick it up.", workId);
        }
    }

    private static TimeSpan ComputeBackoff(int attemptCount)
        => BackoffSchedule[Math.Clamp(attemptCount - 1, 0, BackoffSchedule.Length - 1)];

    private static T? Deserialize<T>(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return default;
        }
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOpts);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];
}
