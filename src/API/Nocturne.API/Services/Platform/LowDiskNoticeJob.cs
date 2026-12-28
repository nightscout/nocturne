using System.Globalization;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Platform;

/// <summary>
/// Tells every platform admin, once each, that the disk of the database has less than <see cref="LowBytes"/> free, and
/// archives the notice once <see cref="RoomAgainBytes"/> is. PostgreSQL stops when its disk is full, and Nocturne with it.
/// </summary>
/// <remarks>
/// The room of one disk goes up and down by itself as PostgreSQL recycles its log, so the notice ends at a higher mark
/// than it starts at. Each time the disk runs low is an occurrence of its own, named by the time it began, which the
/// job keeps in its cursor. The run that finds the disk low only keeps that time, and the next one, due at once, sends:
/// a run that fails part way loses its cursor, so an occurrence it named itself would be sent again to those already
/// told. A disk that cannot be read now changes nothing.
/// </remarks>
public class LowDiskNoticeJob(IDatabaseDisk disk, OwnerNotices notices) : IScheduledJob
{
    internal const string JobName = "low-disk-notice";

    internal const string AuditEndpoint = "service:low-disk-notice";

    public const string Source = "database-disk";

    /// <summary>2 GB as the interface counts it: a fifth of 10 GB, the smallest disk the install guides name.</summary>
    internal const long LowBytes = 2L << 30;

    /// <summary>2.5 GB.</summary>
    internal const long RoomAgainBytes = 5L << 29;

    internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var lowSince = run.Cursor?.At;
        var space = disk.Read();
        if (space is not null || !disk.IsNamed)
        {
            var low = space is not null && space.FreeBytes < (lowSince is null ? LowBytes : RoomAgainBytes);
            if (low && lowSince is null)
                return JobOutcome.Resume(new JobCursor(At: run.StartedAt), run.StartedAt);

            lowSince = low ? lowSince : null;
            await notices.ReconcilePlatformAdminsAsync(NoticeOf(lowSince ?? run.StartedAt), clear: !low, AuditEndpoint, ct);
        }

        return JobOutcome.Resume(lowSince is null ? null : new JobCursor(At: lowSince), run.StartedAt + CheckInterval);
    }

    internal static OwnerNotice NoticeOf(DateTimeOffset lowSince) => new(
        Source, "database_disk_low", InAppNotificationType.SystemDatabaseDiskLow,
        lowSince.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        NotificationLabel.DatabaseDiskLow, NotificationUrgency.Warn)
    {
        Subtitle = NotificationLabel.DatabaseDiskLowSubtitle,
    };
}
