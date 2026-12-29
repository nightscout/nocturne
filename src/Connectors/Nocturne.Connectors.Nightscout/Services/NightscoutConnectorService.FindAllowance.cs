using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     How long one group of finds that Nightscout may have to read a whole collection for can take together. Few
    ///     of the fields but <c>_id</c> are indexed, and which are differs by release, so on a long history they can be
    ///     slow. They must not use up the time the sync has for what follows. A read that is no part of the import
    ///     (<see cref="RecordAapsSettingsAsync"/>) ends after the same time.
    /// </summary>
    private static readonly TimeSpan FindTimeLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     The time such finds of one sync have together. Without a bound for all of them, many groups that each end in
    ///     time could still outlast the sync.
    /// </summary>
    private class FindAllowance
    {
        public TimeSpan Left { get; private set; } = TimeSpan.FromSeconds(30);

        public void Spend(TimeSpan time) => Left -= time;
    }

    /// <summary>Finds that were cut off at <see cref="FindTimeLimit"/>, or at the end of their <see cref="FindAllowance"/>.</summary>
    private sealed class FindsCutOffException(Exception inner)
        : TimeoutException("Nightscout did not answer in the time this read has in a sync.", inner);

    /// <summary>
    ///     Runs <paramref name="finds"/> under a token that ends them after <see cref="FindTimeLimit"/>, or sooner when
    ///     less of <paramref name="allowance"/> is left. The token reaches the HTTP handlers, so a resend and the wait
    ///     before it end with it as well.
    /// </summary>
    /// <exception cref="FindsCutOffException">The time ran out.</exception>
    private async Task<T> FindWithinAsync<T>(
        FindAllowance allowance, Func<CancellationToken, Task<T>> finds, CancellationToken cancellationToken)
    {
        var started = Clock.GetTimestamp();
        using var limit = new CancellationTokenSource(
            allowance.Left < FindTimeLimit ? allowance.Left : FindTimeLimit, Clock);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            return await finds(limited.Token);
        }
        catch (OperationCanceledException ex)
            when (limit.IsCancellationRequested && CallerCancellation.IsTimeout(ex, cancellationToken))
        {
            throw new FindsCutOffException(ex);
        }
        finally
        {
            allowance.Spend(Clock.GetElapsedTime(started));
        }
    }
}
