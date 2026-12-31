namespace Nocturne.Core.Models;

/// <summary>
/// The keys the pump-suspension fold gives the <see cref="StateSpanCategory.PumpMode"/> /
/// <see cref="PumpModeState.Suspended"/> spans it opens, one per record that opens one, so a span the
/// fold owns, and the kind of record behind it, are told by its key.
/// </summary>
public static class PumpSuspensionSpanKeys
{
    /// <summary>The prefix of a span a pump snapshot opened, followed by the snapshot's id.</summary>
    public const string StatusPrefix = "pump-suspended:";

    /// <summary>
    /// The prefix of a span a Pump Suspend device event opened, followed by the event's legacy id: the id of the
    /// treatment it was decomposed from, or the one a connector gave it.
    /// </summary>
    public const string DeviceEventPrefix = "pump-suspended-tx:";

    /// <summary>The key of the span the pump snapshot <paramref name="snapshotId"/> opens.</summary>
    public static string OfStatus(Guid snapshotId) => StatusPrefix + snapshotId;

    /// <summary>Whether a pump snapshot opened <paramref name="span"/>.</summary>
    public static bool IsOfStatus(StateSpan span) =>
        span.OriginalId?.StartsWith(StatusPrefix, StringComparison.Ordinal) == true;

    /// <summary>Whether a fold opened <paramref name="span"/>, not another source, whose span only it ends.</summary>
    public static bool IsOfAFold(StateSpan span) =>
        IsOfStatus(span) || span.OriginalId?.StartsWith(DeviceEventPrefix, StringComparison.Ordinal) == true;

    /// <summary>The key of the span the Pump Suspend device event stored under <paramref name="legacyId"/> opens.</summary>
    public static string OfDeviceEvent(string legacyId) => DeviceEventPrefix + LegacyIdCase.Stored(legacyId);

    /// <summary>
    /// The keys a span stored under <paramref name="key"/> may be held under: for a device event's span,
    /// <see cref="LegacyIdCase.DerivedLookupForms"/> of its event's legacy id; any other key as it is.
    /// </summary>
    public static IReadOnlyList<string> LookupForms(string key) =>
        key.StartsWith(DeviceEventPrefix, StringComparison.Ordinal)
            ? LegacyIdCase.DerivedLookupForms(key[DeviceEventPrefix.Length..], id => DeviceEventPrefix + id)
            : [key];
}
