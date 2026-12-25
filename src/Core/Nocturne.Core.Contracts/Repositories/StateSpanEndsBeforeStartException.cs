using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Repositories;

/// <summary>
/// An edit of a state span was refused, and nothing was written, because the span it leaves would end before
/// it starts. <see cref="IStateSpanRepository.UpdateStateSpanAsync(string, StateSpan, V4.WriteOrigin, CancellationToken)"/> says when an end the store gave is not a reason.
/// </summary>
public sealed class StateSpanEndsBeforeStartException(DateTime start, DateTime end)
    : Exception($"The {nameof(StateSpan)} would end before it starts.")
{
    public DateTime Start { get; } = start;

    /// <summary>The end the editor sent, or the stored one it left as it read it.</summary>
    public DateTime End { get; } = end;
}
