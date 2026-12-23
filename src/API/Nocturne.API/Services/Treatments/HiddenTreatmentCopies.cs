using System.Collections.Concurrent;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>The treatment records a write linked as copies.</summary>
/// <param name="Hidden">Those it left as copies reads hide (<see cref="RecordTypeChange.Hidden"/>), by model.</param>
/// <param name="Joined">Those it inserted into a stored duplicate group (<see cref="RecordTypeChange.Joined"/>), by model.</param>
internal sealed record LinkedCopies(ILookup<Type, Guid> Hidden, ILookup<Type, Guid> Joined)
{
    public static LinkedCopies None { get; } = new HiddenTreatmentCopies().Take();
}

/// <summary>
/// Keeps the treatment records the live writes of its scope linked as copies, for <see cref="TreatmentService"/>
/// to announce the write by.
/// </summary>
internal sealed class HiddenTreatmentCopies : IRecordChangeSubscriber
{
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _hidden = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _joined = new();

    public RecordChangeStage Stage => RecordChangeStage.Invalidate;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        foreach (var change in batch.Changes)
        {
            if (change.Origin != WriteOrigin.Live || !LegacyTreatmentTables.Models.Contains(change.RecordType))
                continue;
            foreach (var id in change.Hidden)
                _hidden.Enqueue((change.RecordType, id));
            foreach (var id in change.Joined)
                _joined.Enqueue((change.RecordType, id));
        }

        return Task.CompletedTask;
    }

    /// <summary>The records kept since the last call.</summary>
    public LinkedCopies Take() => new(Drain(_hidden), Drain(_joined));

    private static ILookup<Type, Guid> Drain(ConcurrentQueue<(Type Model, Guid Id)> kept)
    {
        var taken = new HashSet<(Type Model, Guid Id)>();
        while (kept.TryDequeue(out var copy))
            taken.Add(copy);
        return taken.ToLookup(copy => copy.Model, copy => copy.Id);
    }
}
