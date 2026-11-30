using System.Text.Json.Serialization;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.CareLink.Mappers;

/// <summary>
/// The reservoir level a pump upload reported, the pump that reported it, and when CareLink
/// received that upload.
/// </summary>
public sealed record CareLinkReservoirReading(
    [property: JsonPropertyName("units")] double Units,
    [property: JsonPropertyName("observedAt")] long ObservedAtMills,
    [property: JsonPropertyName("pump")] string? PumpSerial);

/// <summary>
/// Reads a reservoir change off two reservoir levels of one pump. The periodic payload carries no
/// rewind or fill event, only the level, and a level only rises when a reservoir is fitted or
/// refilled.
/// </summary>
/// <remarks>
/// The change happened somewhere between the two readings and is dated at the first: that time
/// does not move when the same change is offered again, and it can only make the reservoir read
/// older than it is, so a reminder comes early and never late. A rise seen across a longer gap
/// (<see cref="MaxGap"/>) records nothing, and the tracker then runs over and asks for the change
/// to be entered.
/// </remarks>
public static class CareLinkReservoirChangeMapper
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<CareLinkConnectorConfiguration>();

    private const string GuardianFamily = "Guardian";

    /// <summary>The vendor state key holding the last <see cref="CareLinkReservoirReading"/>.</summary>
    public const string StateKey = "reservoir:last";

    /// <summary>
    /// The smallest rise read as a change. An assumption, not a measurement: no captured payload
    /// shows how far the level of one reservoir can drift upward between uploads.
    /// </summary>
    public const double MinimumRiseUnits = 10;

    /// <summary>
    /// The largest level read as a level. MiniMed reservoirs hold 300 U at most, and CareLink fills
    /// a number it does not know with the largest value of its field.
    /// </summary>
    public const double MaximumUnits = 400;

    /// <summary>The longest time between two readings across which a rise is dated.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromHours(1);

    /// <summary>
    /// How old the remembered reading may grow while the level holds, which bounds how far a
    /// remembered reading falls behind the last one seen.
    /// </summary>
    public static readonly TimeSpan RememberEvery = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The payload's reservoir reading, or null when it does not hold one: no pump serial to tell
    /// one pump's level from another's, no upload time, or a level outside what a reservoir holds.
    /// </summary>
    /// <remarks>
    /// An empty reservoir reads as no reading, since a pump that is out of reach may report zero.
    /// The level before the reservoir ran out stays remembered, so its refill is still a rise.
    /// </remarks>
    public static CareLinkReservoirReading? Read(CareLinkData data)
    {
        if (data.MedicalDeviceFamily?.Contains(GuardianFamily, StringComparison.OrdinalIgnoreCase) == true)
            return null;

        if (data.ReservoirRemainingUnits is not (> 0 and <= MaximumUnits and var units))
            return null;

        if (string.IsNullOrWhiteSpace(data.MedicalDeviceSerialNumber)
            || data.LastMedicalDeviceDataUpdateServerTime <= 0)
            return null;

        return new CareLinkReservoirReading(
            units, data.LastMedicalDeviceDataUpdateServerTime, data.MedicalDeviceSerialNumber.Trim());
    }

    /// <summary>
    /// Whether <paramref name="current"/> says something <paramref name="previous"/> did not: a
    /// later upload of the same pump, or any upload of another.
    /// </summary>
    public static bool IsNewer(CareLinkReservoirReading? previous, CareLinkReservoirReading current) =>
        previous is null
        || !SamePump(previous, current)
        || current.ObservedAtMills > previous.ObservedAtMills;

    /// <summary>Whether <paramref name="current"/> replaces the remembered reading.</summary>
    public static bool ShouldRemember(CareLinkReservoirReading? previous, CareLinkReservoirReading current) =>
        previous is null
        || !SamePump(previous, current)
        || current.Units != previous.Units
        || current.ObservedAtMills - previous.ObservedAtMills >= RememberEvery.TotalMilliseconds;

    /// <summary>
    /// The reservoir change between two readings, or null when they are of different pumps, the
    /// level did not rise by <see cref="MinimumRiseUnits"/>, or the readings are further apart than
    /// <see cref="MaxGap"/>.
    /// </summary>
    public static DeviceEvent? Map(
        CareLinkReservoirReading? previous, CareLinkReservoirReading current, string? medicalDeviceFamily)
    {
        if (previous is null
            || !SamePump(previous, current)
            || current.Units - previous.Units < MinimumRiseUnits)
            return null;

        var gapMs = current.ObservedAtMills - previous.ObservedAtMills;
        if (gapMs <= 0 || gapMs > MaxGap.TotalMilliseconds)
            return null;

        var key = LegacyIds.Of("reservoir", previous.ObservedAtMills);
        return new DeviceEvent
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(previous.ObservedAtMills).UtcDateTime,
            Device = $"CareLink {medicalDeviceFamily ?? "Unknown"}",
            SyncIdentifier = key,
            LegacyId = key,
            EventType = DeviceEventType.ReservoirChange,
        };
    }

    private static bool SamePump(CareLinkReservoirReading a, CareLinkReservoirReading b) =>
        string.Equals(a.PumpSerial, b.PumpSerial, StringComparison.OrdinalIgnoreCase);
}
