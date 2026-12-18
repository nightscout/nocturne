using Nocturne.API.Models.Relay;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// An admin's "Check now" on a stopped plan: fetches the entitlement token at once rather than on
/// <see cref="RelayWorker"/>'s schedule, and wakes the worker, which opens the socket from the stored
/// token when it says the plan runs again.
/// </summary>
/// <remarks>
/// The fetch goes to the store, as every fetch does, so it reaches the worker whichever process holds
/// the socket lease. Fetches closer together than <see cref="MinInterval"/> are not made: the answer
/// is read from the token the last one stored, which keeps repeated presses off the relay's limit on
/// signed requests.
/// </remarks>
public sealed class RelayPlanCheck(
    IRelayRegistrationStore store,
    RelayEntitlements entitlements,
    RelayConnectionState connection,
    RelayWakeup wakeup,
    TimeProvider time)
{
    /// <summary>The shortest time between two fetches a check makes.</summary>
    internal static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(15);

    /// <summary>How long a check whose plan runs again waits for this process to open the socket.</summary>
    internal static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTimeOffset _lastFetchAt = DateTimeOffset.MinValue;

    public async Task<RelayPlanCheckOutcome> CheckAsync(CancellationToken ct)
    {
        var registration = await store.ReadAsync(ct);
        if (registration is not { IsConnected: true, InstanceId: not null, Key: not null }
            || registration.Problem is RelayProblem.KeyRefused or RelayProblem.KeyUnreadable)
        {
            return RelayPlanCheckOutcome.NotConnected;
        }

        await _lock.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            if (now - _lastFetchAt >= MinInterval)
            {
                _lastFetchAt = now;
                var (outcome, _) = await entitlements.RefreshAsync(registration, ct);
                if (outcome == RelayRefreshOutcome.KeyRefused)
                    return RelayPlanCheckOutcome.NotConnected;
                if (outcome == RelayRefreshOutcome.Failed)
                    return RelayPlanCheckOutcome.Unreachable;
            }
        }
        finally
        {
            _lock.Release();
        }

        var entitlement = entitlements.Stored(await store.ReadAsync(ct));
        if (entitlement is null || !entitlement.RelayDelivers(time.GetUtcNow()))
            return RelayPlanCheckOutcome.Stopped;

        wakeup.Wake();
        if (!connection.IsHeldElsewhere)
            await connection.WaitOpenAsync(OpenWait, ct);
        return RelayPlanCheckOutcome.Relaying;
    }
}
