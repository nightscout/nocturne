using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>Which sources sent steps or heart rate, and on which days.</summary>
public interface IHealthSourceRepository
{
    /// <summary>Every source with a stored record of <paramref name="metric"/>, whatever number of records it has.</summary>
    Task<IReadOnlyList<HealthSourceExtent>> GetExtentsAsync(HealthMetric metric, CancellationToken ct = default);

    /// <summary>
    /// Which of <paramref name="sources"/> sent records on which of the days that <paramref name="starts"/> bounds: day
    /// <c>d</c> runs from <c>starts[d]</c> to <c>starts[d + 1]</c>.
    /// </summary>
    Task<IReadOnlyList<HealthSourceDay>> GetDaysAsync(
        HealthMetric metric, IReadOnlyList<string?> sources, IReadOnlyList<DateTime> starts, CancellationToken ct = default);
}
