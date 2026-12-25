namespace Nocturne.Core.Contracts.V4;

/// <summary>
/// Deletes the second copy of each meal that a writer limited to the last 24 hours stored twice by sending it again
/// when it could no longer see the first.
/// </summary>
public interface IDoubledMealRepair
{
    /// <summary>The times at which the caller's tenant holds the same carbs from two uploads, the second a late one.</summary>
    Task<IReadOnlyList<DateTime>> FindMomentsAsync(CancellationToken ct = default);

    /// <summary>
    /// Deletes the proven copies at <paramref name="moment"/>, all in one transaction: the carbs of each, with the bolus
    /// it brought. The first row of the meal stays.
    /// </summary>
    Task<DoubledMealRepairResult> RepairAsync(DateTime moment, CancellationToken ct = default);
}

/// <param name="CarbIntakes">The copies' carbs deleted.</param>
/// <param name="Boluses">The copies' boluses deleted with them.</param>
public sealed record DoubledMealRepairResult(int CarbIntakes, int Boluses);
