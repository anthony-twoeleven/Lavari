using System.Text.Json;
using Lavari.Application.Abstractions;
using Lavari.Application.Services;
using Lavari.Domain.Errors;
using Lavari.Domain.Security;
using Lavari.Infrastructure.Integrations;
using Lavari.Infrastructure.Persistence;
using Lavari.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lavari.Infrastructure.Scheduling;

public sealed class SupplierProductImageImportProcessor : ISupplierProductImageImportProcessor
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
        public string Status { get; set; } = "Pending";
        public Guid? ImageAssetId { get; set; }
        public string? ErrorSummary { get; set; }
    }

    private readonly LavariDbContext _db;
    private readonly SupplierMediaAuthorization _authorization;
    private readonly ICurrentActorContextScope _actorScope;
    private readonly ISupplierImageFetcher _imageFetcher;
    private readonly IImageLibraryService _imageLibrary;
    private readonly IRealtimeNotifier _notifier;
    private readonly IBackgroundJobScheduler _scheduler;
    private readonly TimeProvider _timeProvider;
    private readonly IIdGenerator _ids;
    private readonly ILogger<SupplierProductImageImportProcessor> _logger;

    public SupplierProductImageImportProcessor(
        LavariDbContext db,
        SupplierMediaAuthorization authorization,
        ICurrentActorContextScope actorScope,
        ISupplierImageFetcher imageFetcher,
        IImageLibraryService imageLibrary,
        IRealtimeNotifier notifier,
        IBackgroundJobScheduler scheduler,
        TimeProvider timeProvider,
        IIdGenerator ids,
        ILogger<SupplierProductImageImportProcessor> logger)
    {
        _db = db;
        _authorization = authorization;
        _actorScope = actorScope;
        _imageFetcher = imageFetcher;
        _imageLibrary = imageLibrary;
        _notifier = notifier;
        _scheduler = scheduler;
        _timeProvider = timeProvider;
        _ids = ids;
        _logger = logger;
    }

    public async Task<int> ProcessDueWorkItemsAsync(int maxBatchSize = 10, CancellationToken ct = default)
    {
        var now = _timeProvider.GetUtcNow();
        var dueIds = await _db.SupplierProductImageImportWork.AsNoTracking()
            .Where(w =>
                ((w.State == "Queued" || w.State == "RetryPending") && w.NextAttemptAtUtc <= now) ||
                (w.State == "Processing" && w.LeaseExpiresAtUtc != null && w.LeaseExpiresAtUtc < now))
            .OrderBy(w => w.NextAttemptAtUtc)
            .Select(w => w.Id)
            .Take(Math.Clamp(maxBatchSize, 1, 50))
            .ToListAsync(ct);

        foreach (var workId in dueIds)
        {
            ct.ThrowIfCancellationRequested();
            await ProcessWorkItemAsync(workId, ct);
        }

        return dueIds.Count;
    }

    public async Task<SupplierProductImageImportRunResult> ProcessWorkItemAsync(Guid workId, CancellationToken ct = default)
    {
        var peek = await _db.SupplierProductImageImportWork.AsNoTracking()
            .Where(w => w.Id == workId)
            .Select(w => new { w.CorrelationId, w.State, w.NextAttemptAtUtc, w.LeaseExpiresAtUtc })
            .FirstOrDefaultAsync(ct);
        if (peek is null)
        {
            return new SupplierProductImageImportRunResult("NotFound", 0, 0);
        }

        var now = _timeProvider.GetUtcNow();
        var claimable =
            ((peek.State is "Queued" or "RetryPending") && peek.NextAttemptAtUtc <= now) ||
            (peek.State == "Processing" && peek.LeaseExpiresAtUtc.HasValue && peek.LeaseExpiresAtUtc.Value < now);
        if (!claimable)
        {
            return new SupplierProductImageImportRunResult(peek.State, 0, 0);
        }

        var correlationId = string.IsNullOrWhiteSpace(peek.CorrelationId)
            ? _ids.NewId().ToString("N")
            : peek.CorrelationId;
        var serviceActor = await _authorization.AuthorizeServicePrincipalAsync(
            correlationId,
            $"supplier-product-media-{workId:N}",
            ct);
        using (_actorScope.Use(serviceActor))
        {
            var claimId = _ids.NewId().ToString("N");
            var work = await TryClaimWorkItemAsync(workId, claimId, now, ct);
            if (work is null)
            {
                var currentState = await _db.SupplierProductImageImportWork.AsNoTracking()
                    .Where(w => w.Id == workId)
                    .Select(w => w.State)
                    .FirstOrDefaultAsync(ct) ?? "NotFound";
                return new SupplierProductImageImportRunResult(currentState, 0, 0);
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
                    "Unexpected failure while processing supplier product image import work {WorkId} (CorrelationId={CorrelationId}, ExceptionType={ExceptionType}).",
                    work.Id,
                    correlationId,
                    ex.GetType().Name);
                await RecordUnexpectedFailureAsync(work, claimId, ex.GetType().Name, CancellationToken.None);
                return new SupplierProductImageImportRunResult(work.State, 0, 0);
            }
        }
    }

    private async Task<SupplierProductImageImportWorkEntity?> TryClaimWorkItemAsync(
        Guid workId,
        string claimId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var work = await _db.SupplierProductImageImportWork.FirstOrDefaultAsync(w => w.Id == workId, ct);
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

    private async Task<SupplierProductImageImportRunResult> ExecuteClaimedWorkAsync(
        SupplierProductImageImportWorkEntity work,
        string claimId,
        CancellationToken ct)
    {
        try
        {
            await _authorization.VerifyProductInitiatingUserAsync(work.InitiatingUserId, ct);
        }
        catch (ServiceException ex) when (ex is ForbiddenServiceException or NotFoundServiceException or UnauthorizedServiceException)
        {
            work.State = "Cancelled";
            work.LastErrorSummary = Truncate(ex.Message, 500);
            work.WorkerClaimId = null;
            work.LeaseExpiresAtUtc = null;
            await _db.SaveChangesAsync(ct);
            return new SupplierProductImageImportRunResult("Cancelled", 0, 0);
        }

        var product = await _db.Products.AsNoTracking()
            .Where(p => p.Id == work.ProductId)
            .Select(p => new { p.Id })
            .FirstOrDefaultAsync(ct);
        if (product is null)
        {
            work.State = "Cancelled";
            work.LastErrorSummary = "Catalog product is no longer active.";
            work.WorkerClaimId = null;
            work.LeaseExpiresAtUtc = null;
            await _db.SaveChangesAsync(ct);
            return new SupplierProductImageImportRunResult("Cancelled", 0, 0);
        }

        var sourceUrls = Deserialize<List<string>>(work.SourceImageUrlsJson) ?? [];
        var results = Deserialize<List<UrlImportEntry>>(work.ImportedResultsJson) ?? [];
        var resultsByUrl = results.ToDictionary(r => r.Url, StringComparer.Ordinal);
        foreach (var url in sourceUrls.Distinct(StringComparer.Ordinal))
        {
            if (!resultsByUrl.ContainsKey(url))
            {
                var entry = new UrlImportEntry { Url = url };
                results.Add(entry);
                resultsByUrl[url] = entry;
            }
        }

        var imported = 0;
        var transientErrors = 0;
        for (var i = 0; i < results.Count; i++)
        {
            var entry = results[i];
            if (entry.Status is "Imported" or "PermanentFailure")
            {
                continue;
            }
            if (!await RenewClaimAsync(work, claimId, ct))
            {
                return new SupplierProductImageImportRunResult(work.State, imported, transientErrors);
            }

            try
            {
                if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out var uri) ||
                    !PublicSupplierPageFetcher.IsSafePublicImageUri(uri))
                {
                    throw new ValidationServiceException(
                        "Supplier image URL is not an allowed public HTTP(S) image address.",
                        ErrorCodes.InvalidImageUpload);
                }

                var assetId = await FindExistingProductImageAsync(work.ProductId, entry.Url, ct);
                if (!assetId.HasValue)
                {
                    var fetched = await _imageFetcher.FetchImageAsync(uri, ct);
                    var uploaded = await _imageLibrary.UploadAsync(
                        title: Truncate($"{work.ProductTitle} (supplier image {i + 1})", 200),
                        description: Truncate($"Imported from supplier page for product '{work.ProductTitle}'.", 500),
                        sourceProvenance: Truncate(entry.Url, 2000),
                        rightsConfirmed: true,
                        isGlobalLibrary: false,
                        clientId: null,
                        jobId: null,
                        productId: work.ProductId,
                        moodBoardId: null,
                        rawBytes: fetched.Bytes,
                        declaredContentType: fetched.ContentType,
                        ct: ct);
                    assetId = uploaded.Id;
                }

                entry.Status = "Imported";
                entry.ImageAssetId = assetId.Value;
                entry.ErrorSummary = null;
                imported++;
            }
            catch (ValidationServiceException ex)
            {
                entry.Status = "PermanentFailure";
                entry.ErrorSummary = Truncate(ex.Message, 500);
            }
            catch (ExternalIntegrationServiceException ex)
            {
                entry.Status = "TransientFailure";
                entry.ErrorSummary = Truncate(ex.Message, 500);
                transientErrors++;
            }

            work.ImportedResultsJson = JsonSerializer.Serialize(results, JsonOpts);
            await _db.SaveChangesAsync(ct);
        }

        var permanentErrors = results.Count(r => r.Status == "PermanentFailure");
        transientErrors = results.Count(r => r.Status == "TransientFailure");
        if (transientErrors > 0 && work.AttemptCount < work.MaxAttempts)
        {
            work.State = "RetryPending";
            work.NextAttemptAtUtc = _timeProvider.GetUtcNow().Add(ComputeBackoff(work.AttemptCount));
        }
        else
        {
            work.State = transientErrors > 0
                ? "Failed"
                : permanentErrors > 0 ? "CompletedWithErrors" : "Completed";
        }

        work.LastErrorSummary = results
            .Where(r => r.Status is "TransientFailure" or "PermanentFailure")
            .Select(r => r.ErrorSummary)
            .FirstOrDefault(error => !string.IsNullOrWhiteSpace(error));
        work.WorkerClaimId = null;
        work.LeaseExpiresAtUtc = null;
        work.ImportedResultsJson = JsonSerializer.Serialize(results, JsonOpts);
        await _db.SaveChangesAsync(ct);

        if (imported > 0)
        {
            var importedIds = results
                .Where(r => r.Status == "Imported" && r.ImageAssetId.HasValue)
                .Select(r => r.ImageAssetId!.Value)
                .Distinct()
                .ToArray();
            foreach (var importedId in importedIds)
            {
                await _notifier.NotifyRecordChangedAsync(
                    ModuleKeys.ImageLibrary,
                    nameof(ImageAssetEntity),
                    importedId,
                    "image.imported",
                    ct);
            }
        }

        if (work.State == "RetryPending")
        {
            await TryScheduleRetryAsync(work.Id, work.NextAttemptAtUtc, ct);
        }

        return new SupplierProductImageImportRunResult(
            work.State,
            results.Count(r => r.Status == "Imported"),
            permanentErrors + transientErrors);
    }

    private async Task<bool> RenewClaimAsync(
        SupplierProductImageImportWorkEntity work,
        string claimId,
        CancellationToken ct)
    {
        if (!string.Equals(work.WorkerClaimId, claimId, StringComparison.Ordinal))
        {
            return false;
        }

        work.LeaseExpiresAtUtc = _timeProvider.GetUtcNow().Add(ClaimLeaseDuration);
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (ConflictServiceException)
        {
            _db.ChangeTracker.Clear();
            return false;
        }
    }

    private Task<Guid?> FindExistingProductImageAsync(Guid productId, string sourceUrl, CancellationToken ct)
        => _db.ImageAssets.AsNoTracking()
            .Where(i => i.SourceProvenance == sourceUrl &&
                i.Associations.Any(a => a.DeletedAtUtc == null && a.ProductId == productId))
            .OrderBy(i => i.CreatedAtUtc)
            .Select(i => (Guid?)i.Id)
            .FirstOrDefaultAsync(ct);

    private async Task RecordUnexpectedFailureAsync(
        SupplierProductImageImportWorkEntity work,
        string claimId,
        string errorMessage,
        CancellationToken ct)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var tracked = await _db.SupplierProductImageImportWork.FirstOrDefaultAsync(w => w.Id == work.Id, ct);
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
            if (tracked.State == "RetryPending")
            {
                await TryScheduleRetryAsync(tracked.Id, tracked.NextAttemptAtUtc, CancellationToken.None);
            }
        }
        catch (Exception saveEx)
        {
            _logger.LogError(saveEx, "Could not record failure state for supplier product image import work {WorkId}.", work.Id);
        }
    }

    private async Task TryScheduleRetryAsync(Guid workId, DateTimeOffset executeAtUtc, CancellationToken ct)
    {
        try
        {
            await _scheduler.ScheduleOneTimeAsync(
                ScheduledJobNames.ProcessSupplierProductImages,
                new ProcessSupplierProductImagesJobPayload(workId),
                executeAtUtc,
                $"Retry supplier product image import for work {workId:D}",
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not schedule immediate retry for supplier product image work {WorkId}; periodic sweep will pick it up.", workId);
        }
    }

    private static TimeSpan ComputeBackoff(int attemptCount)
        => BackoffSchedule[Math.Clamp(attemptCount - 1, 0, BackoffSchedule.Length - 1)];

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private static T? Deserialize<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOpts)
                ?? throw new InvalidDataException("Supplier product image import data is empty.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Supplier product image import data is invalid.", ex);
        }
    }
}
