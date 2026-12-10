namespace Nocturne.Core.Models;

/// <summary>
/// The keys the two suspension folds give the <see cref="StateSpanCategory.PumpMode"/> /
/// <see cref="PumpModeState.Suspended"/> spans they open, one per record that opens one, so a span either
/// fold owns is told by its key.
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
    public static string OfTreatment(string treatmentId) => TreatmentPrefix + treatmentId;
}
