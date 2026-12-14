using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// <see cref="IRelayRegistrationStore"/> in memory, with the same rules as the stored one: a
/// completed connect swaps in the pending key, writes for a swapped key change nothing, and one
/// holder at a time has the socket lease. <c>RelayRegistrationStorePostgresTests</c> holds the
/// stored one to the same rules.
/// </summary>
internal sealed class InMemoryRelayRegistrationStore : IRelayRegistrationStore
{
    private readonly object _lock = new();
    private RelayRegistration _registration = RelayRegistration.None;
    private bool _exists;
    private Guid? _holder;
    private DateTimeOffset? _leaseUntil;

    public RelayRegistration Current
    {
        get
        {
            lock (_lock)
                return _registration;
        }
    }

    public Task<RelayRegistration> ReadAsync(CancellationToken ct) => Task.FromResult(Current);

    public Task BeginConnectAsync(RelayPendingConnectState pending, CancellationToken ct)
    {
        lock (_lock)
        {
            _exists = true;
            _registration = _registration with
            {
                Pending = pending with { ReplacesInstanceId = _registration.Key is null ? null : _registration.InstanceId },
                Problem = _registration.Problem == RelayProblem.KeyRefused ? RelayProblem.KeyRefused : null,
            };
        }

        return Task.CompletedTask;
    }

    public Task ReschedulePollAsync(string deviceCode, int intervalSeconds, DateTimeOffset nextPollAt, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_registration.Pending?.DeviceCode == deviceCode)
                _registration = _registration with
                {
                    Pending = _registration.Pending with { IntervalSeconds = intervalSeconds, NextPollAt = nextPollAt },
                };
        }

        return Task.CompletedTask;
    }

    public Task<bool> CompleteConnectAsync(string deviceCode, string instanceId, string entitlementToken, DateTimeOffset now, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_registration.Pending is not { } pending || pending.DeviceCode != deviceCode)
                return Task.FromResult(false);

            _registration = new RelayRegistration(instanceId, pending.Key, now, null, entitlementToken, now, null);
            return Task.FromResult(true);
        }
    }

    public Task EndConnectAsync(string deviceCode, RelayProblem? problem, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_registration.Pending?.DeviceCode == deviceCode)
                _registration = _registration with { Pending = null, Problem = problem ?? _registration.Problem };
        }

        return Task.CompletedTask;
    }

    public Task SaveEntitlementAsync(string keyThumbprint, RelayEntitlement entitlement, DateTimeOffset now, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_registration.Key?.Thumbprint == keyThumbprint && _registration.InstanceId == entitlement.InstanceId)
                _registration = _registration with { EntitlementToken = entitlement.Token, EntitlementFetchedAt = now };
        }

        return Task.CompletedTask;
    }

    public Task MarkKeyRefusedAsync(string keyThumbprint, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_registration.Key?.Thumbprint == keyThumbprint)
                _registration = _registration with { Problem = RelayProblem.KeyRefused };
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            _registration = RelayRegistration.None;
            _exists = false;
            _holder = null;
            _leaseUntil = null;
        }

        return Task.CompletedTask;
    }

    public Task<bool> TryHoldSocketAsync(Guid holder, DateTimeOffset now, DateTimeOffset until, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_exists || (_holder is { } other && other != holder && _leaseUntil >= now))
                return Task.FromResult(false);

            _holder = holder;
            _leaseUntil = until;
            return Task.FromResult(true);
        }
    }

    public Task ReleaseSocketAsync(Guid holder, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_holder == holder)
            {
                _holder = null;
                _leaseUntil = null;
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>Gives the lease to another process until <paramref name="until"/>.</summary>
    public void HeldElsewhere(DateTimeOffset until)
    {
        lock (_lock)
        {
            _holder = Guid.NewGuid();
            _leaseUntil = until;
        }
    }
}
