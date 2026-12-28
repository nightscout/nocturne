namespace Nocturne.Connectors.Core.Models;

/// <summary>Days of its range a run asked the source for and got no answer, so what the source holds of them is not known.</summary>
/// <param name="From">The first day, as the source counts days.</param>
/// <param name="Through">The last day.</param>
public sealed record UnansweredDays(DateOnly From, DateOnly Through);
