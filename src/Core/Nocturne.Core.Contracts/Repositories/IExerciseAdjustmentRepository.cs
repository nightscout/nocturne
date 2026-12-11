using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>The temporary targets and overrides a tenant marked as exercise, and the overrides it opted out.</summary>
public interface IExerciseAdjustmentRepository
{
    /// <summary>The tenant's marks, or null when it has never saved a choice.</summary>
    Task<ExerciseMarks?> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Replaces both lists of the tenant's marks with <paramref name="marks"/>, empty lists included.</summary>
    Task SaveAsync(ExerciseMarks marks, CancellationToken cancellationToken = default);
}
