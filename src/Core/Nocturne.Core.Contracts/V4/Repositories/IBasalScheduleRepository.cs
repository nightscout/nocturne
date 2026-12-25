using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="BasalSchedule"/> records representing a named scheduled basal rate program.
/// </summary>
/// <remarks>
/// One of the five siblings a legacy Nightscout profile upload decomposes into; the profile-scoped
/// lookups they share live on <see cref="IProfileScopedRepository{TRecord}"/>.
/// </remarks>
/// <seealso cref="BasalSchedule"/>
/// <seealso cref="IV4Repository{T}"/>
public interface IBasalScheduleRepository : IProfileScopedRepository<BasalSchedule>
{
    /// <inheritdoc cref="IV4Repository{T}.GetAsync"/>
    new Task<IEnumerable<BasalSchedule>> GetAsync(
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
