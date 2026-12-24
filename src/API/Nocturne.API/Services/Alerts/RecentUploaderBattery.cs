using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Battery;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The level an <c>uploader_battery</c> condition reads: only one from the last
/// <see cref="UploaderBatterySelection.RecentWindowMinutes"/> minutes counts
/// (<see cref="IUploaderSnapshotRepository.GetWeakestBatteryAsync"/>).
/// </summary>
internal static class RecentUploaderBattery
{
    public static Task<int?> ReadAsync(
        IUploaderSnapshotRepository snapshots, DateTime now, DateTime notAfter, CancellationToken ct) =>
        snapshots.GetWeakestBatteryAsync(now.AddMinutes(-UploaderBatterySelection.RecentWindowMinutes), notAfter, ct);
}
