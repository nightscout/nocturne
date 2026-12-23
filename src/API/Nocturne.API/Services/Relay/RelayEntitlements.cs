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

    /// <summary><see cref="KeySetRefetch"/> after a fetch that failed.</summary>
    private static readonly TimeSpan KeySetRetry = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private IReadOnlyDictionary<string, RelayPublicJwk> _keys = new Dictionary<string, RelayPublicJwk>();
    private DateTimeOffset _nextKeyFetchAt = DateTimeOffset.MinValue;

    /// <summary>The stored token of <paramref name="registration"/>, expired or not; null when it has none.</summary>
    public RelayEntitlement? Stored(RelayRegistration registration) =>
        registration is { InstanceId: { } instanceId, Key: { } key }
            ? Stored(registration.EntitlementToken, instanceId, key.Thumbprint)
            : null;

    /// <inheritdoc cref="Stored(RelayRegistration)"/>
    public RelayEntitlement? Stored(RelayRegistrationSummary registration) =>
        registration is { InstanceId: { } instanceId, KeyThumbprint: { } thumbprint }
            ? Stored(registration.EntitlementToken, instanceId, thumbprint)
            : null;

    private RelayEntitlement? Stored(string? token, string instanceId, string thumbprint) =>
        RelayEntitlement.TryReadStored(token, options.Value.ExpectedIssuer, instanceId, thumbprint, out var entitlement)
            ? entitlement
            : null;

    /// <summary>
    /// Checks <paramref name="token"/> for <paramref name="instanceId"/> and <paramref name="key"/>,
    /// fetching the relay's keys again when it names one this instance has not seen.
    /// </summary>
    /// <remarks>
    /// The check runs again after the fetch whether or not this caller made it: a caller that waited
    /// while another fetched the same new key, and was held back by <see cref="KeySetRefetch"/>,
    /// still finds that key.
    /// </remarks>
    public async Task<RelayEntitlement?> AcceptAsync(string? token, string instanceId, RelayKey key, CancellationToken ct)
    {
        var issuer = options.Value.ExpectedIssuer;
        if (RelayEntitlement.TryAccept(token, _keys, issuer, instanceId, key.Thumbprint, time.GetUtcNow(), out var entitlement, out var refusal))
            return entitlement;

        if (refusal == RelayEntitlement.Refusal.UnknownSigningKey)
        {
            await RefetchKeysAsync(ct);
            if (RelayEntitlement.TryAccept(token, _keys, issuer, instanceId, key.Thumbprint, time.GetUtcNow(), out entitlement, out refusal))
                return entitlement;
        }

        logger.LogWarning("Refused an entitlement token from the relay ({Refusal})", refusal);
        return null;
    }

    /// <summary>
    /// The claims of <paramref name="token"/>, a compact JWS of type <paramref name="type"/>, when one
    /// of the relay's keys signed it, fetching the keys again when it names one this instance has not
    /// seen; null otherwise. Checks nothing of the claims.
    /// </summary>
    public async Task<TClaims?> ReadSignedAsync<TClaims>(string? token, string type, CancellationToken ct)
        where TClaims : class
    {
        if (RelayJose.TryRead<TClaims>(token, type, _keys, out var keyId, out var claims))
            return claims;
        if (keyId is null || _keys.ContainsKey(keyId))
            return null;

        await RefetchKeysAsync(ct);
        return RelayJose.TryRead(token, type, _keys, out _, out claims) ? claims : null;
    }

    /// <summary>
    /// Checks a token the relay sent and stores it unless the stored one was issued later
    /// (<see cref="IRelayRegistrationStore.SaveEntitlementAsync"/>). Returns the token when it passed
    /// the checks, stored or not.
    /// </summary>
    public async Task<RelayEntitlement?> AcceptPushedAsync(RelayRegistration registration, string? token, CancellationToken ct)
    {
        if (registration is not { InstanceId: { } instanceId, Key: { } key })
            return null;

        var entitlement = await AcceptAsync(token, instanceId, key, ct);
        if (entitlement is not null)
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

    /// <summary>
    /// Whether <paramref name="token"/> is a compact JWS of type <paramref name="type"/> that one of
    /// the relay's keys signed, fetching the keys again when it names one this instance has not seen.
    /// Its claims are the caller's to check.
    /// </summary>
    public async Task<bool> IsSignedByRelayAsync(string? token, string type, CancellationToken ct)
    {
        if (RelayJose.TryRead<AnyClaims>(token, type, _keys, out var keyId, out _))
            return true;
        if (keyId is null || _keys.ContainsKey(keyId))
            return false;

        await RefetchKeysAsync(ct);
        return RelayJose.TryRead<AnyClaims>(token, type, _keys, out _, out _);
    }

    private sealed record AnyClaims;

    /// <summary>
    /// Fetches the relay's keys, unless a fetch ended less than <see cref="KeySetRefetch"/> ago, or
    /// <see cref="KeySetRetry"/> when it failed. One its caller cancelled holds nothing back.
    /// </summary>
    /// <remarks>
    /// An answer with no usable key is a failed fetch: taken as the key set, it would have every relay
    /// token refused. So the relay withdraws a key by publishing another in its place.
    /// </remarks>
    private async Task RefetchKeysAsync(CancellationToken ct)
    {
        await _keyLock.WaitAsync(ct);
        try
        {
            if (time.GetUtcNow() < _nextKeyFetchAt)
                return;

            var fetched = false;
            try
            {
                var keys = await client.GetKeySetAsync(ct);
                fetched = keys.Count > 0;
                if (fetched)
                    _keys = keys;
                else
                    logger.LogWarning("The relay answered with no usable signing keys; keeping the {Count} held", _keys.Count);
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not fetch the relay's signing keys");
            }
            finally
            {
                if (fetched || !ct.IsCancellationRequested)
                    _nextKeyFetchAt = time.GetUtcNow() + (fetched ? KeySetRefetch : KeySetRetry);
            }
        }
        finally
        {
            _keyLock.Release();
        }
    }
}
