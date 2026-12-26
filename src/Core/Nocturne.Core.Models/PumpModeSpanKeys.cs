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

    /// <summary>The key of the span the pump snapshot <paramref name="snapshotId"/> opens.</summary>
    public static string Of(Guid snapshotId) => Prefix + snapshotId;
}
