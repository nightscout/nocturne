using Nocturne.Core.Constants;

namespace Nocturne.Core.Models.V4;

/// <summary>A level of a pump that a status can leave out.</summary>
public enum PumpLevel
{
    /// <summary><see cref="PumpSnapshot.Reservoir"/>.</summary>
    Reservoir,

    /// <summary><see cref="PumpSnapshot.BatteryPercent"/>.</summary>
    Battery,
}

/// <summary>What counts as a level of a battery or a reservoir that CareLink sent.</summary>
/// <remarks>
/// CareLink sends 0, with a fresh upload time, while the uplink of the pump has a gap and while the pump rewinds in the
/// middle of a reservoir change. A 0 is thus no proof that a consumable ran out, and it is not stored: that status has no
/// level. So a level can be missing between good ones, and the last one before it still stands
/// (<see cref="LeavesOut"/>, <see cref="MayStandFor"/>). A pump of another source that reports no level has none, and an
/// earlier one may be of a pod that is gone, so nothing stands for it.
/// <para>
/// Statuses stored before this rule keep their 0, which the methods here read as no level.
/// </para>
/// </remarks>
public static class CareLinkLevels
{
    /// <summary>How long before a status without a level the last level can be and still stand.</summary>
    public static readonly TimeSpan LastLevelReach = TimeSpan.FromDays(14);

    private const string DeviceNamePrefix = "CareLink";

    /// <summary>The name a CareLink status is stored under, which a copy of it on another instance keeps.</summary>
    public static string DeviceName(string? family) => $"{DeviceNamePrefix} {family ?? "Unknown"}";

    /// <summary>Whether <paramref name="device"/> is the name of a device CareLink sent (<see cref="DeviceName"/>).</summary>
    public static bool IsFrom(string? device) =>
        device?.StartsWith(DeviceNamePrefix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Whether a value CareLink sent is a level.</summary>
    public static bool IsLevel(double value) => value > 0;

    /// <summary><paramref name="value"/>, or null when it is no level.</summary>
    public static double? Of(double? value) => value is { } level && IsLevel(level) ? value : null;

    /// <inheritdoc cref="Of(double?)"/>
    public static int? Of(int? value) => value is { } level && IsLevel(level) ? value : null;

    /// <summary>The reservoir of <paramref name="snapshot"/>, null when it has no level.</summary>
    public static double? ReservoirOf(PumpSnapshot snapshot) =>
        IsFromCareLink(snapshot) ? Of(snapshot.Reservoir) : snapshot.Reservoir;

    /// <summary>The battery percentage of <paramref name="snapshot"/>, null when it has no level.</summary>
    public static int? BatteryOf(PumpSnapshot snapshot) =>
        IsFromCareLink(snapshot) ? Of(snapshot.BatteryPercent) : snapshot.BatteryPercent;

    /// <summary>Whether <paramref name="snapshot"/> is a CareLink status without <paramref name="level"/>, which an earlier one then stands for.</summary>
    public static bool LeavesOut(PumpSnapshot snapshot, PumpLevel level) =>
        IsFromCareLink(snapshot) && !Has(snapshot, level);

    /// <summary>
    /// Whether <paramref name="earlier"/> holds the <paramref name="level"/> that <paramref name="snapshot"/>
    /// <see cref="LeavesOut"/>: of the same pump, or a reservoir a person typed in.
    /// </summary>
    public static bool MayStandFor(PumpSnapshot earlier, PumpSnapshot snapshot, PumpLevel level) =>
        earlier.Timestamp <= snapshot.Timestamp
        && earlier.Timestamp >= snapshot.Timestamp - LastLevelReach
        && Has(earlier, level)
        && ((earlier.Device == snapshot.Device && earlier.DeviceId == snapshot.DeviceId)
            || (level == PumpLevel.Reservoir && earlier.DataSource == DataSources.ManualEntry));

    private static bool Has(PumpSnapshot snapshot, PumpLevel level) =>
        level == PumpLevel.Reservoir ? ReservoirOf(snapshot) is not null : BatteryOf(snapshot) is not null;

    private static bool IsFromCareLink(PumpSnapshot snapshot) =>
        snapshot.DataSource != DataSources.ManualEntry && IsFrom(snapshot.Device);
}
