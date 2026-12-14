using System.Net;
using Microsoft.Extensions.Options;

namespace Nocturne.API.Services.Relay;

/// <summary>What a fetch of the entitlement token came to.</summary>
public enum RelayRefreshOutcome
{
    Refreshed,

    /// <summary>The relay does not hold this key any more. The registration is marked, and nothing reconnects until an admin connects again.</summary>
    KeyRefused,

    /// <summary>No valid token came back. The last valid one is kept and acted on until it expires.</summary>
    Failed,
}

/// <summary>
/// Checks the entitlement tokens the relay signs (<see cref="RelayEntitlement"/>), keeps the
/// relay's signing keys, and fetches a fresh token for the registration.
/// </summary>
public class RelayEntitlements(
    IRelayRegistrationStore store,
    RelayClient client,
    IOptions<RelayOptions> options,
    TimeProvider time,
    ILogger<RelayEntitlements> logger)
{
    /// <summary>How long after a fetch of the relay's keys an unknown <c>kid</c> may fetch them again.</summary>
    private static readonly TimeSpan KeySetRefetch = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private IReadOnlyDictionary<string, RelayPublicJwk> _keys = new Dictionary<string, RelayPublicJwk>();
    private DateTimeOffset _keysFetchedAt = DateTimeOffset.MinValue;

    /// <summary>The stored token of <paramref name="registration"/>, expired or not; null when it has none.</summary>
    public RelayEntitlement? Stored(RelayRegistration registration) =>
        registration is { InstanceId: { } instanceId, Key: { } key }
        && RelayEntitlement.TryReadStored(registration.EntitlementToken, options.Value.ExpectedIssuer, instanceId, key.Thumbprint, out var entitlement)
            ? entitlement
            : null;

    /// <summary>The stored token as the instance acts on it now.</summary>
    public async Task<RelayEntitlement?> CurrentAsync(CancellationToken ct) => Stored(await store.ReadAsync(ct));

    /// <summary>
    /// Checks <paramref name="token"/> for <paramref name="instanceId"/> and <paramref name="key"/>,
    /// fetching the relay's keys again once when it names one this instance has not seen.
    /// </summary>
    public async Task<RelayEntitlement?> AcceptAsync(string? token, string instanceId, RelayKey key, CancellationToken ct)
    {
        var issuer = options.Value.ExpectedIssuer;
        if (RelayEntitlement.TryAccept(token, _keys, issuer, instanceId, key.Thumbprint, time.GetUtcNow(), out var entitlement, out var refusal))
            return entitlement;

        if (refusal != RelayEntitlement.Refusal.UnknownSigningKey || !await RefetchKeysAsync(ct))
        {
            logger.LogWarning("Refused an entitlement token from the relay ({Refusal})", refusal);
            return null;
        }

        if (RelayEntitlement.TryAccept(token, _keys, issuer, instanceId, key.Thumbprint, time.GetUtcNow(), out entitlement, out refusal))
            return entitlement;

        logger.LogWarning("Refused an entitlement token from the relay ({Refusal})", refusal);
        return null;
    }

    /// <summary>Checks a token the relay pushed and stores it when it is newer than the stored one.</summary>
    public async Task<RelayEntitlement?> AcceptPushedAsync(RelayRegistration registration, string? token, CancellationToken ct)
    {
        if (registration is not { InstanceId: { } instanceId, Key: { } key })
            return null;

        var entitlement = await AcceptAsync(token, instanceId, key, ct);
        if (entitlement is null)
            return null;

        if (Stored(registration) is { } stored && stored.IssuedAt > entitlement.IssuedAt)
            return stored;

        await store.SaveEntitlementAsync(key.Thumbprint, entitlement, time.GetUtcNow(), ct);
        return entitlement;
    }

    /// <summary>Fetches a fresh token for <paramref name="registration"/> and stores it.</summary>
    /// <returns>The outcome, and the relay's <c>Retry-After</c> when it asked for one.</returns>
    public async Task<(RelayRefreshOutcome Outcome, TimeSpan? RetryAfter)> RefreshAsync(
        RelayRegistration registration, CancellationToken ct)
    {
        if (registration is not { InstanceId: not null, Key: { } key })
            return (RelayRefreshOutcome.Failed, null);

        RelayResponse<RelayEntitlementResponse> response;
        try
        {
            response = await client.GetEntitlementAsync(key, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not reach the relay for the entitlement token");
            return (RelayRefreshOutcome.Failed, null);
        }

        if (response is { Status: HttpStatusCode.Unauthorized, Error: RelayProtocol.Errors.UnknownKey })
        {
            logger.LogWarning("The relay no longer holds this instance's key");
            await store.MarkKeyRefusedAsync(key.Thumbprint, ct);
            return (RelayRefreshOutcome.KeyRefused, null);
        }

        if (response.Value is not { } value)
        {
            logger.LogWarning("The relay refused the entitlement fetch: {Status} {Error}", (int)response.Status, response.Error);
            return (RelayRefreshOutcome.Failed, response.RetryAfter);
        }

        return await AcceptPushedAsync(registration, value.Entitlement, ct) is null
            ? (RelayRefreshOutcome.Failed, null)
            : (RelayRefreshOutcome.Refreshed, null);
    }

    private async Task<bool> RefetchKeysAsync(CancellationToken ct)
    {
        await _keyLock.WaitAsync(ct);
        try
        {
            if (time.GetUtcNow() - _keysFetchedAt < KeySetRefetch)
                return false;

            _keysFetchedAt = time.GetUtcNow();
            _keys = await client.GetKeySetAsync(ct);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not fetch the relay's signing keys");
            return false;
        }
        finally
        {
            _keyLock.Release();
        }
    }
}
