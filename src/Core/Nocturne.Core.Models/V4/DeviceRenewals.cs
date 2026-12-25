using System.Collections.Frozen;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// The device event kinds that start a new sensor, site, reservoir or pump battery. A kind renews at
/// most one <see cref="LegacyConsumableKind"/>, and <see cref="DeviceEventType.Unknown"/> renews nothing.
/// </summary>
/// <remarks>
/// The sensor set follows cgm-remote-monitor 15.0.9's sensor age plugin, which keeps only
/// <c>['Sensor Start', 'Sensor Change']</c> (<c>treatment.eventType === event</c>), so a transmitter
/// and sensor insert is not a sensor renewal. A pod change or activation renews the site.
/// </remarks>
public static class DeviceRenewals
{
    /// <summary>The kinds that start a new CGM sensor.</summary>
    public static FrozenSet<DeviceEventType> Sensor { get; } =
        FrozenSet.Create(DeviceEventType.SensorStart, DeviceEventType.SensorChange);

    /// <summary>The kinds that start a new infusion site, cannula or pod.</summary>
    public static FrozenSet<DeviceEventType> Site { get; } =
        FrozenSet.Create(
            DeviceEventType.SiteChange,
            DeviceEventType.CannulaChange,
            DeviceEventType.PodChange,
            DeviceEventType.PodActivated);

    /// <summary>The kinds that start a new insulin reservoir.</summary>
    public static FrozenSet<DeviceEventType> Reservoir { get; } =
        FrozenSet.Create(DeviceEventType.InsulinChange, DeviceEventType.ReservoirChange);

    /// <summary>The kinds that start a new pump battery.</summary>
    public static FrozenSet<DeviceEventType> PumpBattery { get; } =
        FrozenSet.Create(DeviceEventType.PumpBatteryChange);

    /// <summary>Every kind that renews anything.</summary>
    public static FrozenSet<DeviceEventType> All { get; } =
        Sensor.Concat(Site).Concat(Reservoir).Concat(PumpBattery).ToFrozenSet();

    /// <summary>The kinds that renew <paramref name="kind"/>.</summary>
    public static FrozenSet<DeviceEventType> Of(LegacyConsumableKind kind) => kind switch
    {
        LegacyConsumableKind.Sensor => Sensor,
        LegacyConsumableKind.Site => Site,
        LegacyConsumableKind.Reservoir => Reservoir,
        LegacyConsumableKind.PumpBattery => PumpBattery,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>What an event of <paramref name="type"/> renews, or null when it renews nothing.</summary>
    public static LegacyConsumableKind? KindOf(DeviceEventType type) =>
        Sensor.Contains(type) ? LegacyConsumableKind.Sensor
        : Site.Contains(type) ? LegacyConsumableKind.Site
        : Reservoir.Contains(type) ? LegacyConsumableKind.Reservoir
        : PumpBattery.Contains(type) ? LegacyConsumableKind.PumpBattery
        : null;
}
