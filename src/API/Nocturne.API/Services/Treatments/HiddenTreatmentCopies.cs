using System.Collections.Concurrent;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Keeps the treatment records the live writes of its scope left as copies reads hide
/// (<see cref="RecordTypeChange.Hidden"/>), for <see cref="TreatmentService"/> to announce the write by.
/// </summary>
internal sealed class HiddenTreatmentCopies : IRecordChangeSubscriber
{
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _hidden = new();

    public RecordChangeStage Stage => RecordChangeStage.Invalidate;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        foreach (var change in batch.Changes)
        {
            if (change.Origin != WriteOrigin.Live || !LegacyTreatmentTables.Models.Contains(change.RecordType))
                continue;
            foreach (var id in change.Hidden)
                _hidden.Enqueue((change.RecordType, id));
        }

        return Task.CompletedTask;
    }

    /// <summary>The records kept since the last call, by model.</summary>
    public ILookup<Type, Guid> Take()
    {
        var taken = new HashSet<(Type Model, Guid Id)>();
        while (_hidden.TryDequeue(out var copy))
            taken.Add(copy);
        return taken.ToLookup(copy => copy.Model, copy => copy.Id);
    }
}
