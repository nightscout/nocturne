using System.Net;
using Microsoft.Extensions.Options;
using Nocturne.API.Models.Relay;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Platform;

namespace Nocturne.API.Services.Relay;

/// <summary>Why a connect could not start.</summary>
public enum RelayStartRefusal
{
    None,
    Unreachable,
    RateLimited,
    Refused,

    /// <summary>This server has no base domain, so it has no origin to register.</summary>
    NoPublicOrigin,
}

/// <summary>What a disconnect came to. The registration is forgotten here whatever the relay said.</summary>
public enum RelayDisconnectOutcome
{
    /// <summary>The relay deleted the key.</summary>
    Confirmed,

    /// <summary>The relay did not confirm; the admin should also remove the instance in their Nocturne account.</summary>
    NotConfirmed,

    NotConnected,
}

/// <summary>
/// Connecting this instance to the relay (RFC 8628 device code), polling for approval, and
/// disconnecting it.
/// </summary>
/// <remarks>
/// A connect makes a new key first and proves it on every call; the relay binds the code to that
/// key, so the code is useless without it. A connect while connected is a reconnect: it names the
/// registration, which keeps its links, and the old key stays in use until the new one is approved.
/// A registration whose key the relay refused connects as new, as the relay has removed it.
/// </remarks>
public class RelayConnector(
    IRelayRegistrationStore store,
    RelayClient client,
    RelayEntitlements entitlements,
    RelayWakeup wakeup,
    IOptions<RelayOptions> options,
    IOptions<BaseDomainOptions> baseDomain,
    TimeProvider time,
    ILogger<RelayConnector> logger)
{
    /// <summary>
    /// How long after the interval a poll is sent. The relay measures the interval between the
    /// arrivals of two polls, and network jitter alone must not make one arrive early.
    /// </summary>
    internal static readonly TimeSpan PollMargin = TimeSpan.FromSeconds(1);

    public async Task<RelayStartRefusal> StartAsync(CancellationToken ct)
    {
        if (OriginsOf(baseDomain.Value) is not { } origins)
            return RelayStartRefusal.NoPublicOrigin;

        var registration = await store.ReadAsync(ct);
        var key = RelayKey.Generate();
        var request = new RelayDeviceAuthorizationRequest
        {
            PublicJwk = key.PublicJwk,
            DisplayName = string.IsNullOrWhiteSpace(options.Value.DisplayName) ? baseDomain.Value.BaseDomain : options.Value.DisplayName,
            Origins = origins,
            SoftwareVersion = AppVersion.Current,
            InstanceId = registration.ReconnectsInstanceId,
        };

        RelayResponse<RelayDeviceAuthorization> response;
        try
        {
            response = await client.StartDeviceAuthorizationAsync(key, request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not reach the relay to start a connect");
            return RelayStartRefusal.Unreachable;
        }

        if (response.Value is not { DeviceCode.Length: > 0, UserCode.Length: > 0, VerificationUri.Length: > 0 } authorization)
        {
            logger.LogWarning("The relay refused a connect: {Status} {Error}", (int)response.Status, response.Error);
            return response.Status == HttpStatusCode.TooManyRequests ? RelayStartRefusal.RateLimited : RelayStartRefusal.Refused;
        }

        var now = time.GetUtcNow();
        var interval = Math.Max(authorization.Interval, 1);
        await store.BeginConnectAsync(new RelayPendingConnectState(
            key,
            authorization.DeviceCode,
            authorization.UserCode,
            authorization.VerificationUri,
            authorization.VerificationUriComplete,
            now + TimeSpan.FromSeconds(Math.Max(authorization.ExpiresIn, 1)),
            interval,
            NextPoll(now, interval),
            request.InstanceId)
        {
            Origin = origins[0],
        }, ct);
        wakeup.Wake();
        return RelayStartRefusal.None;
    }

    /// <summary>
    /// The apex and every subdomain of it, as the relay registers them; the apex alone when the base
    /// domain is an address, which has no subdomains. Null without a base domain.
    /// </summary>
    internal static string[]? OriginsOf(BaseDomainOptions baseDomain)
    {
        if (baseDomain.PublicOrigin is not { } apex
            || baseDomain.TenantOrigin("*") is not { } everySubdomain
            || baseDomain.SplitHostPort().Host is not { } host)
            return null;

        return IPAddress.TryParse(host.Trim('[', ']'), out _)
            ? [apex]
            : [apex, everySubdomain];
    }

    private static DateTimeOffset NextPoll(DateTimeOffset now, int intervalSeconds) =>
        now + TimeSpan.FromSeconds(intervalSeconds) + PollMargin;

    public async Task CancelAsync(CancellationToken ct)
    {
        if ((await store.ReadAsync(ct)).Pending is { } pending)
            await store.EndConnectAsync(pending.DeviceCode, null, ct);
    }

    /// <summary>Asks the relay once whether <paramref name="pending"/> was approved, and acts on the answer.</summary>
    public async Task PollAsync(RelayPendingConnectState pending, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        if (now >= pending.ExpiresAt)
        {
            await store.EndConnectAsync(pending.DeviceCode, RelayProblem.ExpiredToken, ct);
            return;
        }

        RelayResponse<RelayTokenResponse> response;
        try
        {
            response = await client.PollTokenAsync(pending.Key, pending.DeviceCode, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not reach the relay to poll a connect");
            await store.ReschedulePollAsync(pending.DeviceCode, pending.IntervalSeconds, NextPoll(now, pending.IntervalSeconds), ct);
            return;
        }

        if (response.Value is { } approved)
        {
            await CompleteAsync(pending, approved, ct);
            return;
        }

        switch (response.Error)
        {
            case RelayProtocol.Errors.AuthorizationPending:
                await store.ReschedulePollAsync(pending.DeviceCode, pending.IntervalSeconds, NextPoll(now, pending.IntervalSeconds), ct);
                break;

            case RelayProtocol.Errors.SlowDown:
                // RFC 8628 §3.5: every later poll waits 5 seconds longer. The relay raises its own
                // interval the same way and without a limit, so neither is this one capped.
                var slower = pending.IntervalSeconds + 5;
                await store.ReschedulePollAsync(pending.DeviceCode, slower, NextPoll(now, slower), ct);
                break;

            case RelayProtocol.Errors.AccessDenied:
                await store.EndConnectAsync(pending.DeviceCode, RelayProblem.AccessDenied, ct);
                break;

            case RelayProtocol.Errors.ExpiredToken:
                await store.EndConnectAsync(pending.DeviceCode, RelayProblem.ExpiredToken, ct);
                break;

            default:
                logger.LogWarning("The relay answered a connect poll with {Status} {Error}", (int)response.Status, response.Error);
                var next = response.RetryAfter is { } retry && retry > TimeSpan.Zero
                    ? now + retry
                    : NextPoll(now, pending.IntervalSeconds);
                await store.ReschedulePollAsync(pending.DeviceCode, pending.IntervalSeconds, next, ct);
                break;
        }
    }

    /// <remarks>
    /// The relay has spent the code by now and created the instance or swapped its key, so the old
    /// key no longer works and a second poll is answered <c>expired_token</c>. The new key is kept
    /// whatever the token: one that does not pass the checks (signed by a key not fetched yet, say)
    /// is left out, and the worker fetches a fresh one.
    /// </remarks>
    private async Task CompleteAsync(RelayPendingConnectState pending, RelayTokenResponse approved, CancellationToken ct)
    {
        if (approved.InstanceId is not { Length: > 0 and <= 128 })
        {
            logger.LogWarning("The relay approved a connect without an instance id this instance accepts");
            await store.EndConnectAsync(pending.DeviceCode, RelayProblem.InvalidResponse, ct);
            return;
        }

        var entitlement = await entitlements.AcceptAsync(approved.Entitlement, approved.InstanceId, pending.Key, ct);
        if (entitlement is null)
            logger.LogWarning("The relay approved a connect with an entitlement token that did not pass the checks; a fresh one is fetched");

        if (await store.CompleteConnectAsync(pending.DeviceCode, approved.InstanceId, entitlement?.Token, time.GetUtcNow(), ct))
        {
            logger.LogInformation("Connected to Nocturne Relay as instance {InstanceId}", approved.InstanceId);
            wakeup.Wake();
        }
    }

    /// <remarks>
    /// The relay is told only while the key reads and the relay has not refused it. A key the key
    /// ring lost cannot sign the request, so the admin removes the server in their Nocturne account.
    /// </remarks>
    public async Task<RelayDisconnectOutcome> DisconnectAsync(CancellationToken ct)
    {
        var registration = await store.ReadAsync(ct);
        if (registration is { InstanceId: null, Pending: null })
        {
            await store.DeleteAsync(ct);
            wakeup.Wake();
            return RelayDisconnectOutcome.NotConnected;
        }

        var outcome = RelayDisconnectOutcome.NotConfirmed;
        if (registration is { IsConnected: true, Key: { } key } && registration.Problem != RelayProblem.KeyRefused)
            outcome = await TellRelayAsync(registration, key, ct);

        await store.DeleteAsync(ct);
        wakeup.Wake();
        return outcome;
    }

    /// <summary>
    /// Sends the signed delete. The relay checks the proof and the key it holds, not the token, so a
    /// server whose plan ended or whose token expired can still let go. The token goes along while
    /// it is current, as on every request after connect.
    /// </summary>
    /// <remarks>
    /// <c>unknown_key</c> does not confirm it: the relay holds no instance under this key, but may
    /// hold this one under another (a reconnect approved and not collected yet).
    /// </remarks>
    private async Task<RelayDisconnectOutcome> TellRelayAsync(RelayRegistration registration, RelayKey key, CancellationToken ct)
    {
        var token = entitlements.Stored(registration) is { } entitlement && entitlement.IsCurrent(time.GetUtcNow())
            ? entitlement.Token
            : null;
        try
        {
            var response = await client.DisconnectAsync(key, token, ct);
            if (response.IsSuccess)
                return RelayDisconnectOutcome.Confirmed;

            logger.LogWarning("The relay did not confirm the disconnect: {Status} {Error}", (int)response.Status, response.Error);
            return RelayDisconnectOutcome.NotConfirmed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not reach the relay to disconnect");
            return RelayDisconnectOutcome.NotConfirmed;
        }
    }
}

/// <summary>Wakes <see cref="RelayWorker"/> when the registration changed in this process.</summary>
public sealed class RelayWakeup
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Wake()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }

    public async Task WaitAsync(TimeSpan timeout, TimeProvider time, CancellationToken ct)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(timeout, time, timer.Token);
        var signalled = _signal.WaitAsync(timer.Token);
        await Task.WhenAny(delay, signalled);
        await timer.CancelAsync();
        try
        {
            await Task.WhenAll(delay, signalled);
        }
        catch (OperationCanceledException)
        {
        }

        ct.ThrowIfCancellationRequested();
    }
}
