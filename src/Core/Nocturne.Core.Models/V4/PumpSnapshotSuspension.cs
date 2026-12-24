namespace Nocturne.Core.Models.V4;

/// <summary>
/// Whether a pump snapshot says that the pump is suspended: its <see cref="PumpSnapshot.Suspended"/>, else what the
/// running mode in its status text says, since AAPS sends no flag.
/// </summary>
/// <remarks>
/// Read where it is needed, never stored in <see cref="PumpSnapshot.Suspended"/>: v1 and v3 serve that as sent, and a
/// text added to the list is then read in stored snapshots too.
/// </remarks>
public static class PumpSnapshotSuspension
{
    /// <summary>The status texts that say the pump is suspended, for a query.</summary>
    public static readonly string[] SuspendedTexts = [.. TextsOf(mode => mode == AapsRunningMode.PumpSuspended)];

    /// <summary>The status texts that say it is not, for a query.</summary>
    public static readonly string[] DeliveringTexts = [.. TextsOf(mode => mode != AapsRunningMode.PumpSuspended)];

    /// <summary>Null when <paramref name="snapshot"/> does not say.</summary>
    public static bool? SaysSuspended(this PumpSnapshot snapshot) =>
        SaysSuspended(snapshot.Suspended, snapshot.PumpStatus);

    /// <inheritdoc cref="SaysSuspended(PumpSnapshot)"/>
    public static bool? SaysSuspended(bool? suspended, string? pumpStatus) =>
        suspended ?? (OrefClosedLoop.AapsModeOf(pumpStatus) is { } mode ? mode == AapsRunningMode.PumpSuspended : null);

    private static IEnumerable<string> TextsOf(Func<AapsRunningMode, bool> says) =>
        OrefClosedLoop.AapsRunningModes.Where(entry => says(entry.Value)).Select(entry => entry.Key);
}
