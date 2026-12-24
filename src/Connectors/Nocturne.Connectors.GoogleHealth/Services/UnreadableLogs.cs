using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.GoogleHealth.Services;

/// <summary>
/// The logs of one read that Google holds in a form Nocturne cannot read, and the keys of those with a resource
/// name, under which a log read before is stored. Reconciliation counts those keys as present, so a log that became
/// unreadable keeps the copy read before instead of being withdrawn.
/// </summary>
public sealed class UnreadableLogs
{
    private readonly List<UnreadRecord> records = [];
    private readonly List<string> keys = [];

    /// <summary>The logs that could not be read. One with no resource name is known by a digest of its text.</summary>
    public IReadOnlyList<UnreadRecord> Records => records;

    /// <summary>The keys of the unreadable logs that have a resource name.</summary>
    public IReadOnlyList<string> Keys => keys;

    internal void Add(string type, string? key, DateTime? at, string text)
    {
        records.Add(new UnreadRecord(UnreadRecordKind.Record, key ?? UnreadRecord.KeyOf(type, UnreadRecord.DigestOf(text)), at));
        if (key is not null) keys.Add(key);
    }
}
