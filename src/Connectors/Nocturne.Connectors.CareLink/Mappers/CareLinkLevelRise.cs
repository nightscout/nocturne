using System.Text.Json.Serialization;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.CareLink.Mappers;

/// <summary>
/// A level a pump upload reported, the pump that reported it, and when CareLink received that
/// upload.
/// </summary>
public sealed record CareLinkLevelReading(
    [property: JsonPropertyName("level")] double Level,
    [property: JsonPropertyName("observedAt")] long ObservedAtMills,
    [property: JsonPropertyName("pump")] string? PumpSerial);

/// <summary>
/// Reads a consumable change off two levels of one pump. The periodic payload carries no rewind,
/// fill or battery event, only the levels, and a level only rises when its consumable is replaced.
/// </summary>
/// <remarks>
/// The change happened somewhere between the two readings and is dated at the first: that time
/// does not move when the same change is offered again, and it can only make the consumable read
/// older than it is, so a reminder comes early and never late. A rise seen across a longer gap
/// (<see cref="MaxGap"/>) records nothing, and the tracker then runs over and asks for the change
/// to be entered.
/// </remarks>
public sealed class CareLinkLevelRise
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<CareLinkConnectorConfiguration>();

    private const string GuardianFamily = "Guardian";

    /// <summary>
    /// The smallest reservoir rise read as a change. An assumption, not a measurement: no captured
    /// payload shows how far the level of one reservoir can drift upward between uploads.
    /// </summary>
    public const double MinimumRiseUnits = 10;

    /// <summary>
    /// The largest reservoir level read as a level. MiniMed reservoirs hold 300 U at most, and
    /// CareLink fills a number it does not know with the largest value of its field.
    /// </summary>
    public const double MaximumUnits = 400;

    /// <summary>
    /// The smallest battery rise read as a swap. An assumption from one capture, a 780G whose AA
    /// battery was replaced reading 50% and then 100%. Alkaline cells can recover a step at rest, so
    /// a smaller jump (75% to 100%) is missed on purpose.
    /// </summary>
    public const double MinimumRisePercent = 40;

    /// <summary>
    /// The lowest battery level after a rise read as a swap. An assumption from the same capture as
    /// <see cref="MinimumRisePercent"/>, where the fresh battery read 100%.
    /// </summary>
    public const double MinimumPercentAfterRise = 90;

    /// <summary>The largest battery level read as a level.</summary>
    public const double MaximumPercent = 100;

    /// <summary>The longest time between two readings across which a rise is dated.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromHours(1);

    /// <summary>
    /// How old the remembered reading may grow while the level holds, which bounds how far a
    /// remembered reading falls behind the last one seen.
    /// </summary>
    public static readonly TimeSpan RememberEvery = TimeSpan.FromMinutes(30);

    /// <summary>A reservoir fitted or refilled.</summary>
    public static readonly CareLinkLevelRise Reservoir = new(
        consumable: "reservoir",
        unit: "U",
        stateKey: "reservoir:level",
        legacyIdKind: "reservoir",
        eventType: DeviceEventType.ReservoirChange,
        minimumRise: MinimumRiseUnits,
        minimumLevelAfterRise: null,
        maximumLevel: MaximumUnits,
        readLevel: data => data.ReservoirRemainingUnits);

    /// <summary>A pump battery replaced.</summary>
    public static readonly CareLinkLevelRise PumpBattery = new(
        consumable: "pump battery",
        unit: "%",
        stateKey: "pump-battery:level",
        legacyIdKind: "battery",
        eventType: DeviceEventType.PumpBatteryChange,
        minimumRise: MinimumRisePercent,
        minimumLevelAfterRise: MinimumPercentAfterRise,
        maximumLevel: MaximumPercent,
        readLevel: data => data.MedicalDeviceBatteryLevelPercent);

    private readonly string _legacyIdKind;
    private readonly Func<CareLinkData, double?> _readLevel;

    private CareLinkLevelRise(
        string consumable,
        string unit,
        string stateKey,
        string legacyIdKind,
        DeviceEventType eventType,
        double minimumRise,
        double? minimumLevelAfterRise,
        double maximumLevel,
        Func<CareLinkData, double?> readLevel)
    {
        Consumable = consumable;
        Unit = unit;
        StateKey = stateKey;
        _legacyIdKind = legacyIdKind;
        EventType = eventType;
        MinimumRise = minimumRise;
        MinimumLevelAfterRise = minimumLevelAfterRise;
        MaximumLevel = maximumLevel;
        _readLevel = readLevel;
    }

    /// <summary>What the level is of, as a log line names it.</summary>
    public string Consumable { get; }

    /// <summary>The unit of the level, as a log line names it.</summary>
    public string Unit { get; }

    /// <summary>The vendor state key holding the last <see cref="CareLinkLevelReading"/>.</summary>
    public string StateKey { get; }

    public DeviceEventType EventType { get; }

    public double MinimumRise { get; }

    /// <summary>The lowest level a rise must reach to read as a change, or null for any level.</summary>
    public double? MinimumLevelAfterRise { get; }

    public double MaximumLevel { get; }

    /// <summary>
    /// The payload's reading, or null when it does not hold one: no pump serial to tell one pump's
    /// level from another's, no upload time, or a level outside (0, <see cref="MaximumLevel"/>].
    /// </summary>
    /// <remarks>
    /// Zero reads as no reading: a pump that is out of reach may report an empty reservoir, and a
    /// pump with no battery is off. The level before stays remembered, so the replacement is still
    /// a rise.
    /// </remarks>
    public CareLinkLevelReading? Read(CareLinkData data)
    {
        if (data.MedicalDeviceFamily?.Contains(GuardianFamily, StringComparison.OrdinalIgnoreCase) == true)
            return null;

        if (_readLevel(data) is not { } level || !(level > 0 && level <= MaximumLevel))
            return null;

        if (string.IsNullOrWhiteSpace(data.MedicalDeviceSerialNumber)
            || data.LastMedicalDeviceDataUpdateServerTime <= 0)
            return null;

        return new CareLinkLevelReading(
            level, data.LastMedicalDeviceDataUpdateServerTime, data.MedicalDeviceSerialNumber.Trim());
    }

    /// <summary>
    /// Whether <paramref name="current"/> says something <paramref name="previous"/> did not: a
    /// later upload of the same pump, or any upload of another.
    /// </summary>
    public bool IsNewer(CareLinkLevelReading? previous, CareLinkLevelReading current) =>
        previous is null
        || !SamePump(previous, current)
        || current.ObservedAtMills > previous.ObservedAtMills;

    /// <summary>Whether <paramref name="current"/> replaces the remembered reading.</summary>
    public bool ShouldRemember(CareLinkLevelReading? previous, CareLinkLevelReading current) =>
        previous is null
        || !SamePump(previous, current)
        || current.Level != previous.Level
        || current.ObservedAtMills - previous.ObservedAtMills >= RememberEvery.TotalMilliseconds;

    /// <summary>
    /// The change between two readings, or null when they are of different pumps, the level did not
    /// rise by <see cref="MinimumRise"/> to at least <see cref="MinimumLevelAfterRise"/>, or the
    /// readings are further apart than <see cref="MaxGap"/>.
    /// </summary>
    public DeviceEvent? Map(
        CareLinkLevelReading? previous, CareLinkLevelReading current, string? medicalDeviceFamily)
    {
        if (previous is null
            || !SamePump(previous, current)
            || current.Level - previous.Level < MinimumRise
            || current.Level < MinimumLevelAfterRise)
            return null;

        var gapMs = current.ObservedAtMills - previous.ObservedAtMills;
        if (gapMs <= 0 || gapMs > MaxGap.TotalMilliseconds)
            return null;

        var key = LegacyIds.Of(_legacyIdKind, previous.ObservedAtMills);
        return new DeviceEvent
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(previous.ObservedAtMills).UtcDateTime,
            Device = $"CareLink {medicalDeviceFamily ?? "Unknown"}",
            SyncIdentifier = key,
            LegacyId = key,
            EventType = EventType,
        };
    }

    private static bool SamePump(CareLinkLevelReading a, CareLinkLevelReading b) =>
        string.Equals(a.PumpSerial, b.PumpSerial, StringComparison.OrdinalIgnoreCase);
}
