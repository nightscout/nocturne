using Nocturne.Core.Models;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// The treatments v1 and v3 clients of one tenant hold around the rows that <see cref="ServedRowChanges"/> is writing.
/// A read cannot say it while writes overlap: one can have committed and not told clients yet.
/// </summary>
/// <remarks>
/// The first of these writes that reads a row does so before any of them commits a change to it, so its read is taken for
/// what clients hold, until something is sent. An upload or a connector can still have stored the row and not told of it,
/// so only a treatment sent as new is certain to be held. All is forgotten when the last overlapping write ends. It is the
/// memory of one process, as SignalR's groups are.
/// </remarks>
internal sealed class HeldTreatments
{
    private readonly Lock _gate = new();
    private readonly HashSet<Guid> _known = [];
    private readonly Dictionary<string, Holding> _held = new(StringComparer.Ordinal);
    private int _writes;

    /// <summary>
    /// Held by a write from its second read to its last send, so that the next one compares with what this one sent. A write
    /// that waits too long goes on without it.
    /// </summary>
    public SemaphoreSlim Telling { get; } = new(1, 1);

    /// <summary>Starts a write, before its first read.</summary>
    public void Enter()
    {
        lock (_gate)
            _writes++;
    }

    public void Leave()
    {
        lock (_gate)
        {
            if (--_writes > 0)
                return;
            _known.Clear();
            _held.Clear();
        }
    }

    /// <summary>Adds what a write read before it commits, except of rows another write read first.</summary>
    public void Read(ServedRows before)
    {
        lock (_gate)
        {
            foreach (var treatment in before.Treatments)
            {
                if (treatment.Id is { } id && !(treatment.RecordId is { } record && _known.Contains(record)))
                    _held.TryAdd(id, new Holding(treatment, Certain: false));
            }

            _known.UnionWith(before.Around.Select(row => row.Id));
        }
    }

    /// <summary>
    /// The treatments clients hold that have a part among the rows of <paramref name="read"/>, by id, and those of its own:
    /// a duplicate group keeps its id when another copy leads it.
    /// </summary>
    public Dictionary<string, Treatment> Of(IReadOnlyCollection<ServedRows> read)
    {
        var ids = read.SelectMany(r => r.Treatments).Select(t => t.Id).OfType<string>().ToHashSet();
        var rows = read.SelectMany(r => r.Around).Select(row => row.Id).ToHashSet();
        lock (_gate)
            return _held.Where(held => ids.Contains(held.Key) || PartsOf(held.Value.Treatment).Any(rows.Contains))
                .ToDictionary(held => held.Key, held => held.Value.Treatment, StringComparer.Ordinal);
    }

    /// <summary>
    /// Takes note of what any write is about to send, and gives <paramref name="changes"/> back as clients need them: a v1
    /// client appends a create of a treatment it holds, and drops an update of one it does not hold.
    /// </summary>
    public IReadOnlyList<ServedChange> Send(IReadOnlyList<ServedChange> changes, IReadOnlyList<Treatment> removed)
    {
        lock (_gate)
        {
            if (_writes == 0)
                return changes;

            foreach (var id in removed.Select(t => t.Id).OfType<string>())
                _held.Remove(id);
            var sent = new List<ServedChange>();
            foreach (var change in changes)
            {
                if (change.Served is not { Id: { } id } served)
                {
                    sent.Add(change);
                    continue;
                }

                var known = served.RecordId is { } record && _known.Contains(record);
                var held = _held.GetValueOrDefault(id);
                var created = held is null ? known || change.Created : change.Created && !held.Certain;
                if (created || held is not null)
                    _held[id] = new Holding(served, Certain: created || held!.Certain);
                sent.Add(change with { Created = created });
            }

            return sent;
        }
    }

    /// <param name="Treatment">The treatment as it was last read or sent.</param>
    /// <param name="Certain">Whether it was sent as new since the first of the writes began.</param>
    private sealed record Holding(Treatment Treatment, bool Certain);

    private static IEnumerable<Guid> PartsOf(Treatment treatment) =>
        new[] { treatment.RecordId, treatment.CarbsRecordId }.OfType<Guid>();
}
