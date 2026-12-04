using System.Linq.Expressions;

namespace Nocturne.Core.Models;

/// <summary>
/// Which <see cref="TemporaryTargetState"/> a stored <see cref="StateSpanCategory.TemporaryTarget"/> state
/// names. Every reader that decides from one reads it here.
/// </summary>
/// <remarks>
/// The state is read in any case: the state-span writes store a state in the case they were given, and a
/// reader that saw <c>cancelled</c> as a live target while another saw it as cancelled would draw and
/// serve a target the person had ended.
/// </remarks>
public static class TemporaryTargetStates
{
    private const string Cancelled = "cancelled";

    private static readonly Expression<Func<string?, bool>> CancelledState =
        state => state != null && state.ToLower() == Cancelled;

    private static readonly Func<string?, bool> Cancels = CancelledState.Compile();

    /// <summary>The member <paramref name="state"/> names in any case, or null.</summary>
    public static TemporaryTargetState? Of(string? state) =>
        EnumNames.TryParseDefined<TemporaryTargetState>(state, out var named) ? named : null;

    /// <summary>Whether <paramref name="state"/> names <see cref="TemporaryTargetState.Cancelled"/>.</summary>
    public static bool IsCancelled(string? state) => Cancels(state);

    /// <summary>Whether a state is <see cref="TemporaryTargetState.Cancelled"/>, as a query can translate it.</summary>
    public static Expression<Func<string?, bool>> IsCancelledExpression => CancelledState;
}
