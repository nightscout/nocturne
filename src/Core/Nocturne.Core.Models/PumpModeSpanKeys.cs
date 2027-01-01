namespace Nocturne.Core.Models;

/// <summary>
/// The key the loop-mode fold gives each <see cref="StateSpanCategory.PumpMode"/> span it opens for a
/// change of the mode a snapshot reports (<see cref="V4.PumpModeReport"/>), one per pump
/// snapshot that opens one.
/// </summary>
public static class PumpModeSpanKeys
{
    /// <summary>The prefix of a span a pump snapshot opened, followed by the snapshot's id.</summary>
    public const string Prefix = "pump-mode:";

    /// <summary>The prefix of a loop suspension that a run of AAPS snapshots opened, followed by the first one's id.</summary>
    public const string LoopStoppedPrefix = "aaps-loop-stopped:";

    /// <summary>
    /// Whether <paramref name="key"/> is one that a fold makes of a pump record, which no uploaded id is. So whoever
    /// holds the span under it, the fold did not name it for an app.
    /// </summary>
    public static bool IsOfAFold(string? key) =>
        key is not null && FoldPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal));

    private static readonly string[] FoldPrefixes =
        [Prefix, LoopStoppedPrefix, PumpSuspensionSpanKeys.StatusPrefix, PumpSuspensionSpanKeys.DeviceEventPrefix];

    /// <summary>The key of the span the pump snapshot <paramref name="snapshotId"/> opens.</summary>
    public static string Of(Guid snapshotId) => Prefix + snapshotId;
}
