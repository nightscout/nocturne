using Nocturne.Core.Models;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// The treatments v1 and v3 clients of one tenant hold around the rows that <see cref="ServedRowChanges"/> is writing.
/// A read cannot say it while writes overlap: one can have committed and not told clients yet.
/// </summary>
/// <remarks>
/// The first write that reads a row does so before any of them commits a change to it, so its read is what clients hold.
/// From then on only what is sent changes it. All is forgotten when the last overlapping write ends. It is the memory of
/// one process, as SignalR's groups are.
/// </remarks>
internal sealed class HeldTreatments
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, StoredTreatmentRow> _known = [];
    private readonly Dictionary<string, Treatment> _held = new(StringComparer.Ordinal);
    private int _writes;

    /// <summary>
    /// Held by a write from its second read to its last send, so that the next one compares with what this one sent.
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
                if (treatment.Id is { } id && !(treatment.RecordId is { } record && _known.ContainsKey(record)))
                    _held.TryAdd(id, treatment);
            }

            foreach (var row in before.Around)
                _known.TryAdd(row.Id, row);
        }
    }

    /// <summary>Those of <paramref name="read"/> clients still hold, and the others that have a part among its rows, by id.</summary>
    public Dictionary<string, Treatment> Of(IReadOnlyCollection<ServedRows> read)
    {
        var treatments = read.SelectMany(r => r.Treatments).Select(t => t.Id).OfType<string>().ToHashSet();
        var rows = read.SelectMany(r => r.Around).Select(row => row.Id).ToHashSet();
        lock (_gate)
            return _held.Where(held => treatments.Contains(held.Key) || PartsOf(held.Value).Any(rows.Contains)).ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>The known rows <paramref name="treatments"/> were served from.</summary>
    public IReadOnlyList<StoredTreatmentRow> RowsOf(IEnumerable<Treatment> treatments)
    {
        lock (_gate)
            return [.. treatments.SelectMany(PartsOf).Where(_known.ContainsKey).Select(id => _known[id]).Distinct()];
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

                var known = served.RecordId is { } record && _known.ContainsKey(record);
                var created = !_held.ContainsKey(id) && (known || change.Created);
                if (created || _held.ContainsKey(id))
                    _held[id] = served;
                sent.Add(change with { Created = created });
            }

            return sent;
        }
    }

    private static IEnumerable<Guid> PartsOf(Treatment treatment) =>
        new[] { treatment.RecordId, treatment.CarbsRecordId }.OfType<Guid>();
}
