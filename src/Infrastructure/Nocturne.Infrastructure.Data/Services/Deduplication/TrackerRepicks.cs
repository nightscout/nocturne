using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// Tells the trackers that a duplicate group of device events has another primary, after a commit that made it so
/// without a live write: a merge of groups, a re-pick or the linking of an import. The run that the outranked copy
/// started, or the end it gave a run, then goes to the record that now stands for the change, as when a live write
/// outranks a copy.
/// </summary>
/// <remarks>
/// Only a copy that started or ended a run counts (<see cref="IDeviceEventReactor.GetReactedAsync"/>), so a merge in a
/// tenant's history starts no run. A failure is logged and swallowed: the merge is committed.
/// </remarks>
internal static class TrackerRepicks
{
    /// <param name="contexts">Reads the primaries.</param>
    /// <param name="reactor">Null outside a host that has trackers, where nothing is told.</param>
    /// <param name="outranked">The device events that are no longer the primary of their group.</param>
    /// <param name="logger">Where a failure goes.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task TellAsync(
        INocturneDbContextFactory contexts, IDeviceEventReactor? reactor, IReadOnlyCollection<Guid> outranked,
        ILogger logger, CancellationToken ct)
    {
        if (reactor is null || outranked.Count == 0)
            return;

        try
        {
            var reacted = await reactor.GetReactedAsync(outranked, ct);
            if (reacted.Count == 0)
                return;

            await using var db = await contexts.CreateAsync(ct);
            Guid[] primaries =
            [
                .. (await DuplicateGroupPrimaries.GroupLinksAsync(db, RecordType.DeviceEvent, [.. reacted], ct))
                    .Where(link => link.IsPrimary && !reacted.Contains(link.RecordId))
                    .Select(link => link.RecordId).Distinct(),
            ];
            var events = await db.WriteWithHistoryClampLiftedAsync(
                token => db.DeviceEvents.AsNoTracking().Where(e => primaries.Contains(e.Id)).ToListAsync(token), ct);
            if (events.Count > 0)
                await reactor.OnRepickedAsync([.. events.Select(DeviceEventMapper.ToDomainModel)], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Moving tracker runs off {Count} outranked device event(s) failed", outranked.Count);
        }
    }
}
