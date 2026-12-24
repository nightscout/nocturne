using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Glooko.Services;

/// <summary>
///     The SSV2 feeds whose records this run stored, cursor included, and how many records of them were stored. A pass
///     that starts again after a new sign-in does not read them again, so it puts their counts back
///     (<see cref="ResetTo"/>) and counts only the other feeds anew.
/// </summary>
internal sealed class GlookoSettledFeeds
{
    private readonly HashSet<string> _feeds = new(StringComparer.Ordinal);
    private Dictionary<SyncDataType, int> _settled = [];
    private Dictionary<SyncDataType, int> _seen = [];

    internal bool Any => _feeds.Count > 0;

    internal bool Contains(string feed) => _feeds.Contains(feed);

    /// <summary>Settles <paramref name="feeds"/> with all that was counted since the last call of this or <see cref="Pass"/>.</summary>
    internal void Settle(SyncResult result, IEnumerable<string> feeds)
    {
        var now = new Dictionary<SyncDataType, int>(result.ItemsSynced);
        _feeds.UnionWith(feeds);
        _settled = Combine(_settled, Combine(now, _seen, -1), 1);
        _seen = now;
    }

    /// <summary>Leaves what was counted since the last call to the pass that reads those feeds again.</summary>
    internal void Pass(SyncResult result) => _seen = new(result.ItemsSynced);

    /// <summary>Takes from <paramref name="result"/> every count but those of the settled feeds.</summary>
    internal void ResetTo(SyncResult result)
    {
        result.ItemsSynced.Clear();
        foreach (var (type, count) in _settled)
            result.ItemsSynced[type] = count;
        _seen = _settled;
    }

    private static Dictionary<SyncDataType, int> Combine(
        IReadOnlyDictionary<SyncDataType, int> counts, IReadOnlyDictionary<SyncDataType, int> other, int sign) =>
        counts.Keys.Union(other.Keys).ToDictionary(
            type => type, type => counts.GetValueOrDefault(type) + sign * other.GetValueOrDefault(type));
}
