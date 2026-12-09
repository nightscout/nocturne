namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// A live <see cref="Nocturne.Core.Models.StateSpanCategory.PumpMode"/> /
/// <see cref="Nocturne.Core.Models.PumpModeState.Suspended"/> span a suspension fold opened
/// (<see cref="Nocturne.Core.Models.PumpSuspensionSpanKeys"/>) that overlaps another live suspension, of any writer.
/// </summary>
/// <param name="Id">The span's row id.</param>
/// <param name="Start">The span's start.</param>
public sealed record OverlappingPumpSuspension(Guid Id, DateTime Start);
