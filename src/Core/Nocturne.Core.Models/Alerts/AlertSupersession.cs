namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// The tenant's stored <c>supersedes</c> relation, its severities and the rules with an alert open: the data the
/// engine decides from whether a rule is silent (docs/alerts/engine-semantics.md §6.5.6). The host
/// never decides it.
/// </summary>
/// <param name="Supersedes">Each rule's stored <c>supersedes</c>, keyed by the rule that declares it; a
/// rule that declares none is absent.</param>
/// <param name="Severities">The severity of each rule, which decides whether a rule may silence another.</param>
/// <param name="Open">The rules with an excursion open, active or in hysteresis.</param>
/// <param name="Muted">The rules of <paramref name="Open"/> whose alert Do Not Disturb kept from being
/// sent, which silence nothing.</param>
public sealed record AlertSupersession(
    IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> Supersedes,
    IReadOnlyDictionary<Guid, AlertRuleSeverity> Severities,
    IReadOnlySet<Guid> Open,
    IReadOnlySet<Guid> Muted)
{
    public static AlertSupersession None { get; } =
        new(new Dictionary<Guid, IReadOnlyList<Guid>>(), new Dictionary<Guid, AlertRuleSeverity>(),
            new HashSet<Guid>(), new HashSet<Guid>());

    /// <summary>Rules with no channel that reaches anybody now, which silence nothing while they are.</summary>
    public IReadOnlySet<Guid> Unreachable { get; init; } = new HashSet<Guid>();

    /// <summary>The open rules whose alert nobody is told of: the engine's <c>muted</c>.</summary>
    public IReadOnlySet<Guid> Unheard => Unreachable.Count == 0
        ? Muted
        : new HashSet<Guid>(Muted.Concat(Unreachable.Where(Open.Contains)));

    /// <summary>The rules another rule supersedes: the only rules the engine can find silent.</summary>
    public IReadOnlySet<Guid> Superseded { get; } = Supersedes.Values.SelectMany(ids => ids).ToHashSet();

    /// <summary>
    /// The relation with <paramref name="ruleId"/> open, its alert kept from being sent by Do Not
    /// Disturb when <paramref name="muted"/>.
    /// </summary>
    public AlertSupersession WithOpened(Guid ruleId, bool muted) => this with
    {
        Open = new HashSet<Guid>(Open) { ruleId },
        Muted = muted ? new HashSet<Guid>(Muted) { ruleId } : Without(Muted, ruleId),
    };

    /// <summary>The relation with <paramref name="ruleId"/> not open.</summary>
    public AlertSupersession WithClosed(Guid ruleId) => this with
    {
        Open = Without(Open, ruleId),
        Muted = Without(Muted, ruleId),
    };

    private static HashSet<Guid> Without(IReadOnlySet<Guid> rules, Guid ruleId) => [.. rules.Where(id => id != ruleId)];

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
    public static bool Reaches(IEnumerable<Guid> from, Guid target, Func<Guid, IEnumerable<Guid>> next) =>
        ReachedFrom(from, next).Contains(target);

    /// <summary>Every id reached from <paramref name="from"/> along <paramref name="next"/>, <paramref name="from"/> itself included.</summary>
    /// <remarks>An id is marked when it is queued, so it is queued at most once.</remarks>
    public static IReadOnlySet<Guid> ReachedFrom(IEnumerable<Guid> from, Func<Guid, IEnumerable<Guid>> next)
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
            foreach (var following in next(queue.Dequeue()))
            {
                if (visited.Add(following))
                    queue.Enqueue(following);
            }
        }

        return visited;
    }
}

/// <summary>
/// The severity rule of the <c>supersedes</c> relation: a rule never supersedes a more severe one,
/// directly or through other rules (docs/alerts/engine-semantics.md §6.5.6). The engine ignores a
/// stored relation that breaks it. No edit of a rule makes one; a severity that follows a tracker's
/// threshold, or that a setup preset gives an adopted rule, can.
/// </summary>
public static class SupersedesSeverity
{
    /// <summary>Whether a rule of <paramref name="higher"/> severity may supersede one of <paramref name="lower"/> severity.</summary>
    public static bool Allows(AlertRuleSeverity higher, AlertRuleSeverity lower) => Rank(higher) >= Rank(lower);

    /// <summary>The severities a rule may have to supersede one of <paramref name="lower"/> severity.</summary>
    public static IReadOnlyList<AlertRuleSeverity> AllowedOver(AlertRuleSeverity lower) =>
        [.. Enum.GetValues<AlertRuleSeverity>().Where(higher => Allows(higher, lower))];

    /// <summary>Each pair of rules in which the first reaches the more severe second along <paramref name="supersedes"/>.</summary>
    public static IReadOnlySet<(Guid Higher, Guid Lower)> Broken(
        IReadOnlyDictionary<Guid, AlertRuleSeverity> severities, Func<Guid, IEnumerable<Guid>> supersedes) =>
        severities.Keys
            .SelectMany(higher => RuleGraph.ReachedFrom(supersedes(higher), supersedes)
                .Where(lower => severities.TryGetValue(lower, out var severity) && !Allows(severities[higher], severity))
                .Select(lower => (higher, lower)))
            .ToHashSet();

    private static int Rank(AlertRuleSeverity severity) => severity switch
    {
        AlertRuleSeverity.Info => 0,
        AlertRuleSeverity.Warning => 1,
        AlertRuleSeverity.Critical => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(severity), severity, null),
    };
}
