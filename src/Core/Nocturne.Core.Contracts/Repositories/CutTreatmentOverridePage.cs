namespace Nocturne.Core.Contracts.Repositories;

/// <summary>What one page of <see cref="IStateSpanRepository.RestoreCutTreatmentOverridesAsync"/> did.</summary>
/// <param name="Last">The row id of the page's last span, or null when no span follows the one it started after.</param>
/// <param name="Restored">The spans given back their end.</param>
/// <param name="Unproven">
/// The spans that end before their declared end with no superseder, but not on a stored device status, so were left.
/// </param>
public sealed record CutTreatmentOverridePage(Guid? Last, int Restored, int Unproven);
