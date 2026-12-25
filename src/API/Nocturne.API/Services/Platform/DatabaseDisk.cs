using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;

namespace Nocturne.API.Services.Platform;

/// <summary>
/// The room on a disk, in bytes. <paramref name="FreeBytes"/> is what PostgreSQL can still write, which leaves out the
/// blocks a file system keeps for root, so with <paramref name="UsedBytes"/> it can come to less than
/// <paramref name="TotalBytes"/>.
/// </summary>
public sealed record DiskSpace(long TotalBytes, long UsedBytes, long FreeBytes);

/// <summary>The disk that holds the database, as the operator points at it (<see cref="DbSizeOptions.DataPath"/>).</summary>
public interface IDatabaseDisk
{
    /// <summary>Whether a directory on the database's disk is named. It is not for a database on another server.</summary>
    bool IsNamed { get; }

    /// <summary>The disk's room now, or null when no directory is named or the one named cannot be read.</summary>
    DiskSpace? Read();
}

/// <remarks>
/// It asks the file system of an empty directory that lies on the same disk, never the database's own directory: the
/// API has no way to the files of the tenants it holds. On storage that is allocated as it is used (LVM thin, ZFS,
/// btrfs) the file system can report room its pool no longer has.
/// </remarks>
public sealed class DatabaseDisk(IOptions<DbSizeOptions> options, ILogger<DatabaseDisk> logger) : IDatabaseDisk
{
    private readonly string? _path = options.Value.DataPath is { } path && !string.IsNullOrWhiteSpace(path) ? path.Trim() : null;
    private int _told;

    public bool IsNamed => _path is not null;

    public DiskSpace? Read()
    {
        if (_path is null)
            return null;

        try
        {
            // A path that does not exist would be read as the disk of nothing in particular on some systems.
            if (!Directory.Exists(_path))
                throw new DirectoryNotFoundException($"{_path} does not exist.");

            var disk = new DriveInfo(_path);
            return new DiskSpace(disk.TotalSize, disk.TotalSize - disk.TotalFreeSpace, disk.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (Interlocked.Exchange(ref _told, 1) == 0)
                logger.LogWarning(
                    ex, "Could not read the free space of {Setting}, so the database is measured against the configured size",
                    $"{DbSizeOptions.SectionName}:{nameof(DbSizeOptions.DataPath)}");
            return null;
        }
    }
}
