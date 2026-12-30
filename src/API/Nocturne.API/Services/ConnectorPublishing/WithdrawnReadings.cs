using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// Takes the documents of readings that a connector deletes out of Nightscout. It is for readings what
/// <see cref="Core.Contracts.Treatments.ITreatmentService.DeletingByConnectorAsync"/> is for treatments.
/// </summary>
/// <param name="keys">Says which of the deleted readings upstream accepted.</param>
/// <param name="logger">Told of a failed read.</param>
/// <param name="upstream">None where no write-back connector is installed.</param>
/// <param name="served">Tells a send of one of the readings that is under way of the delete. None in tests of one write.</param>
internal sealed class WithdrawnReadings(
    IDecomposedEntryKeys keys, ILogger<WithdrawnReadings> logger, IUpstreamDeletion<Entry>? upstream = null,
    ServedDocuments? served = null)
{
    /// <summary>
    /// Runs <paramref name="delete"/> of the readings <paramref name="source"/> stored under <paramref name="legacyIds"/>,
    /// and removes the documents of those it deleted, also when it fails part way: a retry does not find them.
    /// </summary>
    /// <remarks>
    /// It waits for the removal: the source can send the reading of the same time again, and Nightscout writes that
    /// onto the document that is to go.
    /// </remarks>
    public async Task<int> DeletingAsync(string source, IReadOnlyCollection<string> legacyIds, Func<Task<int>> delete)
    {
        try
        {
            return await delete();
        }
        finally
        {
            served?.Note(legacyIds);
            if (upstream is not null)
                await RemoveAsync(upstream, source, legacyIds);
        }
    }

    /// <remarks>Uncancellable, since the delete has committed.</remarks>
    private async Task RemoveAsync(IUpstreamDeletion<Entry> from, string source, IReadOnlyCollection<string> legacyIds)
    {
        try
        {
            var sent = await keys.GetSentIdsOfDeletedAsync(source, legacyIds, CancellationToken.None);
            if (sent.Count > 0)
                await from.RemoveAsync(sent, CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "Whether {Count} readings that {Source} deleted have a copy upstream could not be read", legacyIds.Count, source);
        }
    }
}
