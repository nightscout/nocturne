namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// A live <see cref="Nocturne.Core.Models.StateSpanCategory.PumpMode"/> /
/// <see cref="Nocturne.Core.Models.PumpModeState.Suspended"/> span a suspension fold opened
/// (<see cref="Nocturne.Core.Models.PumpSuspensionSpanKeys"/>) that overlaps another live suspension, of any writer.
/// </summary>
public sealed record OverlappingPumpSuspension(Guid Id, DateTime Start);
