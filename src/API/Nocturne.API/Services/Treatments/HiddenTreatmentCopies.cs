using System.Collections.Concurrent;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>What a write did to treatment records that changes which of them reads show.</summary>
/// <param name="Hidden">Those it left as copies reads hide (<see cref="RecordTypeChange.Hidden"/>), by model.</param>
/// <param name="Joined">Those it inserted into a stored duplicate group (<see cref="RecordTypeChange.Joined"/>), by model.</param>
/// <param name="Inserted">Those it inserted, by model.</param>
/// <param name="Deleted">Those it deleted, by model.</param>
/// <param name="DeletedCopies">Those of <paramref name="Deleted"/> reads already hid (<see cref="RecordTypeChange.DeletedCopies"/>).</param>
internal sealed record LinkedCopies(
    ILookup<Type, Guid> Hidden, ILookup<Type, Guid> Joined, ILookup<Type, Guid> Inserted, ILookup<Type, Guid> Deleted,
    IReadOnlySet<Guid> DeletedCopies)
{
    /// <summary>The records it changed or inserted; one it wrote as it was is not among them.</summary>
    public IReadOnlySet<Guid> Written { get; init; } = new HashSet<Guid>();

    public static LinkedCopies None { get; } = new HiddenTreatmentCopies().Take();
}

/// <summary>
/// Keeps the treatment records the live writes of its scope linked as copies, inserted or deleted, for
/// <see cref="TreatmentService"/> to announce the write by.
/// </summary>
internal sealed class HiddenTreatmentCopies : IRecordChangeSubscriber
{
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _hidden = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _joined = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _inserted = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _deleted = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _deletedCopies = new();
    private readonly ConcurrentQueue<(Type Model, Guid Id)> _written = new();

    public RecordChangeStage Stage => RecordChangeStage.Invalidate;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        foreach (var change in batch.Changes)
        {
            if (change.Origin != WriteOrigin.Live || !LegacyTreatmentTables.Models.Contains(change.RecordType))
                continue;
            Keep(_hidden, change.Hidden);
            Keep(_joined, change.Joined);
            Keep(_inserted, change.Created.Select(RowOf).OfType<Guid>());
            Keep(_deleted, change.Deleted.Select(RowOf).OfType<Guid>());
            Keep(_deletedCopies, change.DeletedCopies);
            Keep(_written, change.Created.Concat(change.Updated).Select(RowOf).OfType<Guid>());

            void Keep(ConcurrentQueue<(Type Model, Guid Id)> kept, IEnumerable<Guid> ids)
            {
                foreach (var id in ids)
                    kept.Enqueue((change.RecordType, id));
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>The records kept since the last call.</summary>
    public LinkedCopies Take() => new(
        ByModel(Drain(_hidden)), ByModel(Drain(_joined)), ByModel(Drain(_inserted)), ByModel(Drain(_deleted)), Ids(Drain(_deletedCopies)))
    {
        Written = Ids(Drain(_written)),
    };

    private static Guid? RowOf(object record) => record switch
    {
        IV4Record { Id: var id } => id,
        StateSpan { RecordId: var id } => id,
        _ => null,
    };

    private static HashSet<(Type Model, Guid Id)> Drain(ConcurrentQueue<(Type Model, Guid Id)> kept)
    {
        var taken = new HashSet<(Type Model, Guid Id)>();
        while (kept.TryDequeue(out var record))
            taken.Add(record);
        return taken;
    }

    private static ILookup<Type, Guid> ByModel(IEnumerable<(Type Model, Guid Id)> records) =>
        records.ToLookup(record => record.Model, record => record.Id);

    private static IReadOnlySet<Guid> Ids(IEnumerable<(Type Model, Guid Id)> records) =>
        records.Select(record => record.Id).ToHashSet();
}
