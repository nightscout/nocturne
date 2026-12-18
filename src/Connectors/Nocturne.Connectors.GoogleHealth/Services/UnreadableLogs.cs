namespace Nocturne.Connectors.GoogleHealth.Services;

/// <summary>
/// The logs of one read that Google holds in a form Nocturne cannot read: how many, and the keys of those
/// with a resource name, under which a log read before is stored. Reconciliation counts those keys as
/// present, so a log that became unreadable keeps the copy read before instead of being withdrawn.
/// </summary>
public sealed class UnreadableLogs
{
    private readonly List<string> keys = [];

    /// <summary>How many logs could not be read.</summary>
    public int Count { get; private set; }

    /// <summary>The keys of the unreadable logs that have a resource name.</summary>
    public IReadOnlyList<string> Keys => keys;

    internal void Add(string? key)
    {
        Count++;
        if (key is not null) keys.Add(key);
    }
}
