using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Models;

/// <summary>
///     What one run could not read, each record once however often the run meets it: a run that signs in again, or
///     splits its window, reads the same records twice, and the last reading counts.
/// </summary>
/// <param name="standing">
///     The kind of each record an earlier run left out, by key. Of the records a run reads whole only these are
///     remembered, since a run can read years of them.
/// </param>
public sealed class UnreadRecordLog(IReadOnlyDictionary<string, UnreadRecordKind>? standing = null)
{
    private readonly IReadOnlyDictionary<string, UnreadRecordKind> _standing =
        standing ?? new Dictionary<string, UnreadRecordKind>();

    private readonly Dictionary<string, UnreadRecord> _leftOut = new(StringComparer.Ordinal);
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);
    private readonly HashSet<string> _redated = new(StringComparer.Ordinal);

    /// <summary>The records the run left out.</summary>
    public IReadOnlyCollection<UnreadRecord> LeftOut => _leftOut.Values;

    /// <summary>The keys of the records an earlier run left out and this one read.</summary>
    public IReadOnlyCollection<string> Read => _read;

    /// <summary>The records of <see cref="LeftOut"/> that <see cref="AddRedated"/> named.</summary>
    public IEnumerable<UnreadRecord> Redated => LeftOut.Where(record => _redated.Contains(record.Key));

    /// <summary>
    ///     How many records the run left out that no note may stand for, since what it read does not tell whether an
    ///     earlier run stored them. The result counts them.
    /// </summary>
    public int CountedOnly { get; set; }

    public void AddLeftOut(UnreadRecord record)
    {
        _leftOut[record.Key] = record;
        _read.Remove(record.Key);
    }

    /// <summary>Records that the run read the record under <paramref name="key"/>, also one that says there is nothing to store.</summary>
    public void AddRead(string key)
    {
        _leftOut.Remove(key);
        if (_standing.ContainsKey(key))
            _read.Add(key);
    }

    /// <summary>
    ///     Records that a re-correction left the record under <paramref name="key"/> at no wrong time
    ///     (<see cref="SyncResult.DosesRedated"/>). It stays left out.
    /// </summary>
    public void AddRedated(string key) => _redated.Add(key);

    /// <summary>
    ///     Records that the run saw all there is of <paramref name="kind"/>, so a standing record of it that the run
    ///     did not leave out is over.
    /// </summary>
    /// <param name="kind">The kind the run saw all of.</param>
    /// <param name="held">The keys the source still holds, which stand although the run did not judge them.</param>
    public void AddReadAll(UnreadRecordKind kind, IReadOnlySet<string>? held = null)
    {
        foreach (var (key, standingKind) in _standing)
        {
            if (standingKind == kind && !_leftOut.ContainsKey(key) && held?.Contains(key) != true)
                _read.Add(key);
        }
    }

    /// <summary>
    ///     Takes the records one answer of the source holds. Two of them under one key are one record, left out when
    ///     either is: a source can send a corrected record beside the one it replaces.
    /// </summary>
    /// <returns>How many could not be read.</returns>
    public int Take(UnreadRecordKind kind, IReadOnlyCollection<FeedRecord> served)
    {
        foreach (var record in served.Where(record => !record.IsUnread))
            AddRead(record.Key);

        var unread = served.Where(record => record.IsUnread).ToList();
        foreach (var record in unread)
            AddLeftOut(new UnreadRecord(kind, record.Key, record.At));

        return unread.Count;
    }
}

/// <summary>One record of an answer of the source.</summary>
/// <param name="Key">As <see cref="UnreadRecord.Key"/>.</param>
/// <param name="At">As <see cref="UnreadRecord.At"/>. Only a record left out needs it.</param>
/// <param name="IsUnread">Whether it was left out for a value that could not be read.</param>
public readonly record struct FeedRecord(string Key, DateTime? At, bool IsUnread);
