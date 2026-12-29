namespace Nocturne.Core.Models.Alerts;

/// <summary>
/// The truth of one leaf of a rule's condition tree over a replay, by its leaf id (docs/alerts/engine-semantics.md §2.2).
/// </summary>
/// <param name="Points">The first evaluation, then each one at which the truth changed.</param>
public sealed record LeafTransitionLog(int LeafId, IReadOnlyList<TruthPoint> Points);
