namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// Which spans of the pump snapshot folds a rebuild of <see cref="IStateSpanRepository"/> resets, carries
/// and keeps the ends of.
/// </summary>
public enum PumpFoldSpans
{
    /// <summary>The suspensions the two suspension folds opened (<see cref="Nocturne.Core.Models.PumpSuspensionSpanKeys"/>).</summary>
    Suspensions,

    /// <summary>
    /// The suspensions, and the loop-mode spans the loop-mode fold opened (<see cref="Nocturne.Core.Models.PumpModeSpanKeys"/>).
    /// A loop-mode span reaches into a window only past its start: the spans of the loop line follow each
    /// other, so one ending at the start would draw the window back through the whole line.
    /// </summary>
    SuspensionsAndLoopModes,
}
