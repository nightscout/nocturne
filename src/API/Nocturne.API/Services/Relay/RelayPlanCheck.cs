using Nocturne.API.Models.Relay;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// An admin's "Check now" on a stopped plan: fetches the entitlement token at once rather than on
/// <see cref="RelayWorker"/>'s schedule, and wakes the worker, which opens the socket from the stored
/// token when it says the plan runs again.
/// </summary>
/// <remarks>
/// <para>
/// The fetch goes to the store, as every fetch does, so it reaches the worker whichever process holds
/// the socket lease, and moves the worker's next fetch after a lapse.
/// </para>
/// <para>
/// The relay allows 60 signed requests in 15 minutes from one address, and the socket handshake
/// spends from the same allowance, so a check fetches only when no token was stored in the last
/// <see cref="MinInterval"/> (by any process) and this process made no fetch of its own in it, nor
/// inside a <c>Retry-After</c> the relay sent. That holds checks to 15 in 15 minutes at most, about as
/// many as the worker's own after a lapse, and leaves the rest to handshakes. A check that does not
/// fetch answers from the token stored, or with the outcome of this process's last fetch when that
/// failed.
/// </para>
/// </remarks>
public sealed class RelayPlanCheck(
    IRelayRegistrationStore store,
    RelayEntitlements entitlements,
    RelayConnectionState connection,
    RelayWakeup wakeup,
    TimeProvider time)
{
    /// <summary>The shortest time between a stored token, or this process's last fetch, and a check's fetch.</summary>
    internal static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);

    /// <summary>How long a check whose plan runs again waits for this process to open the socket.</summary>
    internal static readonly TimeSpan OpenWait = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTimeOffset _nextFetchAt = DateTimeOffset.MinValue;
    private RelayPlanCheckOutcome? _lastFailure;

    public async Task<RelayPlanCheckOutcome> CheckAsync(CancellationToken ct)
    {
        var registration = await store.ReadAsync(ct);
        if (!IsConnected(registration))
            return RelayPlanCheckOutcome.NotConnected;

        RelayPlanCheckOutcome? failure = null;
        await _lock.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            var storedRecently = registration.EntitlementFetchedAt is { } fetchedAt && now - fetchedAt < MinInterval;
            if (now < _nextFetchAt)
            {
                failure = _lastFailure;
            }
            else if (!storedRecently)
            {
                var (outcome, retryAfter) = await entitlements.RefreshAsync(registration, ct);
                _nextFetchAt = now + (retryAfter is { } r && r > MinInterval ? r : MinInterval);
                _lastFailure = outcome switch
                {
                    RelayRefreshOutcome.KeyRefused => RelayPlanCheckOutcome.NotConnected,
                    RelayRefreshOutcome.Failed => RelayPlanCheckOutcome.Unreachable,
                    _ => null,
                };
                failure = _lastFailure;
            }
        }
        finally
        {
            _lock.Release();
        }

        registration = await store.ReadAsync(ct);
        var entitlement = entitlements.Stored(registration);
        var checkedAt = time.GetUtcNow();
        if (IsConnected(registration) && entitlement is not null && entitlement.RelayDelivers(checkedAt))
        {
            wakeup.Wake();
            if (!connection.IsHeldElsewhere)
                await connection.WaitOpenAsync(OpenWait, ct);
            return RelayPlanCheckOutcome.Relaying;
        }

        if (!IsConnected(registration))
            return RelayPlanCheckOutcome.NotConnected;
        if (failure is { } failed)
            return failed;

        // Only a current token says the plan is stopped; with an expired one or none, the relay did not answer.
        return entitlement is not null && entitlement.IsCurrent(checkedAt)
            ? RelayPlanCheckOutcome.Stopped
            : RelayPlanCheckOutcome.Unreachable;
    }

    private static bool IsConnected(RelayRegistration registration) =>
        registration is { IsConnected: true, InstanceId: not null, Key: not null }
        && registration.Problem is not (RelayProblem.KeyRefused or RelayProblem.KeyUnreadable);
}
