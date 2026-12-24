using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="TargetRangeSchedule"/> records representing the named blood glucose
/// target range schedule for a therapy profile (low and high targets in mg/dL, time-of-day based).
/// </summary>
/// <remarks>
/// Target range schedules are decomposed from legacy Nightscout profile uploads alongside
/// <see cref="BasalSchedule"/>, <see cref="CarbRatioSchedule"/>, and <see cref="SensitivitySchedule"/>.
/// </remarks>
/// <seealso cref="TargetRangeSchedule"/>
/// <seealso cref="IBasalScheduleRepository"/>
/// <seealso cref="ISensitivityScheduleRepository"/>
/// <seealso cref="IV4Repository{T}"/>
public interface ITargetRangeScheduleRepository : IProfileScopedRepository<TargetRangeSchedule>
{
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    new Task<IEnumerable<TargetRangeSchedule>> GetAsync(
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
