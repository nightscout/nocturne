using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Sends the activities that <see cref="V4TreatmentChanges"/> kept onto the documents upstream holds of them, as v1 serves
/// them, through the sink that a v1 edit goes through.
/// </summary>
/// <remarks>
/// One that upstream holds no document of is not sent: neither a v4 write nor a connector gives upstream a new activity
/// here. A person's edit over v4 of one that was pulled or imported from a Nightscout site is sent, as their edit over v1 is.
/// </remarks>
/// <param name="keys">Says which of them upstream holds.</param>
/// <param name="activities">Reads them as they are served now.</param>
/// <param name="sends">The sends upstream.</param>
/// <param name="served">Tells a send of one of them that is under way elsewhere of this write.</param>
/// <param name="upstream">Says whether write-back is on; none where no write-back connector is installed.</param>
/// <param name="deletion">The removals upstream.</param>
internal sealed class V4ActivityWrites(
    IDecomposedActivityKeys keys, IActivityService activities, IDataEventSink<Activity> sends, ServedDocuments served,
    ITreatmentUpstream? upstream = null, IUpstreamDeletion<Activity>? deletion = null)
{
    public async Task SendAsync(V4TreatmentChanges changes)
    {
        if (upstream is null || deletion is null || !await upstream.IsReadyAsync(CancellationToken.None))
            return;

        // Before what was sent is read: a first send that is under way is in no row yet, and looks for the note once it ends.
        // A night is served by its uuid, and the others by their key.
        served.Note(changes.Activities.Keys.Concat(changes.DeletedActivities.SelectMany(row => new[] { row.Key, row.Id.ToString() })));

        // Only Nocturne's own documents: the source of a pulled one took it back itself.
        var gone = (await keys.GetSentDocumentsOfDeletedAsync([.. changes.DeletedActivities.Select(row => row.Id)], CancellationToken.None))
            .Where(document => document.IsNocturnes).Select(document => document.Id).ToList();
        if (gone.Count > 0)
            await deletion.RemoveAsync(gone, CancellationToken.None);

        var held = await keys.GetHeldUpstreamAsync(
            [.. changes.Activities.Keys], orHeldBefore: !changes.OnlySent, CancellationToken.None);
        foreach (var (id, kept) in held)
        {
            // Records of two kinds can share the id, and which of them upstream holds is then not known. A connector writes
            // a night again at each sync, changed or not.
            if (await activities.GetStoredActivitiesAsync(id, CancellationToken.None) is [var activity]
                && !(changes.OnlySent && WriteBackFingerprint.IsLastSend(kept, WriteBackFingerprint.Of(activity))))
                await sends.OnUpdatedAsync(activity, CancellationToken.None);
        }
    }
}
