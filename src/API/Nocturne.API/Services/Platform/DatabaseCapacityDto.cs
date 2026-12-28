namespace Nocturne.API.Services.Platform;

/// <summary>
/// What the instance's database holds and how it is shared out, for a platform administrator.
/// Every figure is in bytes. <paramref name="UsedPercent"/> is the whole database against
/// <paramref name="BudgetBytes"/>, the configured <c>DbSize:MaxMiB</c>. <paramref name="Disk"/> is the disk that holds
/// the database, or null when it is not known (<see cref="IDatabaseDisk"/>).
/// </summary>
public sealed record DatabaseCapacityDto(
    long DatabaseSizeBytes,
    long DataSizeBytes,
    long IndexSizeBytes,
    int TenantCount,
    long AverageTenantBytes,
    long LargestTenantBytes,
    long BudgetBytes,
    int UsedPercent,
    List<TenantStoreSizeDto> Tenants,
    DatabaseDiskDto? Disk);

/// <summary>
/// How full the disk that holds the database is, with everything else that is on it.
/// <paramref name="UsedPercent"/> is of the room PostgreSQL can use, as <c>df</c> reports it.
/// </summary>
public sealed record DatabaseDiskDto(long TotalBytes, long UsedBytes, long FreeBytes, int UsedPercent)
{
    public static DatabaseDiskDto Of(DiskSpace space) => new(
        space.TotalBytes, space.UsedBytes, space.FreeBytes,
        space.UsedBytes + space.FreeBytes is > 0 and var usable ? (int)Math.Ceiling(space.UsedBytes * 100.0 / usable) : 0);
}

/// <summary>One tenant's estimated share of the database. See <see cref="IStoreSizeReader"/>.</summary>
public sealed record TenantStoreSizeDto(
    Guid TenantId,
    string Slug,
    string DisplayName,
    long DataSizeBytes,
    long IndexSizeBytes);
