using Nocturne.Core.Constants;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Which record of one physical device change counts when several describe it: a person's entry,
/// then an event an uploader or a vendor recorded, then one Nocturne or a connector inferred
/// (<see cref="DeviceEvent.IsInferred"/>). The survivor of a duplicate group, and so the record
/// trackers and device ages follow, is the one with the lowest <see cref="Rank"/>.
/// </summary>
public static class DeviceEventPrecedence
{
    /// <summary>A person's entry.</summary>
    public const int PersonsEntry = 0;

    /// <summary>An event an uploader or a vendor recorded.</summary>
    public const int Recorded = 1;

    /// <summary>An event inferred from readings.</summary>
    public const int Inferred = 2;

    /// <summary>
    /// The rank of a device event; the lowest wins. Every event of a kind the precedence does not
    /// cover (<see cref="Covers"/>) ranks alike, so the earliest record of it survives.
    /// </summary>
    /// <param name="eventType">The event's type.</param>
    /// <param name="dataSource">The event's data source, or the sentinel deduplication stores for none.</param>
    /// <param name="isInferred">The event's <see cref="DeviceEvent.IsInferred"/>.</param>
    public static int Rank(DeviceEventType eventType, string? dataSource, bool isInferred) =>
        !Covers(eventType) ? PersonsEntry
        : isInferred ? Inferred
        : IsPersonsEntry(dataSource) ? PersonsEntry
        : Recorded;

    /// <summary>
    /// Whether a stored device event is inferred: its stored flag, or the sensor-session inference as its
    /// source, since the starts that inference wrote before the flag was stored carry none.
    /// </summary>
    public static bool IsInferred(bool storedFlag, string? dataSource) =>
        storedFlag || string.Equals(dataSource, DataSources.SensorSessionInference, StringComparison.Ordinal);

    /// <summary>
    /// The change kinds a record can be inferred for: a reservoir refill, which an insulin change
    /// also records, a pump battery change, and a sensor start. A site change is not one of them.
    /// </summary>
    public static bool Covers(DeviceEventType eventType) => eventType is
        DeviceEventType.ReservoirChange
        or DeviceEventType.InsulinChange
        or DeviceEventType.PumpBatteryChange
        or DeviceEventType.SensorStart;

    /// <summary>
    /// Whether a record with this data source is a person's entry. Nothing stores who entered a
    /// record, so this goes by what names no uploader: the sources Nocturne gives what a person enters
    /// (a fill report, a tracker started by hand, the careportal), and none at all, which the web
    /// app's entry form and Nightscout careportal uploads send.
    /// </summary>
    /// <remarks>
    /// AAPS and Loop upload with no source and name themselves only in the device, so the reservoir,
    /// battery and sensor changes they upload count as a person's entry and outrank a connector's
    /// record of the same change. A person records those changes in the app, so that is what they are.
    /// </remarks>
    private static bool IsPersonsEntry(string? dataSource) =>
        string.IsNullOrEmpty(dataSource) || PersonsSources.Contains(dataSource);

    private static readonly HashSet<string> PersonsSources = new(StringComparer.OrdinalIgnoreCase)
    {
        DeduplicationInput.UnknownDataSource,
        DataSources.ManualEntry,
        DataSources.Careportal,
        DataSources.Tracker,
    };
}
