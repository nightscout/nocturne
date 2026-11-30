using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.CareLink.Mappers;

/// <summary>The reservoir level a pump upload reported, and when CareLink received that upload.</summary>
public sealed record CareLinkReservoirReading(
    [property: JsonPropertyName("units")] double Units,
    [property: JsonPropertyName("observedAt")] long ObservedAtMills);

/// <summary>
/// Reads a reservoir change off two reservoir levels. The periodic payload carries no rewind or
/// fill event, only the level, and a level only rises when a reservoir is fitted or refilled.
/// </summary>
/// <remarks>
/// The change happened somewhere between the two readings and is dated at the second, so the
/// readings must be close: a tracker started late shows a reservoir younger than it is and reminds
/// late. A rise seen across a longer gap (<see cref="MaxGap"/>) records nothing, and the tracker
/// then runs over and asks for the change to be entered.
/// </remarks>
public static class CareLinkReservoirChangeMapper
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<CareLinkConnectorConfiguration>();

    /// <summary>The vendor state key holding the last <see cref="CareLinkReservoirReading"/>.</summary>
    public const string StateKey = "reservoir:last";

    /// <summary>
    /// The smallest rise read as a change. An assumption, not a measurement: no captured payload
    /// shows how far the level of one reservoir can drift upward between uploads.
    /// </summary>
    public const double MinimumRiseUnits = 10;

    /// <summary>The longest time between two readings across which a rise is dated.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromHours(3);

    /// <summary>
    /// How old the remembered reading may grow while the level holds, which bounds how far a
    /// remembered reading falls behind the last one seen.
    /// </summary>
    public static readonly TimeSpan RememberEvery = TimeSpan.FromMinutes(30);

    /// <summary>The payload's reservoir reading, or null when it has no level or no upload time.</summary>
    public static CareLinkReservoirReading? Read(CareLinkData data)
    {
        if (data.ReservoirRemainingUnits is not (>= 0 and var units) || !double.IsFinite(units))
            return null;

        return data.LastMedicalDeviceDataUpdateServerTime > 0
            ? new CareLinkReservoirReading(units, data.LastMedicalDeviceDataUpdateServerTime)
            : null;
    }

    /// <summary>Whether <paramref name="current"/> comes from a later pump upload than <paramref name="previous"/>.</summary>
    public static bool IsNewer(CareLinkReservoirReading? previous, CareLinkReservoirReading current) =>
        previous is null || current.ObservedAtMills > previous.ObservedAtMills;

    /// <summary>Whether <paramref name="current"/> replaces the remembered reading.</summary>
    public static bool ShouldRemember(CareLinkReservoirReading? previous, CareLinkReservoirReading current) =>
        previous is null
        || current.Units != previous.Units
        || current.ObservedAtMills - previous.ObservedAtMills >= RememberEvery.TotalMilliseconds;

    /// <summary>
    /// The reservoir change between two readings, or null when the level did not rise by
    /// <see cref="MinimumRiseUnits"/> or the readings are further apart than <see cref="MaxGap"/>.
    /// </summary>
    /// <remarks>
    /// Keyed on the earlier reading, so a sync that published the change and could not store the
    /// later reading offers the same record again.
    /// </remarks>
    public static DeviceEvent? Map(
        CareLinkReservoirReading? previous, CareLinkReservoirReading current, string? medicalDeviceFamily)
    {
        if (previous is null || current.Units - previous.Units < MinimumRiseUnits)
            return null;

        var gapMs = current.ObservedAtMills - previous.ObservedAtMills;
        if (gapMs <= 0 || gapMs > MaxGap.TotalMilliseconds)
            return null;

        var key = LegacyIds.Of("reservoir", previous.ObservedAtMills);
        return new DeviceEvent
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(current.ObservedAtMills).UtcDateTime,
            Device = $"CareLink {medicalDeviceFamily ?? "Unknown"}",
            SyncIdentifier = key,
            LegacyId = key,
            EventType = DeviceEventType.ReservoirChange,
            Notes = string.Create(
                CultureInfo.InvariantCulture,
                $"Reservoir level rose from {previous.Units:0.#} U to {current.Units:0.#} U"),
        };
    }
}
