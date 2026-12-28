using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="SensitivitySchedule"/> records representing the named insulin sensitivity
/// factor (ISF) schedule for a therapy profile (mg/dL per unit, time-of-day based).
/// </summary>
/// <remarks>
/// Sensitivity schedules are decomposed from legacy Nightscout profile uploads alongside
/// <see cref="BasalSchedule"/>, <see cref="CarbRatioSchedule"/>, and <see cref="TargetRangeSchedule"/>.
/// </remarks>
/// <seealso cref="SensitivitySchedule"/>
/// <seealso cref="IBasalScheduleRepository"/>
/// <seealso cref="ICarbRatioScheduleRepository"/>
/// <seealso cref="ITargetRangeScheduleRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface ISensitivityScheduleRepository : IProfileScopedRepository<SensitivitySchedule>
{
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    new Task<IEnumerable<SensitivitySchedule>> GetAsync(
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
