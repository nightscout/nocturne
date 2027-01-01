using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Events;

/// <summary>The upstream write-back sends treatments to, for a writer that announces them to no other sink.</summary>
public interface ITreatmentUpstream : IDataEventSink<Treatment>, ITreatmentUpstreamDeletion
{
    /// <summary>Whether a write would be sent: write-back is on and neither paused nor held back by failures.</summary>
    Task<bool> IsReadyAsync(CancellationToken ct = default);

    /// <summary>
    /// Whether upstream holds the record <paramref name="key"/> names, its legacy id or else its uuid, in a document
    /// write-back did not create. Null when upstream cannot say: nothing may then be sent that depends on it.
    /// </summary>
    Task<bool?> HoldsAnothersAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Whether upstream still has a document of the record <paramref name="key"/> names, its legacy id or else its uuid,
    /// whoever created it. Null when upstream cannot say.
    /// </summary>
    Task<bool?> HoldsAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Sends <paramref name="treatment"/> as an update, and once it is accepted removes the <paramref name="absorbed"/>
    /// documents, each named by the legacy id, or else the uuid, of a record whose content the treatment now carries or
    /// that was deleted from it.
    /// </summary>
    /// <returns>
    /// Whether upstream accepted the treatment, or has no document it is to go to
    /// (<see cref="Treatment.StaysUnderItsId"/>). When false, the absorbed documents are left.
    /// </returns>
    Task<bool> AbsorbAsync(Treatment treatment, IReadOnlyCollection<SentDocument> absorbed, CancellationToken ct = default);
}
