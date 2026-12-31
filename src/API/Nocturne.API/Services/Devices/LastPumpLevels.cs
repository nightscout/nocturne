using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Devices;

/// <summary>
/// The newest pump status with its levels. A level a CareLink status leaves out is the last one before it, with the time
/// of the status it came from (<see cref="CareLinkLevels"/>).
/// </summary>
/// <param name="Newest">The newest status.</param>
/// <param name="ReservoirFrom">The status <see cref="Reservoir"/> is of.</param>
/// <param name="BatteryFrom">The status <see cref="BatteryPercent"/> is of.</param>
public sealed record LastPumpLevels(PumpSnapshot Newest, PumpSnapshot ReservoirFrom, PumpSnapshot BatteryFrom)
{
    public double? Reservoir => CareLinkLevels.ReservoirOf(ReservoirFrom);

    public int? BatteryPercent => CareLinkLevels.BatteryOf(BatteryFrom);

    /// <summary>When the pump last held <see cref="Reservoir"/> (<see cref="ChartDataService.PumpContactMills"/>); null without one.</summary>
    public long? ReservoirMills => Reservoir is null ? null : ChartDataService.PumpContactMills(ReservoirFrom);

    /// <summary>When the pump last held <see cref="BatteryPercent"/>; null without one.</summary>
    public long? BatteryMills => BatteryPercent is null ? null : ChartDataService.PumpContactMills(BatteryFrom);

    /// <summary>The levels as of <paramref name="asOf"/> (null reads the newest there is); null when no status is stored.</summary>
    public static async Task<LastPumpLevels?> ReadAsync(IPumpSnapshotRepository pumps, DateTime? asOf, CancellationToken ct)
    {
        if (await pumps.GetLatestAsync(asOf, ct) is not { } newest)
            return null;

        return new LastPumpLevels(
            newest, await FromAsync(pumps, newest, PumpLevel.Reservoir, ct), await FromAsync(pumps, newest, PumpLevel.Battery, ct));
    }

    /// <summary>The status the <paramref name="level"/> of <paramref name="newest"/> is of.</summary>
    public static async Task<PumpSnapshot> FromAsync(
        IPumpSnapshotRepository pumps, PumpSnapshot newest, PumpLevel level, CancellationToken ct) =>
        CareLinkLevels.LeavesOut(newest, level) && await pumps.GetLastWithLevelAsync(newest, level, ct) is { } last ? last : newest;

    /// <summary>The levels of <paramref name="newest"/> among <paramref name="snapshots"/>, which are oldest first.</summary>
    public static LastPumpLevels? Among(IReadOnlyList<PumpSnapshot> snapshots, PumpSnapshot? newest)
    {
        return newest is null ? null : new LastPumpLevels(newest, From(PumpLevel.Reservoir), From(PumpLevel.Battery));

        PumpSnapshot From(PumpLevel level) =>
            CareLinkLevels.LeavesOut(newest, level)
                ? snapshots.LastOrDefault(s => CareLinkLevels.MayStandFor(s, newest, level)) ?? newest
                : newest;
    }
}
