namespace Lavari.Contracts.Business;

public sealed record SupplierDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public string? Address { get; init; }
    public string? Contacts { get; init; }
    public string? Links { get; init; }
    public string? Notes { get; init; }
    public required string ConcurrencyToken { get; init; }
    public required bool IsDeleted { get; init; }
}

public sealed record UpsertSupplierRequest
{
    public required string Name { get; init; }
    public string? Address { get; init; }
    public string? Contacts { get; init; }
    public string? Links { get; init; }
    public string? Notes { get; init; }
    public string? ConcurrencyToken { get; init; }
}

public sealed record SupplierProductDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string ConcurrencyToken { get; init; }
}

public sealed record SupplierProductMatchDto
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string SupplierUrl { get; init; }
    public required string ConcurrencyToken { get; init; }
}

public sealed record SupplierProductMatchesDto
{
    public required IReadOnlyList<SupplierProductMatchDto> Items { get; init; }
    public int? NextOffset { get; init; }
}

public sealed record SetProductSupplierRequest
{
    public Guid? SupplierId { get; init; }
    public required string ConcurrencyToken { get; init; }
}
