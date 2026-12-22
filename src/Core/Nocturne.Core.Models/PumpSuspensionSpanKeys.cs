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

    /// <summary>The prefix of a span a Pump Suspend treatment opened, followed by the treatment's id.</summary>
    public const string TreatmentPrefix = "pump-suspended-tx:";

    /// <summary>The key of the span the pump snapshot <paramref name="snapshotId"/> opens.</summary>
    public static string OfStatus(Guid snapshotId) => StatusPrefix + snapshotId;

    /// <summary>The key of the span the Pump Suspend treatment <paramref name="treatmentId"/> opens.</summary>
    public static string OfTreatment(string treatmentId) => TreatmentPrefix + LegacyIdCase.Stored(treatmentId);

    /// <summary>
    /// The keys a span stored under <paramref name="key"/> may be held under: for a treatment's span,
    /// <see cref="LegacyIdCase.DerivedLookupForms"/> of its treatment's id; any other key as it is.
    /// </summary>
    public static IReadOnlyList<string> LookupForms(string key) =>
        key.StartsWith(TreatmentPrefix, StringComparison.Ordinal)
            ? LegacyIdCase.DerivedLookupForms(key[TreatmentPrefix.Length..], id => TreatmentPrefix + id)
            : [key];
}
