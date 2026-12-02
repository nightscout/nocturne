using System.Linq.Expressions;

namespace Nocturne.Core.Models;

/// <summary>
/// A line of <see cref="StateSpanCategory.PumpMode"/> states: the states that follow each other, so a span
/// of one ends where the next span of its line starts, whatever its state.
/// </summary>
public enum PumpModeLine
{
    /// <summary>The loop modes, which the pump switches between.</summary>
    Loop,

    /// <summary>
    /// Delivery suspended, alone, since a pump suspends whatever mode its loop is in, so a suspension and a
    /// loop mode overlap.
    /// </summary>
    Suspension,
}

/// <summary>
/// Which <see cref="PumpModeLine"/> a stored pump-mode state is on: <see cref="PumpModeState.Suspended"/> on
/// <see cref="PumpModeLine.Suspension"/>, and every other state, one Nocturne does not know or none, on
/// <see cref="PumpModeLine.Loop"/>. The pump-mode folds and the store's succession both read it, so a span a
/// fold ends and one the store ends follow one rule.
/// </summary>
/// <remarks>
/// The state is read in any case: an upload or an import can store one in a case the folds do not write, and
/// a reader that saw it as suspended while another saw a loop mode would disagree on when the pump resumed.
/// </remarks>
public static class PumpModeLines
{
    private const string Suspended = "suspended";

    private static readonly Expression<Func<string?, bool>> OnSuspension =
        state => state != null && state.ToLower() == Suspended;

    private static readonly Expression<Func<string?, bool>> OnLoop =
        Expression.Lambda<Func<string?, bool>>(Expression.Not(OnSuspension.Body), OnSuspension.Parameters);

    private static readonly Func<string?, bool> Suspends = OnSuspension.Compile();

    /// <summary>The line <paramref name="state"/> is on.</summary>
    public static PumpModeLine Of(string? state) => Suspends(state) ? PumpModeLine.Suspension : PumpModeLine.Loop;

    /// <summary>Whether <paramref name="state"/> and <paramref name="other"/> are on one line.</summary>
    public static bool OnOneLine(string? state, string? other) => Of(state) == Of(other);

    /// <summary>Whether a state is on <paramref name="line"/>, as a query can translate it.</summary>
    public static Expression<Func<string?, bool>> On(PumpModeLine line) =>
        line == PumpModeLine.Suspension ? OnSuspension : OnLoop;
}
