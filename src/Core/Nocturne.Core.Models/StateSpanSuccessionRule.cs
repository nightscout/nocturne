namespace Nocturne.Core.Models;

/// <summary>
/// The part of the store's succession rule that reads only a span's category, state and times: which later
/// span ends an open span of an exclusive category. The store applies it to its rows and the pump-mode
/// folds to the spans they predict the store's ends for, so a span a fold ends and one the store ends
/// follow one rule.
/// </summary>
public static class StateSpanSuccessionRule
{
    /// <summary>
    /// Whether a span of <paramref name="category"/> conflicts only with spans of its line
    /// (<see cref="PumpModeLines"/>): in PumpMode a loop mode and a suspension can overlap. Other exclusive
    /// categories conflict whatever their state.
    /// </summary>
    public static bool LineScoped(string category) =>
        string.Equals(category, nameof(StateSpanCategory.PumpMode), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a span of <paramref name="category"/> that ends at <paramref name="end"/> ends nothing: in a
    /// line-scoped category, one that ends at its own <paramref name="start"/>.
    /// </summary>
    public static bool EndsNothing(string category, DateTime start, DateTime? end) =>
        LineScoped(category) && end == start;

    /// <summary>
    /// Whether an open span of <paramref name="category"/> ends only at a <see cref="LoopSuspensionState.Running"/>
    /// one: a loop suspended for a while during an open-ended suspension is still suspended after it.
    /// </summary>
    public static bool EndsOnlyAtRunning(string category) =>
        string.Equals(category, nameof(StateSpanCategory.LoopSuspension), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a span that starts at <paramref name="laterStart"/> and ends at <paramref name="laterEnd"/>
    /// ends an open span: the later one is of the same category, starts after it, is on its line when the
    /// category is line-scoped, and ends something (<see cref="EndsNothing"/>, <see cref="EndsOnlyAtRunning"/>).
    /// </summary>
    public static bool Follows(
        string openCategory, string? openState, DateTime openStart,
        string laterCategory, string? laterState, DateTime laterStart, DateTime? laterEnd) =>
        string.Equals(laterCategory, openCategory, StringComparison.Ordinal)
        && laterStart > openStart
        && (!LineScoped(openCategory) || PumpModeLines.OnOneLine(laterState, openState))
        && (!EndsOnlyAtRunning(openCategory)
            || string.Equals(laterState, nameof(LoopSuspensionState.Running), StringComparison.OrdinalIgnoreCase))
        && !EndsNothing(laterCategory, laterStart, laterEnd);
}
