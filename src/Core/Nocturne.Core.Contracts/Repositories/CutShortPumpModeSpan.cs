namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// A live <see cref="Nocturne.Core.Models.StateSpanCategory.PumpMode"/> /
/// <see cref="Nocturne.Core.Models.PumpModeState.Suspended"/> span a suspension fold opened
/// (<see cref="Nocturne.Core.Models.PumpSuspensionSpanKeys"/>) that the store ended at the start of a
/// suspension that ends at its own start, or that was dated ahead of the clock when it arrived.
/// </summary>
/// <param name="Id">The span's row id.</param>
/// <param name="Start">The span's start.</param>
/// <param name="SupersederId">The row id of the span that ended it.</param>
public sealed record CutShortPumpModeSpan(Guid Id, DateTime Start, Guid SupersederId);
