namespace Nocturne.Core.Models;

/// <summary>
///     Tells a cancellation the caller asked for apart from every other failure in a catch filter.
/// </summary>
public static class CallerCancellation
{
    /// <summary>
    ///     A request that ran out of time. An HttpClient timeout surfaces as an
    ///     <see cref="OperationCanceledException"/> while the caller's token is still live; with the
    ///     token cancelled the same exception is a cancellation the caller asked for.
    /// </summary>
    public static bool IsTimeout(Exception ex, CancellationToken cancellationToken) =>
        ex is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    /// <summary>
    ///     Every exception except a cancellation the caller asked for through
    ///     <paramref name="cancellationToken"/>. A timeout surfaces as an
    ///     <see cref="OperationCanceledException"/> with the token live, so it counts. Defects count
    ///     too.
    /// </summary>
    public static bool IsNot(Exception ex, CancellationToken cancellationToken) =>
        ex is not OperationCanceledException || IsTimeout(ex, cancellationToken);
}
