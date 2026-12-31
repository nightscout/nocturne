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
    [property: JsonPropertyName("pump")] string? PumpSerial)
{
    /// <summary>The last level above zero, on a remembered reading of zero that followed one.</summary>
    [JsonPropertyName("levelBeforeZero")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LevelBeforeZero { get; init; }

    /// <summary>The level a rise is measured from, or null when no level above zero is known.</summary>
    [JsonIgnore]
    public double? LastLevelAboveZero => Level > 0 ? Level : LevelBeforeZero;
}

/// <summary>
/// Reads a consumable change off two levels of one pump. The periodic payload carries no rewind,
/// fill or battery event, only the levels, and a replaced consumable shows as a rise in its level.
/// </summary>
/// <remarks>
/// A rise is measured from the last level above zero. CareLink also sends 0 while the pump's uplink
/// has a gap, with a fresh upload time, so a 0 is no proof that the consumable ran out.
/// <para/>
/// A real change happened somewhere between the two readings and is dated at the first: that time
/// does not move when the same change is offered again, and it can only make the new consumable
/// read older than it is. A rise seen across a longer gap (<see cref="MaxGap"/>) records nothing,
/// and the tracker then runs over and asks for the change to be entered. How large a rise must be
/// to rule out one that is not a change is each spec's own assumption.
/// </remarks>
public sealed class CareLinkLevelRise
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<CareLinkConnectorConfiguration>();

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
    /// battery was replaced reading 50% and then 100% at the next upload, a few minutes apart.
    /// </summary>
    /// <remarks>
    /// The battery level is not monotonic: an alkaline cell can recover a step at rest or when
    /// warmed. This rise and <see cref="MinimumPercentAfterRise"/> are set so that such a recovery
    /// does not read as a swap, at the cost of missing a swap from a cell that still read 75%. A
    /// recovery larger than both would record a swap that did not happen, and the tracker would
    /// then read the old cell as new.
    /// </remarks>
    public const double MinimumRisePercent = 40;

    /// <summary>
    /// The lowest battery level after a rise read as a swap. Set with
    /// <see cref="MinimumRisePercent"/>; the fresh battery there read 100%.
    /// </summary>
    public const double MinimumPercentAfterRise = 90;

    /// <summary>The largest battery level read as a level.</summary>
    public const double MaximumPercent = 100;

    /// <inheritdoc cref="InferredDeviceChanges.LevelRiseMaxGap"/>
    public static TimeSpan MaxGap => InferredDeviceChanges.LevelRiseMaxGap;

    /// <summary>
    /// How old the remembered reading may grow while the level holds, which bounds how far a
    /// remembered reading falls behind the last one seen.
    /// </summary>
    public static readonly TimeSpan RememberEvery = TimeSpan.FromMinutes(30);

    /// <summary>A reservoir fitted or refilled.</summary>
    /// <remarks>
    /// Zero is no reading, also because a pump reports it while it rewinds in the middle of a change.
    /// The level before the reservoir ran out stays remembered, so its refill is still a rise.
    /// </remarks>
    public static readonly CareLinkLevelRise Reservoir = new(
        consumable: "reservoir",
        unit: "U",
        stateKey: "reservoir:level",
        legacyIdKind: "reservoir",
        eventType: DeviceEventType.ReservoirChange,
        minimumRise: MinimumRiseUnits,
        minimumLevelAfterRise: null,
        zeroIsAReading: false,
        maximumLevel: MaximumUnits,
        readLevel: data => data.ReservoirRemainingUnits);

    /// <summary>A pump battery replaced.</summary>
    /// <remarks>
    /// Zero is a reading, but only of the time: a cell can sit at 0% for longer than
    /// <see cref="MaxGap"/> before it is replaced, and the last zero then dates the swap.
    /// </remarks>
    public static readonly CareLinkLevelRise PumpBattery = new(
        consumable: "pump battery",
        unit: "%",
        stateKey: "pump-battery:level",
        legacyIdKind: "pumpbattery",
        eventType: DeviceEventType.PumpBatteryChange,
        minimumRise: MinimumRisePercent,
        minimumLevelAfterRise: MinimumPercentAfterRise,
        zeroIsAReading: true,
        maximumLevel: MaximumPercent,
        readLevel: data => data.MedicalDeviceBatteryLevelPercent);

    private readonly string _legacyIdKind;
    private readonly DeviceEventType _eventType;
    private readonly double _minimumRise;
    private readonly double? _minimumLevelAfterRise;
    private readonly bool _zeroIsAReading;
    private readonly double _maximumLevel;
    private readonly Func<CareLinkData, double?> _readLevel;

    private CareLinkLevelRise(
        string consumable,
        string unit,
        string stateKey,
        string legacyIdKind,
        DeviceEventType eventType,
        double minimumRise,
        double? minimumLevelAfterRise,
        bool zeroIsAReading,
        double maximumLevel,
        Func<CareLinkData, double?> readLevel)
    {
        Consumable = consumable;
        Unit = unit;
        StateKey = stateKey;
        _legacyIdKind = legacyIdKind;
        _eventType = eventType;
        _minimumRise = minimumRise;
        _minimumLevelAfterRise = minimumLevelAfterRise;
        _zeroIsAReading = zeroIsAReading;
        _maximumLevel = maximumLevel;
        _readLevel = readLevel;
    }

    /// <summary>What the level is of, as a log line names it.</summary>
    public string Consumable { get; }

    /// <summary>The unit of the level, as a log line names it.</summary>
    public string Unit { get; }

    /// <summary>The vendor state key holding the last <see cref="CareLinkLevelReading"/>.</summary>
    public string StateKey { get; }

    /// <summary>
    /// The payload's reading, or null when it does not hold one: no pump serial to tell one pump's
    /// level from another's, no upload time, or a level below zero or above the spec's maximum.
    /// Whether zero is a reading is the spec's (<see cref="Reservoir"/>, <see cref="PumpBattery"/>).
    /// </summary>
    public CareLinkLevelReading? Read(CareLinkData data)
    {
        if (data.IsGuardian)
            return null;

        if (_readLevel(data) is not { } level
            || !(level >= 0 && level <= _maximumLevel)
            || (level == 0 && !_zeroIsAReading))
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

    /// <summary>
    /// The reading to remember in place of <paramref name="previous"/>, or null to keep that one. A zero is
    /// kept only with the level it fell from: after a gap longer than <see cref="MaxGap"/> it cannot say
    /// when a change happened.
    /// </summary>
    public CareLinkLevelReading? Next(CareLinkLevelReading? previous, CareLinkLevelReading current)
    {
        var samePump = previous is not null && SamePump(previous, current);
        if (current.Level == 0)
        {
            if (!samePump || previous!.LastLevelAboveZero is not { } before || !IsCloseEnough(previous, current))
                return null;

            current = current with { LevelBeforeZero = before };
        }

        return !samePump
            || current.Level != previous!.Level
            || current.ObservedAtMills - previous.ObservedAtMills >= RememberEvery.TotalMilliseconds
                ? current
                : null;
    }

    /// <summary>
    /// The change between two readings, or null when they are of different pumps, the level did not
    /// rise by the spec's minimum to at least its minimum level after a rise, or the readings are
    /// further apart than <see cref="MaxGap"/>.
    /// </summary>
    public DeviceEvent? Map(
        CareLinkLevelReading? previous, CareLinkLevelReading current, string? medicalDeviceFamily)
    {
        if (previous is null
            || !SamePump(previous, current)
            || previous.LastLevelAboveZero is not { } before
            || current.Level - before < _minimumRise
            || current.Level < _minimumLevelAfterRise
            || !IsCloseEnough(previous, current))
            return null;

        var key = LegacyIds.Of(_legacyIdKind, previous.ObservedAtMills);
        return new DeviceEvent
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(previous.ObservedAtMills).UtcDateTime,
            Device = $"CareLink {medicalDeviceFamily ?? "Unknown"}",
            SyncIdentifier = key,
            LegacyId = key,
            EventType = _eventType,
            IsInferred = true,
            LatestPossibleMills = current.ObservedAtMills,
        };
    }

    private static bool IsCloseEnough(CareLinkLevelReading previous, CareLinkLevelReading current)
    {
        var gapMs = current.ObservedAtMills - previous.ObservedAtMills;
        return gapMs > 0 && gapMs <= MaxGap.TotalMilliseconds;
    }

    private static bool SamePump(CareLinkLevelReading a, CareLinkLevelReading b) =>
        string.Equals(a.PumpSerial, b.PumpSerial, StringComparison.OrdinalIgnoreCase);
}
