using System.Text.Json;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// One run of a stored cursor reset. It resets the connectors that have not finished, one after
/// another, and stores the record before and after each.
/// </summary>
/// <remarks>
/// <para>
/// A finished connector is not reset again. One a run stopped part way through is reset from its start,
/// which clears and fetches the same again (<c>BaseConnectorService.ResetClears</c>); records match on
/// their idempotency keys, so none is stored twice.
/// </para>
/// <para>
/// A run that is stopped puts its connector back to pending. A connector found running at the start
/// therefore belongs to a run that could not store how it ended: its process died, or the store failed.
/// After <see cref="MaxInterruptions"/> of those in a row the reset ends, since a connector that brings
/// the process down, or a result that cannot be stored, would do so for ever.
/// </para>
/// <para>
/// The host's stop ends a run as soon as it is announced, not when the job scheduler is stopped: open
/// requests are waited for in between, and can leave no time to store the connector.
/// </para>
/// </remarks>
internal sealed class ConnectorResetRun(
    ConnectorResetJobRecord record, IConnectorResetJobRepository records, TimeProvider time, ILogger logger,
    CancellationToken hostStopping)
{
    /// <summary>How often a run reads its record, which is how it learns of a cancel made in another process.</summary>
    internal static readonly TimeSpan CancelPoll = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a reset waits for its next run when this one left it live: until a connector another sync
    /// held is free, or until this process, which would claim it again, is gone.
    /// </summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    internal const int MaxInterruptions = 3;

    private const string FailedCode = "connector_reset_failed";

    private const string JobFailedCode = "connector_reset_job_failed";

    /// <summary>Cancelled once the record has ended.</summary>
    private readonly CancellationTokenSource _ended = new();

    private ConnectorResetJobRecord _record = record;
    private List<ConnectorResetConnectorProgress> _connectors = [];

    /// <summary>Set while a write is in flight, and left set by one that threw.</summary>
    private bool _storing;

    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    internal static bool IsLive(ConnectorResetJobRecord record) =>
        ConnectorResetJobStates.LiveNames.Contains(record.State);

    internal static List<ConnectorResetConnectorProgress> ConnectorsOf(ConnectorResetJobRecord record) =>
        record.ConnectorsJson is null
            ? []
            : JsonSerializer.Deserialize<List<ConnectorResetConnectorProgress>>(record.ConnectorsJson) ?? [];

    /// <summary>Stops the run, whose record the caller has ended.</summary>
    public Task CancelAsync() => _ended.CancelAsync();

    /// <summary>Runs the reset from its record.</summary>
    /// <returns>When to run the reset again, or null when it has ended.</returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> stopped the run; the reset is still live. The host's stop alone does not throw,
    /// since the job scheduler would record a failed attempt.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The record was written by another holder. This run stored nothing after that, and the next one
    /// goes on from the record.
    /// </exception>
    public async Task<DateTimeOffset?> ExecuteAsync(IConnectorCursorResetService engine, CancellationToken ct)
    {
        using var running = CancellationTokenSource.CreateLinkedTokenSource(ct, hostStopping, _ended.Token);
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(running.Token);
        var watching = WatchAsync(watch.Token);
        try
        {
            return await ResetConnectorsAsync(engine, running.Token);
        }
        catch (Exception ex) when (_ended.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Connector cursor reset job {JobId} stopped because its record has ended", _record.Id);
            return null;
        }
        catch (Exception ex) when (ct.IsCancellationRequested || (hostStopping.IsCancellationRequested && !_storing))
        {
            logger.LogDebug(ex, "Connector cursor reset job {JobId} stopped before its end", _record.Id);
            var live = await PutBackAsync();
            if (ct.IsCancellationRequested)
                throw;
            return live ? time.GetUtcNow() + RetryDelay : null;
        }
        catch (Exception ex) when (!_storing)
        {
            logger.LogError(ex, "Connector cursor reset job {JobId} failed", _record.Id);
            await EndAsync(ConnectorResetJobState.Failed, JobFailedCode);
            return null;
        }
        finally
        {
            await watch.CancelAsync();
            await watching;
        }
    }

    private async Task<DateTimeOffset?> ResetConnectorsAsync(IConnectorCursorResetService engine, CancellationToken ct)
    {
        _connectors = ConnectorsOf(_record);
        if (Requeue())
        {
            _record = _record with { Interruptions = _record.Interruptions + 1 };
            if (_record.Interruptions >= MaxInterruptions)
            {
                logger.LogError(
                    "Connector cursor reset job {JobId} was cut off {Count} times in a row before it could store its connector; giving it up",
                    _record.Id, _record.Interruptions);
                await EndAsync(ConnectorResetJobState.Interrupted, ConnectorResetJobStates.InterruptedMessage);
                return null;
            }
        }

        _record = _record with
        {
            State = nameof(ConnectorResetJobState.Running),
            StartedAt = _record.StartedAt ?? UtcNow,
        };
        await StoreAsync();

        var request = JsonSerializer.Deserialize<ConnectorResetRequest>(_record.RequestJson!, ConnectorResetRequest.Json)
            ?? throw new JsonException("The stored reset request is empty.");

        for (var i = 0; i < _connectors.Count; i++)
        {
            if (_connectors[i].State != ConnectorResetConnectorState.Pending)
                continue;

            ct.ThrowIfCancellationRequested();
            var name = _connectors[i].ConnectorName;
            _connectors[i] = _connectors[i] with { State = ConnectorResetConnectorState.Running };
            await StoreAsync();

            var result = await engine.ResetConnectorAsync(name, request.From, request.DataTypes, ct);

            // A stop can surface as a failure of the connector, which would then not be reset again.
            if (!result.Success)
                ct.ThrowIfCancellationRequested();

            if (result.AlreadyRunning)
            {
                _connectors[i] = new ConnectorResetConnectorProgress { ConnectorName = name };
            }
            else
            {
                _connectors[i] = new ConnectorResetConnectorProgress
                {
                    ConnectorName = name,
                    State = result.Success ? ConnectorResetConnectorState.Succeeded : ConnectorResetConnectorState.Failed,
                    Reason = result.Reason,
                    FailedRead = result.FailedRead,
                    Result = result,
                };
                _record = _record with { Interruptions = 0 };
            }

            await StoreAsync();
        }

        if (_connectors.Any(c => c.State == ConnectorResetConnectorState.Pending))
            return time.GetUtcNow() + RetryDelay;

        if (_connectors.Any(c => c.State == ConnectorResetConnectorState.Failed))
            await EndAsync(ConnectorResetJobState.Failed, FailedCode);
        else
            await EndAsync(ConnectorResetJobState.Completed, null);
        return null;
    }

    /// <summary>Puts a connector left running back to pending.</summary>
    /// <returns>Whether there was one.</returns>
    private bool Requeue()
    {
        var index = _connectors.FindIndex(c => c.State == ConnectorResetConnectorState.Running);
        if (index < 0)
            return false;

        _connectors[index] = _connectors[index] with { State = ConnectorResetConnectorState.Pending };
        return true;
    }

    /// <summary>Stores the connector the run was stopped in as pending.</summary>
    /// <returns>Whether the reset is still live.</returns>
    private async Task<bool> PutBackAsync()
    {
        try
        {
            if (Requeue())
                await StoreAsync();
            return true;
        }
        catch (OperationCanceledException) when (_ended.IsCancellationRequested)
        {
            return false;
        }
    }

    private Task EndAsync(ConnectorResetJobState state, string? errorMessage)
    {
        _record = _record with { State = state.ToString(), ErrorMessage = errorMessage, CompletedAt = UtcNow };
        return StoreAsync();
    }

    /// <summary>
    /// Stores the record. It takes no token: a connector that finished as the run was stopped is
    /// recorded as finished.
    /// </summary>
    /// <exception cref="OperationCanceledException">The record has ended.</exception>
    /// <exception cref="InvalidOperationException">Another holder has written the record.</exception>
    private async Task StoreAsync()
    {
        _storing = true;
        _record = _record with
        {
            CompletedConnectors = _connectors.Count(c =>
                c.State is ConnectorResetConnectorState.Succeeded or ConnectorResetConnectorState.Failed),
            ConnectorsJson = JsonSerializer.Serialize(_connectors),
        };

        if (!await records.AdvanceAsync(_record, CancellationToken.None))
        {
            if (await records.FindAsync(_record.Id, CancellationToken.None) is { } stored && IsLive(stored))
            {
                throw new InvalidOperationException(
                    $"Connector cursor reset job {_record.Id} was written to by another holder; it goes on from its record.");
            }

            await _ended.CancelAsync();
            _ended.Token.ThrowIfCancellationRequested();
        }

        _record = _record with { Revision = _record.Revision + 1 };
        _storing = false;
    }

    /// <summary>Stops the run once its record is found ended, until <paramref name="ct"/>.</summary>
    private async Task WatchAsync(CancellationToken ct)
    {
        var jobId = _record.Id;
        using var timer = new PeriodicTimer(CancelPoll, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    if (await records.FindAsync(jobId, ct) is { } stored && IsLive(stored))
                        continue;

                    await _ended.CancelAsync();
                    return;
                }
                catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
                {
                    logger.LogWarning(
                        ex, "Could not read whether connector cursor reset job {JobId} was cancelled; reading again", jobId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
