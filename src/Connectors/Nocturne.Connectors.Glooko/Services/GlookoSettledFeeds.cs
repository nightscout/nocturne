using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Glooko.Services;

/// <summary>
///     The SSV2 feeds whose records this run stored, cursor included, and what the result counted of them. A pass
///     that starts again after a new sign-in does not read them again, so it puts their counts back
///     (<see cref="ResetTo"/>) and counts only the other feeds anew.
/// </summary>
internal sealed class GlookoSettledFeeds
{
    private readonly HashSet<string> _feeds = new(StringComparer.Ordinal);
    private Counts _settled = Counts.None;
    private Counts _seen = Counts.None;

    internal bool Any => _feeds.Count > 0;

    internal bool Contains(string feed) => _feeds.Contains(feed);

    /// <summary>Settles <paramref name="feeds"/> with all that was counted since the last call of this or <see cref="Pass"/>.</summary>
    internal void Settle(SyncResult result, IEnumerable<string> feeds)
    {
        var now = Counts.Of(result);
        _feeds.UnionWith(feeds);
        _settled = _settled.Plus(now.Minus(_seen));
        _seen = now;
    }

    /// <summary>Leaves what was counted since the last call to the pass that reads those feeds again.</summary>
    internal void Pass(SyncResult result) => _seen = Counts.Of(result);

    /// <summary>Takes from <paramref name="result"/> every count but those of the settled feeds.</summary>
    internal void ResetTo(SyncResult result)
    {
        result.ItemsSynced.Clear();
        foreach (var (type, count) in _settled.Synced)
            result.ItemsSynced[type] = count;
        result.ItemsUnreadable = _settled.Unreadable;
        result.DosesUnreadable = _settled.Doses;
        result.DosesRedated = _settled.Redated;
        result.FoodsNotToldApart = _settled.FoodsNotToldApart;
        _seen = _settled;
    }

    private sealed record Counts(
        IReadOnlyDictionary<SyncDataType, int> Synced, int Unreadable, int Doses, int Redated, int FoodsNotToldApart)
    {
        internal static readonly Counts None = new(new Dictionary<SyncDataType, int>(), 0, 0, 0, 0);

        internal static Counts Of(SyncResult result) =>
            new(new Dictionary<SyncDataType, int>(result.ItemsSynced), result.ItemsUnreadable, result.DosesUnreadable,
                result.DosesRedated, result.FoodsNotToldApart);

        internal Counts Plus(Counts other) => Combine(other, 1);

        internal Counts Minus(Counts other) => Combine(other, -1);

        private Counts Combine(Counts other, int sign) => new(
            Synced.Keys.Union(other.Synced.Keys).ToDictionary(
                type => type,
                type => Synced.GetValueOrDefault(type) + sign * other.Synced.GetValueOrDefault(type)),
            Unreadable + sign * other.Unreadable,
            Doses + sign * other.Doses,
            Redated + sign * other.Redated,
            FoodsNotToldApart + sign * other.FoodsNotToldApart);
    }
}
