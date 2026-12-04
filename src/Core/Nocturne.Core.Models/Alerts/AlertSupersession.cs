namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// The tenant's stored <c>supersedes</c> relation and the rules with an alert open: the data the
/// engine decides from whether a rule is silent (docs/alerts/engine-semantics.md §6.5.6). The host
/// never decides it.
/// </summary>
/// <param name="Supersedes">Each rule's stored <c>supersedes</c>, keyed by the rule that declares it; a
/// rule that declares none is absent.</param>
/// <param name="Open">The rules with an excursion open, active or in hysteresis.</param>
public sealed record AlertSupersession(
    IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> Supersedes,
    IReadOnlySet<Guid> Open)
{
    public static AlertSupersession None { get; } =
        new(new Dictionary<Guid, IReadOnlyList<Guid>>(), new HashSet<Guid>());

    /// <summary>The rules another rule supersedes: the only rules the engine can find silent.</summary>
    public IReadOnlySet<Guid> Superseded { get; } = Supersedes.Values.SelectMany(ids => ids).ToHashSet();

    /// <summary>The relation with <paramref name="ruleId"/> open or not.</summary>
    public AlertSupersession WithOpen(Guid ruleId, bool open)
    {
        if (Open.Contains(ruleId) == open)
            return this;
        var next = new HashSet<Guid>(Open);
        if (open)
            next.Add(ruleId);
        else
            next.Remove(ruleId);
        return this with { Open = next };
    }

    /// <summary>
    /// <paramref name="rules"/> in an order in which a rule comes after every rule that reaches it
    /// through <see cref="Supersedes"/>, so that an opening in a pass is open for the rules it
    /// silences. Otherwise the given order is kept; the members of a cycle, which validation keeps out
    /// of the store, keep theirs.
    /// </summary>
    public IReadOnlyList<T> Order<T>(IReadOnlyList<T> rules, Func<T, Guid> idOf)
    {
        if (Supersedes.Count == 0)
            return rules;

        var rank = new Dictionary<Guid, int>();
        int RankOf(Guid id, HashSet<Guid> path)
        {
            if (rank.TryGetValue(id, out var known))
                return known;
            if (!path.Add(id))
                return 0;
            var depth = 0;
            foreach (var (higher, lowers) in Supersedes)
            {
                if (lowers.Contains(id))
                    depth = Math.Max(depth, RankOf(higher, path) + 1);
            }
            path.Remove(id);
            rank[id] = depth;
            return depth;
        }

        return rules
            .Select((rule, index) => (Rule: rule, Index: index, Rank: RankOf(idOf(rule), [])))
            .OrderBy(r => r.Rank)
            .ThenBy(r => r.Index)
            .Select(r => r.Rule)
            .ToList();
    }
}

/// <summary>A walk over a graph of rules, such as their <c>alert_state</c> references or their <c>supersedes</c>.</summary>
public static class RuleGraph
{
    /// <summary>
    /// Whether <paramref name="target"/> is reached from <paramref name="from"/> along
    /// <paramref name="next"/>, counting <paramref name="from"/> itself.
    /// </summary>
    /// <remarks>An id is marked when it is queued, so it is queued at most once.</remarks>
    public static bool Reaches(IEnumerable<Guid> from, Guid target, Func<Guid, IEnumerable<Guid>> next)
    {
        var visited = new HashSet<Guid>();
        var queue = new Queue<Guid>();
        foreach (var id in from)
        {
            if (visited.Add(id))
                queue.Enqueue(id);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current == target)
                return true;
            foreach (var following in next(current))
            {
                if (visited.Add(following))
                    queue.Enqueue(following);
            }
        }

        return false;
    }
}
