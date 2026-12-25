using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>The <see cref="SitePlacement"/> records, read and written by the device events that placed them.</summary>
public interface ISitePlacementRepository
{
    /// <summary>The live placement of each of <paramref name="deviceEventIds"/> that has one.</summary>
    Task<IReadOnlyList<SitePlacement>> GetLiveByDeviceEventIdsAsync(
        IReadOnlyCollection<Guid> deviceEventIds, CancellationToken ct = default);

    /// <summary>
    /// Writes <paramref name="placed"/>, inserting each with an empty id and updating the stored row of
    /// each other, soft-deletes <paramref name="removed"/>, and touches each device event this reader
    /// can see that one of them belongs to, in one save. The touch moves the event's
    /// <c>sys_updated_at</c>, so v3 history and the treatments' last-modified serve the event again with
    /// its new <c>location</c> and <c>arrow</c>.
    /// </summary>
    Task WriteForDeviceEventsAsync(
        IReadOnlyCollection<SitePlacement> placed, IReadOnlyCollection<SitePlacement> removed, CancellationToken ct = default);
}
