namespace Nocturne.Core.Contracts.V4;

/// <summary>
/// Deletes the second copy of each meal that a writer limited to the last 24 hours stored twice by sending it again
/// when it could no longer see the first.
/// </summary>
public interface IDoubledMealRepair
{
    /// <summary>
    /// Deletes the proven copies the caller's tenant holds, each in a transaction of its own: its carbs, with the bolus
    /// it brought. The first row of the meal stays. A second run finds nothing to delete.
    /// </summary>
    Task<DoubledMealRepairResult> RepairAsync(CancellationToken ct = default);
}

/// <param name="CarbIntakes">The copies' carbs deleted.</param>
/// <param name="Boluses">The copies' boluses deleted with them.</param>
public sealed record DoubledMealRepairResult(int CarbIntakes, int Boluses);
