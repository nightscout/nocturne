using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Events;

/// <summary>The upstream write-back sends treatments to, for a writer that announces them to no other sink.</summary>
public interface ITreatmentUpstream : IDataEventSink<Treatment>, ITreatmentUpstreamDeletion
{
    /// <summary>Whether a write would be sent: write-back is on and neither paused nor held back by failures.</summary>
    Task<bool> IsReadyAsync(CancellationToken ct = default);

    /// <summary>
    /// Sends <paramref name="treatment"/> as an update, and once it is accepted removes the documents upstream holds
    /// under <paramref name="absorbedKeys"/>, the legacy ids, or row uuids, of records it now serves the content of.
    /// </summary>
    Task AbsorbAsync(Treatment treatment, IReadOnlyCollection<string> absorbedKeys, CancellationToken ct = default);
}
