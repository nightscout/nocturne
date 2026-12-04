using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>The temporary targets and overrides a tenant marked as exercise.</summary>
public interface IExerciseAdjustmentRepository
{
    /// <summary>The marked identities, or null when the tenant has never saved a choice.</summary>
    Task<IReadOnlyList<AdjustmentIdentity>?> GetMarkedAsync(CancellationToken cancellationToken = default);

    /// <summary>Replaces the tenant's marked identities with <paramref name="marked"/>, an empty list included.</summary>
    Task SaveMarkedAsync(IReadOnlyList<AdjustmentIdentity> marked, CancellationToken cancellationToken = default);
}
