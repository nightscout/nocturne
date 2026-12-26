namespace Nocturne.Connectors.Twiist.Mappers;

/// <summary>
/// The ids of records that twiist gives no id. The first record of a start time has the start time alone, and each further
/// one adds its number.
/// </summary>
/// <param name="idAt">The id of the nth record of a start time, from 1.</param>
/// <param name="amountOf">The amount of a record that twiist sends.</param>
/// <param name="storedAmountOf">The amount of a stored row.</param>
/// <param name="isAmountOfPerson">Whether a person changed the amount of a stored row.</param>
internal sealed class TwiistUnnamedRecords<TSent, TStored>(
    Func<DateTime, int, string> idAt,
    Func<TSent, double> amountOf,
    Func<TStored, double> storedAmountOf,
    Func<TStored, bool> isAmountOfPerson)
    where TSent : class
{
    /// <summary>A guess of how many records of one start time are ever removed. One stored past it is not found again.</summary>
    private const int MostRemoved = 3;

    /// <summary>
    /// The ids <paramref name="sent"/> records of one start time can be stored under. More than twiist sends now, since a
    /// record it no longer sends stays stored.
    /// </summary>
    public IEnumerable<string> StoredIdsAt(DateTime start, int sent) => IdsAt(start, sent + MostRemoved);

    /// <summary>
    /// The records of one start time, each with the id that holds its amount in <paramref name="stored"/>. A record that no
    /// row holds is one twiist changed when as many are stored as are sent, and is written over the row that is left.
    /// Otherwise nothing says which row it was, so it takes an id that is free.
    /// </summary>
    /// <remarks>
    /// An amount a person changed matches no record. When the counts differ, its row goes first to one that is left, which
    /// the store then does not write over it. Added beside it, the record would count twice. A gap in the ids is a record
    /// that a person deleted, which must not come back in the row of another.
    /// </remarks>
    public IEnumerable<(TSent Record, string Id)> Named(
        DateTime start, IReadOnlyList<TSent> records, IReadOnlyDictionary<string, TStored> stored)
    {
        var rows = StoredIdsAt(start, records.Count).Where(stored.ContainsKey).ToList();
        var sameCount = rows.SequenceEqual(IdsAt(start, records.Count));
        var free = IdsAt(start, rows.Count > records.Count ? records.Count + MostRemoved : records.Count)
            .Where(id => !stored.ContainsKey(id)).ToList();
        var ids = new Dictionary<TSent, string>(ReferenceEqualityComparer.Instance);
        foreach (var record in records)
            if (rows.Find(id => stored[id] is var row && !isAmountOfPerson(row) && storedAmountOf(row) == amountOf(record)) is { } held)
            {
                ids[record] = held;
                rows.Remove(held);
            }

        var left = new Queue<string>(sameCount ? rows : [.. rows.Where(id => isAmountOfPerson(stored[id])), .. free]);
        foreach (var record in records.Where(record => !ids.ContainsKey(record)))
            if (left.TryDequeue(out var id))
                ids[record] = id;

        return records.Where(ids.ContainsKey).Select(record => (record, ids[record]));
    }

    private IEnumerable<string> IdsAt(DateTime start, int count) => Enumerable.Range(1, count).Select(place => idAt(start, place));
}
