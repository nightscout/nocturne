using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="CarbRatioSchedule"/> records representing a named insulin-to-carb ratio program.
/// </summary>
/// <remarks>
/// Carb ratio schedules store the time-of-day-based grams-per-unit schedules associated with a
/// therapy settings profile. The profile-scoped lookups they share with the other decomposed
/// siblings live on <see cref="IProfileScopedRepository{TRecord}"/>.
/// </remarks>
/// <seealso cref="CarbRatioSchedule"/>
/// <seealso cref="IBasalScheduleRepository"/>
/// <seealso cref="ISensitivityScheduleRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface ICarbRatioScheduleRepository : IProfileScopedRepository<CarbRatioSchedule>
{
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    new Task<IEnumerable<CarbRatioSchedule>> GetAsync(
        DateTime? from,
        DateTime? to,
        string? device,
        string? source,
        int limit = 100,
        int offset = 0,
        bool descending = true,
        CancellationToken ct = default
    );
}
