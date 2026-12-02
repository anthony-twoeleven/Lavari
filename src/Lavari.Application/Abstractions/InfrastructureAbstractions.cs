namespace Lavari.Application.Abstractions;

public interface IBackgroundJobScheduler
{
    Task<Guid> ScheduleOneTimeAsync<TPayload>(
        string functionName,
        TPayload payload,
        DateTimeOffset executeAtUtc,
        string? description = null,
        CancellationToken ct = default) where TPayload : notnull;

    Task<Guid> EnqueueImmediateAsync<TPayload>(
        string functionName,
        TPayload payload,
        string? description = null,
        CancellationToken ct = default) where TPayload : notnull;
}

public interface IPrivateFileStore
{
    string StorageRoot { get; }
    Task<string> SaveAsync(string category, string extension, ReadOnlyMemory<byte> content, CancellationToken ct = default);
    Task<byte[]> ReadAsync(string storageKey, CancellationToken ct = default);
    Task<bool> ExistsAsync(string storageKey, CancellationToken ct = default);
    Task DeleteTemporaryAsync(string storageKey, CancellationToken ct = default);
}

public interface ISupplierPageFetcher
{
    Task<string> FetchTextAsync(Uri sourceUri, CancellationToken ct = default);
}

public sealed record FetchedSupplierImage(byte[] Bytes, string? ContentType);

public interface ISupplierImageFetcher
{
    Task<FetchedSupplierImage> FetchImageAsync(Uri imageUri, CancellationToken ct = default);
}

public sealed record LineItemImageImportRunResult(
    string State,
    int ImportedCount,
    int FailedCount,
    bool PrimaryImageLinked);

public interface ILineItemImageImportProcessor
{
    Task<LineItemImageImportRunResult> ProcessWorkItemAsync(Guid workId, CancellationToken ct = default);
    Task<int> ProcessDueWorkItemsAsync(int maxBatchSize = 10, CancellationToken ct = default);
}

public sealed record SupplierProductImageImportRunResult(string State, int ImportedCount, int FailedCount);

public interface ISupplierProductImageImportProcessor
{
    Task<SupplierProductImageImportRunResult> ProcessWorkItemAsync(Guid workId, CancellationToken ct = default);
    Task<int> ProcessDueWorkItemsAsync(int maxBatchSize = 10, CancellationToken ct = default);
}

public interface IRealtimeNotifier
{
    Task NotifyRecordChangedAsync(string moduleKey, string recordType, Guid recordId, string eventType, CancellationToken ct = default);
    Task NotifyUserAsync(Guid userId, string category, string title, string message, string? recordType, Guid? recordId, CancellationToken ct = default);
}
