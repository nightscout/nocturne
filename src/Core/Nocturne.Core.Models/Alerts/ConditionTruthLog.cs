namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// The truth of one condition of a rule over a replay: a leaf, a group, a NOT or a "for at least".
/// </summary>
/// <param name="NodeId">
/// The condition's place in the rule's tree in pre-order, from 0 at the root (docs/alerts/engine-semantics.md §2.2).
/// </param>
/// <param name="Points">The first evaluation, then each one at which the truth changed.</param>
public sealed record ConditionTruthLog(int NodeId, IReadOnlyList<TruthPoint> Points);

/// <summary>A truth that holds from <paramref name="AtMs"/> until the next point.</summary>
/// <param name="AtMs">The evaluation, in Unix milliseconds.</param>
/// <param name="Value">False when <paramref name="Unknown"/>.</param>
/// <param name="Unknown">A fact the condition needs was missing (docs/alerts/engine-semantics.md §2.4).</param>
public sealed record TruthPoint(long AtMs, bool Value, bool Unknown = false);
