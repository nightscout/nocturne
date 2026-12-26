namespace Nocturne.API.Configuration;

/// <summary>
/// The size a tenant's store is measured against by the <c>dbsize</c> property, and where the disk of the
/// database is. Bound to the <c>DbSize</c> configuration section.
/// </summary>
public sealed class DbSizeOptions
{
    public const string SectionName = "DbSize";

    /// <summary>Budget for one tenant's data and indexes, in MiB.</summary>
    public int MaxMiB { get; set; } = 2048;

    /// <summary>
    /// An empty directory on the disk that holds the database, for the platform administrator's view of its room.
    /// Unset for a database on another server. <c>dbsize</c> does not follow it: every member of a tenant reads that,
    /// and the state of the host is the administrator's.
    /// </summary>
    public string? DataPath { get; set; }

    public long MaxBytes => (long)Math.Max(MaxMiB, 1) * 1024 * 1024;
}
