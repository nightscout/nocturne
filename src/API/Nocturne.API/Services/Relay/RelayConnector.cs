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
    /// <summary>The longest RFC 8628 interval this instance waits between polls.</summary>
    private static readonly int MaxIntervalSeconds = 60;

    public async Task<RelayStartRefusal> StartAsync(CancellationToken ct)
    {
        var registration = await store.ReadAsync(ct);
        var key = RelayKey.Generate();
        var request = new RelayDeviceAuthorizationRequest
        {
            PublicJwk = key.PublicJwk,
            DisplayName = options.Value.DisplayName ?? baseDomain.Value.BaseDomain,
            Origins = baseDomain.Value.PublicOrigin is { } apex
                ? [apex, $"https://*.{baseDomain.Value.BaseDomain}"]
                : [],
            SoftwareVersion = AppVersion.Current,
            InstanceId = registration.IsConnected && registration.Problem != RelayProblem.KeyRefused
                ? registration.InstanceId
                : null,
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
        var interval = Math.Clamp(authorization.Interval, 1, MaxIntervalSeconds);
        await store.BeginConnectAsync(new RelayPendingConnectState(
            key,
            authorization.DeviceCode,
            authorization.UserCode,
            authorization.VerificationUri,
            authorization.VerificationUriComplete,
            now + TimeSpan.FromSeconds(Math.Max(authorization.ExpiresIn, 1)),
            interval,
            now + TimeSpan.FromSeconds(interval),
            request.InstanceId), ct);
        wakeup.Wake();
        return RelayStartRefusal.None;
    }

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
            await store.ReschedulePollAsync(pending.DeviceCode, pending.IntervalSeconds, now + TimeSpan.FromSeconds(pending.IntervalSeconds), ct);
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
                await store.ReschedulePollAsync(pending.DeviceCode, pending.IntervalSeconds, now + TimeSpan.FromSeconds(pending.IntervalSeconds), ct);
                break;

            case RelayProtocol.Errors.SlowDown:
                // RFC 8628 §3.5: every later poll waits 5 seconds longer.
                var slower = Math.Min(pending.IntervalSeconds + 5, MaxIntervalSeconds);
                await store.ReschedulePollAsync(pending.DeviceCode, slower, now + TimeSpan.FromSeconds(slower), ct);
                break;

            case RelayProtocol.Errors.AccessDenied:
                await store.EndConnectAsync(pending.DeviceCode, RelayProblem.AccessDenied, ct);
                break;

            case RelayProtocol.Errors.ExpiredToken:
                await store.EndConnectAsync(pending.DeviceCode, RelayProblem.ExpiredToken, ct);
                break;

            default:
                logger.LogWarning("The relay answered a connect poll with {Status} {Error}", (int)response.Status, response.Error);
                var wait = response.RetryAfter is { } retry && retry > TimeSpan.Zero
                    ? retry
                    : TimeSpan.FromSeconds(pending.IntervalSeconds);
                await store.ReschedulePollAsync(pending.DeviceCode, pending.IntervalSeconds, now + wait, ct);
                break;
        }
    }

    private async Task CompleteAsync(RelayPendingConnectState pending, RelayTokenResponse approved, CancellationToken ct)
    {
        if (approved.InstanceId is not { Length: > 0 and <= 128 }
            || await entitlements.AcceptAsync(approved.Entitlement, approved.InstanceId, pending.Key, ct) is null)
        {
            logger.LogWarning("The relay approved a connect with an instance id or entitlement token this instance does not accept");
            await store.EndConnectAsync(pending.DeviceCode, RelayProblem.InvalidResponse, ct);
            return;
        }

        if (await store.CompleteConnectAsync(pending.DeviceCode, approved.InstanceId, approved.Entitlement, time.GetUtcNow(), ct))
        {
            logger.LogInformation("Connected to Nocturne Relay as instance {InstanceId}", approved.InstanceId);
            wakeup.Wake();
        }
    }

    public async Task<RelayDisconnectOutcome> DisconnectAsync(CancellationToken ct)
    {
        var registration = await store.ReadAsync(ct);
        if (registration is { InstanceId: null, Pending: null })
            return RelayDisconnectOutcome.NotConnected;

        var outcome = RelayDisconnectOutcome.NotConfirmed;
        if (registration is { IsConnected: true, Key: { } key } && registration.Problem != RelayProblem.KeyRefused)
            outcome = await TellRelayAsync(registration, key, ct);

        await store.DeleteAsync(ct);
        wakeup.Wake();
        return outcome;
    }

    private async Task<RelayDisconnectOutcome> TellRelayAsync(RelayRegistration registration, RelayKey key, CancellationToken ct)
    {
        try
        {
            var entitlement = entitlements.Stored(registration);
            if (entitlement is null || !entitlement.IsCurrent(time.GetUtcNow()))
            {
                await entitlements.RefreshAsync(registration, ct);
                entitlement = entitlements.Stored(await store.ReadAsync(ct));
            }

            if (entitlement is null)
                return RelayDisconnectOutcome.NotConfirmed;

            var response = await client.DisconnectAsync(key, entitlement.Token, ct);
            if (response is { Status: HttpStatusCode.Unauthorized, Error: RelayProtocol.Errors.InvalidToken })
            {
                await entitlements.RefreshAsync(await store.ReadAsync(ct), ct);
                if (entitlements.Stored(await store.ReadAsync(ct)) is { } fresh && fresh.Token != entitlement.Token)
                    response = await client.DisconnectAsync(key, fresh.Token, ct);
            }

            if (response.IsSuccess
                || response is { Status: HttpStatusCode.Unauthorized, Error: RelayProtocol.Errors.UnknownKey })
            {
                return RelayDisconnectOutcome.Confirmed;
            }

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
