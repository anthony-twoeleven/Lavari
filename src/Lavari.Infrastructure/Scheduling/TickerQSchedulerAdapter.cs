using Lavari.Application.Abstractions;
using Lavari.Application.Locking;
using Lavari.Domain.Errors;
using Lavari.Infrastructure.Integrations;
using Microsoft.Extensions.Logging;
using TickerQ.Utilities;
using TickerQ.Utilities.Base;
using TickerQ.Utilities.Entities;
using TickerQ.Utilities.Interfaces.Managers;

namespace Lavari.Infrastructure.Scheduling;

public static class ScheduledJobNames
{
    public const string SweepExpiredEditLeases = "Lavari.SweepExpiredEditLeases";
    public const string ProcessLineItemImages = "Lavari.ProcessLineItemImages";
    public const string SweepPendingLineItemImageImports = "Lavari.SweepPendingLineItemImageImports";
    public const string ProcessSupplierProductImages = "Lavari.ProcessSupplierProductImages";
    public const string SweepPendingSupplierProductImageImports = "Lavari.SweepPendingSupplierProductImageImports";
}

public sealed record ProcessLineItemImagesJobPayload(Guid WorkId);
public sealed record ProcessSupplierProductImagesJobPayload(Guid WorkId);

/// <summary>
/// Open-source TickerQ 10.4.0 (MIT/Apache-2.0) adapter behind Lavari's replaceable IBackgroundJobScheduler abstraction.
/// </summary>
public sealed class TickerQSchedulerAdapter : IBackgroundJobScheduler
{
    private readonly ITimeTickerManager<TimeTickerEntity> _timeTickerManager;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<TickerQSchedulerAdapter> _logger;

    public TickerQSchedulerAdapter(
        ITimeTickerManager<TimeTickerEntity> timeTickerManager,
        TimeProvider timeProvider,
        ILogger<TickerQSchedulerAdapter> logger)
    {
        _timeTickerManager = timeTickerManager;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task<Guid> ScheduleOneTimeAsync<TPayload>(
        string functionName,
        TPayload payload,
        DateTimeOffset executeAtUtc,
        string? description = null,
        CancellationToken ct = default) where TPayload : notnull
    {
        var entity = new TimeTickerEntity
        {
            Id = Guid.CreateVersion7(_timeProvider.GetUtcNow()),
            Function = functionName,
            ExecutionTime = executeAtUtc.UtcDateTime,
            Request = TickerHelper.CreateTickerRequest(payload),
            Description = description ?? functionName,
            Retries = 3,
            RetryIntervals = [15, 60, 180]
        };

        try
        {
            var result = await _timeTickerManager.AddAsync(entity, ct).ConfigureAwait(false);
            if (!result.IsSucceeded)
            {
                throw new ExternalIntegrationServiceException(
                    "Background processing could not be scheduled.",
                    possibleCause: "Ask an administrator to check the background scheduler.",
                    technicalDetails: result.Exception?.GetType().Name,
                    failureClassification: "scheduler_rejected",
                    externalExceptionType: result.Exception?.GetType().Name);
            }

            return entity.Id;
        }
        catch (ExternalIntegrationServiceException ex)
        {
            ExternalServiceLogging.LogFailure(
                _logger, "TickerQ", "ScheduleOneTime", "scheduler_rejected",
                exceptionType: ex.ExternalExceptionType ?? ex.GetType().Name);
            throw new ExternalIntegrationServiceException(
                "Background processing could not be scheduled.",
                possibleCause: "Ask an administrator to check the background scheduler.",
                technicalDetails: ex.ExternalExceptionType ?? ex.GetType().Name,
                failureClassification: "scheduler_rejected",
                externalExceptionType: ex.ExternalExceptionType ?? ex.GetType().Name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ExternalServiceLogging.LogFailure(
                _logger, "TickerQ", "ScheduleOneTime", "scheduler_request",
                exceptionType: ex.GetType().Name);
            throw new ExternalIntegrationServiceException(
                "Background processing could not be scheduled.",
                possibleCause: "Ask an administrator to check the background scheduler.",
                technicalDetails: ex.GetType().Name,
                failureClassification: "scheduler_request",
                externalExceptionType: ex.GetType().Name);
        }
    }

    public Task<Guid> EnqueueImmediateAsync<TPayload>(
        string functionName,
        TPayload payload,
        string? description = null,
        CancellationToken ct = default) where TPayload : notnull
        => ScheduleOneTimeAsync(functionName, payload, _timeProvider.GetUtcNow(), description, ct);
}

public sealed class ScheduledMaintenanceJobs
{
    private readonly IEditLockService _editLocks;
    private readonly ILineItemImageImportProcessor _imageImportProcessor;
    private readonly ISupplierProductImageImportProcessor _productImageImportProcessor;
    private readonly ILogger<ScheduledMaintenanceJobs> _logger;

    public ScheduledMaintenanceJobs(
        IEditLockService editLocks,
        ILineItemImageImportProcessor imageImportProcessor,
        ISupplierProductImageImportProcessor productImageImportProcessor,
        ILogger<ScheduledMaintenanceJobs> logger)
    {
        _editLocks = editLocks;
        _imageImportProcessor = imageImportProcessor;
        _productImageImportProcessor = productImageImportProcessor;
        _logger = logger;
    }

    [TickerFunction(ScheduledJobNames.SweepExpiredEditLeases, cronExpression: "0 */1 * * * *")]
    public async Task SweepExpiredEditLeasesAsync(TickerFunctionContext context, CancellationToken cancellationToken)
    {
        var swept = await _editLocks.SweepExpiredLeasesAsync(cancellationToken).ConfigureAwait(false);
        if (swept > 0)
        {
            _logger.LogInformation("Scheduled lease sweep expired {Count} edit lease(s) (TickerJobId={JobId})", swept, context.Id);
        }
    }

    [TickerFunction(ScheduledJobNames.ProcessLineItemImages)]
    public async Task ProcessLineItemImagesAsync(
        TickerFunctionContext<ProcessLineItemImagesJobPayload> context,
        CancellationToken cancellationToken)
    {
        if (context.Request is null || context.Request.WorkId == Guid.Empty)
        {
            return;
        }

        var result = await _imageImportProcessor
            .ProcessWorkItemAsync(context.Request.WorkId, cancellationToken)
            .ConfigureAwait(false);
        _logger.LogInformation(
            "Processed supplier image import work {WorkId}: State={State}, Imported={Imported}, Failed={Failed}, PrimaryLinked={Linked} (TickerJobId={JobId})",
            context.Request.WorkId,
            result.State,
            result.ImportedCount,
            result.FailedCount,
            result.PrimaryImageLinked,
            context.Id);
    }

    [TickerFunction(ScheduledJobNames.ProcessSupplierProductImages)]
    public async Task ProcessSupplierProductImagesAsync(
        TickerFunctionContext<ProcessSupplierProductImagesJobPayload> context,
        CancellationToken cancellationToken)
    {
        if (context.Request is null || context.Request.WorkId == Guid.Empty)
        {
            return;
        }

        var result = await _productImageImportProcessor
            .ProcessWorkItemAsync(context.Request.WorkId, cancellationToken)
            .ConfigureAwait(false);
        _logger.LogInformation(
            "Processed supplier product image import work {WorkId}: State={State}, Imported={Imported}, Failed={Failed} (TickerJobId={JobId})",
            context.Request.WorkId,
            result.State,
            result.ImportedCount,
            result.FailedCount,
            context.Id);
    }

    [TickerFunction(ScheduledJobNames.SweepPendingLineItemImageImports, cronExpression: "*/30 * * * * *")]
    public async Task SweepPendingLineItemImageImportsAsync(
        TickerFunctionContext context,
        CancellationToken cancellationToken)
    {
        var processed = await _imageImportProcessor
            .ProcessDueWorkItemsAsync(maxBatchSize: 10, cancellationToken)
            .ConfigureAwait(false);
        if (processed > 0)
        {
            _logger.LogInformation(
                "Scheduled supplier image import sweep processed {Count} work item(s) (TickerJobId={JobId})",
                processed,
                context.Id);
        }
    }

    [TickerFunction(ScheduledJobNames.SweepPendingSupplierProductImageImports, cronExpression: "*/30 * * * * *")]
    public async Task SweepPendingSupplierProductImageImportsAsync(
        TickerFunctionContext context,
        CancellationToken cancellationToken)
    {
        var processed = await _productImageImportProcessor
            .ProcessDueWorkItemsAsync(maxBatchSize: 10, cancellationToken)
            .ConfigureAwait(false);
        if (processed > 0)
        {
            _logger.LogInformation(
                "Scheduled supplier product image import sweep processed {Count} work item(s) (TickerJobId={JobId})",
                processed,
                context.Id);
        }
    }
}

public sealed class NullBackgroundJobScheduler : IBackgroundJobScheduler
{
    public NullBackgroundJobScheduler(TimeProvider timeProvider) => ArgumentNullException.ThrowIfNull(timeProvider);

    public Task<Guid> ScheduleOneTimeAsync<TPayload>(
        string functionName,
        TPayload payload,
        DateTimeOffset executeAtUtc,
        string? description = null,
        CancellationToken ct = default) where TPayload : notnull
        => Unavailable(ct);

    public Task<Guid> EnqueueImmediateAsync<TPayload>(
        string functionName,
        TPayload payload,
        string? description = null,
        CancellationToken ct = default) where TPayload : notnull
        => Unavailable(ct);

    private static Task<Guid> Unavailable(CancellationToken ct)
        => ct.IsCancellationRequested
            ? Task.FromCanceled<Guid>(ct)
            : Task.FromException<Guid>(new ExternalIntegrationServiceException(
                "Background processing is unavailable.",
                possibleCause: "Ask an administrator to configure a durable scheduler."));
}
