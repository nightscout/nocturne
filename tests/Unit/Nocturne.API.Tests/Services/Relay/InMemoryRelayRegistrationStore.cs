using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>
/// <see cref="IRelayRegistrationStore"/> in memory, with the same rules as the stored one: a
/// completed connect swaps in the pending key, writes for a swapped key change nothing, an older
/// token never replaces a newer one, and one holder at a time has the socket lease.
/// <c>RelayRegistrationStorePostgresTests</c> holds the stored one to the same rules.
/// </summary>
internal sealed class InMemoryRelayRegistrationStore : IRelayRegistrationStore
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _unreadable = [];
    private RelayRegistration _registration = RelayRegistration.None;
    private bool _exists;
    private Guid? _holder;
    private DateTimeOffset? _leaseUntil;
    private int _holdFailures;
    private int _saveFailures;

    /// <summary>How often a worker took or renewed the socket lease, or tried to: once in each tick with a registration.</summary>
    public int LeaseRenewals { get; private set; }

    /// <summary>Whether a holder gave the socket lease back.</summary>
    public bool Released { get; private set; }

    private RelaySocketReport _report = RelaySocketReport.Closed;
    private int _sendFailures;
    private DateTimeOffset? _sendFailedAt;
    private string? _relayPlatforms;
    private DateTimeOffset? _outageSince;

    /// <summary>The registration as <see cref="ReadAsync"/> reads it.</summary>
    public RelayRegistration Current
    {
        get
        {
            lock (_lock)
                return Readable(_registration);
        }
    }

    public Task<RelayRegistration> ReadAsync(CancellationToken ct) => Task.FromResult(Current);

    /// <summary>What the summary reads as <see cref="RelayRegistrationSummary.DiscordWithdrawn"/>.</summary>
    public bool DiscordWithdrawn { get; set; }

    public Task<RelayRegistrationSummary> ReadSummaryAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            var r = _registration;
            return Task.FromResult(_exists
                ? new RelayRegistrationSummary(
                    r.InstanceId, r.Key?.Thumbprint, r.EntitlementToken, r.EntitlementFetchedAt, r.Problem, r.ConnectedAt,
                    new RelaySocketRecord(_report, _leaseUntil, _sendFailures, _sendFailedAt), _outageSince)
                {
                    RelayPlatforms = RelayPlatformList.Read(_relayPlatforms),
                    DiscordWithdrawn = DiscordWithdrawn,
                    Origin = r.Origin,
                }
                : RelayRegistrationSummary.None);
        }
    }

    /// <summary>
    /// What the stored one reads once the key ring lost the keys stored so far: the key in use comes
    /// back null and marked, a pending connect is left out, and keys stored later read again.
    /// </summary>
    public void LoseKeyRing()
    {
        lock (_lock)
        {
            if (_registration.Key is { } key)
                _unreadable.Add(key.Thumbprint);
            if (_registration.Pending is { } pending)
                _unreadable.Add(pending.Key.Thumbprint);
        }
    }

    /// <summary>Makes the next <paramref name="times"/> lease renewals throw, as on a database outage.</summary>
    public void FailLeaseRenewals(int times)
    {
        lock (_lock)
            _holdFailures = times;
    }

    /// <summary>Makes the next <paramref name="times"/> saves of an entitlement token throw, as on a database outage.</summary>
    public void FailEntitlementSaves(int times)
    {
        lock (_lock)
            _saveFailures = times;
    }

    private RelayRegistration Readable(RelayRegistration registration)
    {
        var readable = registration;
        if (registration.Key is { } key && _unreadable.Contains(key.Thumbprint))
            readable = readable with { Key = null, Problem = RelayProblem.KeyUnreadable };
        if (registration.Pending is { } pending)
        {
            readable = _unreadable.Contains(pending.Key.Thumbprint)
                ? readable with { Pending = null }
                : readable with { Pending = pending with { ReplacesInstanceId = registration.ReconnectsInstanceId } };
        }

        return readable;
    }

    public Task BeginConnectAsync(RelayPendingConnectState pending, CancellationToken ct)
    {
        lock (_lock)
        {
            _exists = true;
            _registration = _registration with
            {
                Pending = pending,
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

    public Task<bool> CompleteConnectAsync(string deviceCode, string instanceId, string? entitlementToken, DateTimeOffset now, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_registration.Pending is not { } pending || pending.DeviceCode != deviceCode)
                return Task.FromResult(false);

            _registration = new RelayRegistration(
                instanceId, pending.Key, now, null, entitlementToken, entitlementToken is null ? null : now, null)
            {
                Origin = pending.Origin,
            };
            _sendFailures = 0;
            _sendFailedAt = null;
            _relayPlatforms = null;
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

    public Task<bool> SaveEntitlementAsync(string keyThumbprint, RelayEntitlement entitlement, DateTimeOffset now, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_saveFailures > 0)
            {
                _saveFailures--;
                throw new InvalidOperationException("The database cannot be reached.");
            }

            if (_registration.Key?.Thumbprint != keyThumbprint
                || _registration.InstanceId != entitlement.InstanceId
                || RelayEntitlement.IssuedAtOf(_registration.EntitlementToken) is { } storedAt && storedAt > entitlement.IssuedAt)
            {
                return Task.FromResult(false);
            }

            _registration = _registration with { EntitlementToken = entitlement.Token, EntitlementFetchedAt = now };
            return Task.FromResult(true);
        }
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
            _report = RelaySocketReport.Closed;
            _sendFailures = 0;
            _sendFailedAt = null;
            _relayPlatforms = null;
            _outageSince = null;
        }

        return Task.CompletedTask;
    }

    public Task<bool> TryHoldSocketAsync(
        Guid holder, DateTimeOffset now, DateTimeOffset until, RelaySocketReport report, CancellationToken ct)
    {
        lock (_lock)
        {
            LeaseRenewals++;
            if (_holdFailures > 0)
            {
                _holdFailures--;
                throw new InvalidOperationException("The database cannot be reached.");
            }

            if (!_exists || (_holder is { } other && other != holder && _leaseUntil >= now))
                return Task.FromResult(false);

            if (report.Open && (!_report.Open || _report.ChangedAt != report.ChangedAt))
                _sendFailures = 0;
            _holder = holder;
            _leaseUntil = until;
            _report = report;
            return Task.FromResult(true);
        }
    }

    public Task ReleaseSocketAsync(Guid holder, DateTimeOffset now, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_holder == holder)
            {
                Released = true;
                _holder = null;
                _leaseUntil = null;
                _report = _report with { Open = false, ChangedAt = now };
            }
        }

        return Task.CompletedTask;
    }

    public Task RecordSendAsync(bool delivered, DateTimeOffset now, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_exists)
                return Task.CompletedTask;
            if (delivered)
            {
                _sendFailures = 0;
            }
            else
            {
                _sendFailures++;
                _sendFailedAt = now;
            }
        }

        return Task.CompletedTask;
    }

    public Task RecordRelayPlatformsAsync(IReadOnlyCollection<string> platforms, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_exists)
                _relayPlatforms = RelayPlatformList.Write(platforms);
        }

        return Task.CompletedTask;
    }

    public Task<bool> TryBeginOutageAsync(DateTimeOffset now, CancellationToken ct)
    {
        lock (_lock)
        {
            if (!_exists || _outageSince is not null)
                return Task.FromResult(false);
            _outageSince = now;
            return Task.FromResult(true);
        }
    }

    public Task<DateTimeOffset?> TryEndOutageAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            var since = _outageSince;
            _outageSince = null;
            return Task.FromResult(since);
        }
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
