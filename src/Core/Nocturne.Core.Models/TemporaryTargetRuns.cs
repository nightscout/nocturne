namespace Nocturne.Core.Models;

/// <summary>
/// When each stored <see cref="StateSpanCategory.TemporaryTarget"/> ran, for the alert rules, the charts and the
/// reports. The treatment reads, the v2 summary and the v4 span lists serve each target with its planned end, and
/// ddata cuts its treatments itself by the same rule.
/// </summary>
/// <remarks>
/// A target is stored with the end it was planned to have, and a cancel is a span of its own, stored with no
/// end, so neither span alone says when the target stopped. As in Nightscout's <c>processDurations</c>, a
/// target ends at the next target or cancel that starts after it, whoever uploaded that one.
/// </remarks>
public static class TemporaryTargetRuns
{
    /// <summary>
    /// The targets of <paramref name="spans"/>, oldest start first, each with the end it ran to: its own, or
    /// the start of the next target or cancel when that is earlier. A cancel at a target's own start does not end
    /// it. Null while nothing has ended it. Cancels and spans of another category are left out.
    /// </summary>
    public static IReadOnlyList<(StateSpan Span, long? EndMills)> Of(IEnumerable<StateSpan> spans)
    {
        var ordered = spans
            .Where(s => s.Category == StateSpanCategory.TemporaryTarget)
            .OrderBy(s => s.StartMills)
            .ToList();
        var runs = new List<(StateSpan Span, long? EndMills)>();
        long? next = null;
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            var span = ordered[i];
            if (i + 1 < ordered.Count && ordered[i + 1].StartMills > span.StartMills)
                next = ordered[i + 1].StartMills;
            if (TemporaryTargetStates.IsCancelled(span.State))
                continue;
            runs.Add((span, next is { } cut && !(span.EndMills <= cut) ? cut : span.EndMills));
        }

        runs.Reverse();
        return runs;
    }
}
