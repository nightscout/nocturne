namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// A silence the engine found on an open excursion (docs/alerts/engine-semantics.md §6.5.6): since when,
/// and the open rule it named as the one that silences it.
/// </summary>
public sealed record ExcursionSilence(DateTime At, Guid? SupersededBy);
