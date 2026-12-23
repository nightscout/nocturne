using Microsoft.Extensions.Logging;
using Nocturne.Core.Models;

namespace Nocturne.Widget.Contracts.Live;

/// <summary>
/// Keeps one hub connected and joined until it is cancelled. Each attempt asks for the session, connects, joins
/// and then waits for the connection to end. A connection that is refused its groups is dropped, not kept.
/// </summary>
internal sealed class LiveHubLoop(
    string name,
    string path,
    ILiveSummarySource source,
    ILiveHubConnectionFactory hubs,
    TimeProvider time,
    ILogger logger)
{
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(5);

    private string? _down;

    public required Action<ILiveHubConnection> Listen { get; init; }

    public required Func<ILiveHubConnection, string, CancellationToken, Task<bool>> Join { get; init; }

    public Action<bool>? JoinedChanged { get; init; }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        try
        {
            while (true)
            {
                var held = await ConnectOnceAsync(cancellationToken);
                failures = held >= LiveRetry.StableAfter ? 1 : failures + 1;
                await Task.Delay(LiveRetry.Wait(failures, Random.Shared.NextDouble()), time, cancellationToken);
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "The {Hub} hub stopped", name);
        }
    }

    /// <summary>Returns how long the hub was joined.</summary>
    private async Task<TimeSpan> ConnectOnceAsync(CancellationToken cancellationToken)
    {
        ILiveHubConnection? connection = null;
        try
        {
            using (var limit = new CancellationTokenSource(AttemptLimit, time))
            using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token))
            {
                var session = await source.GetSessionAsync(attempt.Token).WaitAsync(attempt.Token);
                if (session is null)
                {
                    WentDown("no one is signed in");
                    return TimeSpan.Zero;
                }

                connection = hubs.Create(session.ServerUrl + path, () => TokenForAsync(session, cancellationToken));
                Listen(connection);
                await connection.StartAsync(attempt.Token).WaitAsync(attempt.Token);
                if (!await Join(connection, session.AccessToken, attempt.Token).WaitAsync(attempt.Token))
                {
                    WentDown("the server refused the subscription");
                    return TimeSpan.Zero;
                }
            }

            return await HoldAsync(connection, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            if (cancellationToken.IsCancellationRequested)
                logger.LogDebug(ex, "The {Hub} hub failed while it was stopped", name);
            else
                WentDown("the connection failed", ex);
            return TimeSpan.Zero;
        }
        finally
        {
            if (connection is not null)
                await CloseAsync(connection);
        }
    }

    private async Task<TimeSpan> HoldAsync(ILiveHubConnection connection, CancellationToken cancellationToken)
    {
        if (_down is null)
            logger.LogInformation("The {Hub} hub is joined", name);
        else
            logger.LogWarning("The {Hub} hub is joined again", name);
        _down = null;

        var joinedAt = time.GetTimestamp();
        JoinedChanged?.Invoke(true);
        try
        {
            var error = await connection.Closed.WaitAsync(cancellationToken);
            WentDown("the connection ended", error);
        }
        finally
        {
            JoinedChanged?.Invoke(false);
        }

        return time.GetElapsedTime(joinedAt);
    }

    /// <summary>
    /// The token for a request SignalR makes within a connection. After a sign-in to another server it is
    /// null, so that the new server's token does not go to the old one.
    /// </summary>
    private async Task<string?> TokenForAsync(LiveSession session, CancellationToken cancellationToken)
    {
        var now = await source.GetSessionAsync(cancellationToken);
        return now is not null && now.ServerUrl == session.ServerUrl ? now.AccessToken : null;
    }

    private void WentDown(string reason, Exception? error = null)
    {
        var level = _down == reason ? LogLevel.Debug : LogLevel.Warning;
        _down = reason;
        logger.Log(level, error, "The {Hub} hub is not joined and will try again: {Reason}", name, reason);
    }

    private async Task CloseAsync(ILiveHubConnection connection)
    {
        try
        {
            await connection.DisposeAsync().AsTask().WaitAsync(CloseLimit, time);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogDebug(ex, "A {Hub} hub connection did not close cleanly", name);
        }
    }
}
