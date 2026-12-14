using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Relay;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// A connect that waits for approval. <see cref="ReplacesInstanceId"/> is the registration a
/// reconnect swaps the key of, null for a first connect.
/// </summary>
public sealed record RelayPendingConnectState(
    RelayKey Key,
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    string? VerificationUriComplete,
    DateTimeOffset ExpiresAt,
    int IntervalSeconds,
    DateTimeOffset NextPollAt,
    string? ReplacesInstanceId);

/// <summary>
/// This instance's registration with the relay as stored, with its keys readable.
/// <see cref="Key"/> is the key the relay holds, null until a connect is approved.
/// </summary>
public sealed record RelayRegistration(
    string? InstanceId,
    RelayKey? Key,
    DateTimeOffset? ConnectedAt,
    RelayPendingConnectState? Pending,
    string? EntitlementToken,
    DateTimeOffset? EntitlementFetchedAt,
    RelayProblem? Problem)
{
    public static readonly RelayRegistration None = new(null, null, null, null, null, null, null);

    public bool IsConnected => InstanceId is not null && Key is not null;
}

/// <summary>The stored registration (<c>relay_registration</c>). Replicas share it.</summary>
public interface IRelayRegistrationStore
{
    Task<RelayRegistration> ReadAsync(CancellationToken ct);

    /// <summary>Records a connect that waits for approval, replacing any earlier one. The key in use stays until approval.</summary>
    Task BeginConnectAsync(RelayPendingConnectState pending, CancellationToken ct);

    /// <summary>Sets when the connect with <paramref name="deviceCode"/> is polled next.</summary>
    Task ReschedulePollAsync(string deviceCode, int intervalSeconds, DateTimeOffset nextPollAt, CancellationToken ct);

    /// <summary>
    /// Swaps in the pending key of the connect with <paramref name="deviceCode"/>. False when that
    /// connect is no longer pending, so nothing changed.
    /// </summary>
    Task<bool> CompleteConnectAsync(string deviceCode, string instanceId, string entitlementToken, DateTimeOffset now, CancellationToken ct);

    /// <summary>Drops the connect with <paramref name="deviceCode"/>, recording <paramref name="problem"/> when given.</summary>
    Task EndConnectAsync(string deviceCode, RelayProblem? problem, CancellationToken ct);

    /// <summary>Stores a valid entitlement token, unless the key or the registration changed since it was fetched.</summary>
    Task SaveEntitlementAsync(string keyThumbprint, RelayEntitlement entitlement, DateTimeOffset now, CancellationToken ct);

    /// <summary>Records that the relay refused the key with <paramref name="keyThumbprint"/>, unless it was swapped since.</summary>
    Task MarkKeyRefusedAsync(string keyThumbprint, CancellationToken ct);

    /// <summary>Forgets the registration: the key, the pending connect and the token.</summary>
    Task DeleteAsync(CancellationToken ct);

    /// <summary>
    /// Takes or renews the right to hold the socket until <paramref name="until"/>. False while
    /// another process holds it.
    /// </summary>
    Task<bool> TryHoldSocketAsync(Guid holder, DateTimeOffset now, DateTimeOffset until, CancellationToken ct);

    Task ReleaseSocketAsync(Guid holder, CancellationToken ct);
}

/// <inheritdoc />
/// <remarks>
/// The private keys are Data Protection payloads under <see cref="Purpose"/>, for the reason
/// <see cref="Peers.PeerSigningKeyStore"/> gives. No settings read returns them.
/// </remarks>
public sealed class RelayRegistrationStore(INocturneDbContextFactory contexts, IDataProtectionProvider dataProtection)
    : IRelayRegistrationStore
{
    /// <summary>Never change this string: every stored relay key is protected under it.</summary>
    public const string Purpose = "Nocturne.Relay.InstanceKey";

    private static readonly Guid Id = RelayRegistrationEntity.SingletonId;

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);

    public async Task<RelayRegistration> ReadAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var row = await db.RelayRegistrations.AsNoTracking().SingleOrDefaultAsync(r => r.Id == Id, ct);
        if (row is null)
            return RelayRegistration.None;

        var key = row.ProtectedPrivateKey is { } active ? RelayKey.FromPrivateKey(_protector.Unprotect(active)) : null;
        RelayPendingConnectState? pending = null;
        if (row is
            {
                PendingProtectedPrivateKey: { } pendingKey, PendingDeviceCode: { } deviceCode, PendingUserCode: { } userCode,
                PendingVerificationUri: { } uri, PendingExpiresAt: { } expiresAt, PendingIntervalSeconds: { } interval,
                PendingNextPollAt: { } nextPoll,
            })
        {
            pending = new RelayPendingConnectState(
                RelayKey.FromPrivateKey(_protector.Unprotect(pendingKey)), deviceCode, userCode, uri,
                row.PendingVerificationUriComplete, Utc(expiresAt), interval, Utc(nextPoll),
                key is null ? null : row.InstanceId);
        }

        return new RelayRegistration(
            row.InstanceId,
            key,
            row.ConnectedAt is { } connectedAt ? Utc(connectedAt) : null,
            pending,
            row.EntitlementToken,
            row.EntitlementFetchedAt is { } fetchedAt ? Utc(fetchedAt) : null,
            ParseProblem(row.LastError));
    }

    public async Task BeginConnectAsync(RelayPendingConnectState pending, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var row = await db.RelayRegistrations.SingleOrDefaultAsync(r => r.Id == Id, ct);
        if (row is null)
        {
            row = new RelayRegistrationEntity { Id = Id };
            db.RelayRegistrations.Add(row);
        }

        row.PendingPublicJwk = JsonSerializer.Serialize(pending.Key.PublicJwk);
        row.PendingProtectedPrivateKey = _protector.Protect(pending.Key.Pkcs8PrivateKey);
        row.PendingDeviceCode = pending.DeviceCode;
        row.PendingUserCode = pending.UserCode;
        row.PendingVerificationUri = pending.VerificationUri;
        row.PendingVerificationUriComplete = pending.VerificationUriComplete;
        row.PendingExpiresAt = pending.ExpiresAt.UtcDateTime;
        row.PendingIntervalSeconds = pending.IntervalSeconds;
        row.PendingNextPollAt = pending.NextPollAt.UtcDateTime;
        row.LastError = row.LastError == ProblemCode(RelayProblem.KeyRefused) ? row.LastError : null;
        await db.SaveChangesAsync(ct);
    }

    public async Task ReschedulePollAsync(string deviceCode, int intervalSeconds, DateTimeOffset nextPollAt, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.RelayRegistrations
            .Where(r => r.Id == Id && r.PendingDeviceCode == deviceCode)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.PendingIntervalSeconds, intervalSeconds)
                .SetProperty(r => r.PendingNextPollAt, nextPollAt.UtcDateTime), ct);
    }

    public async Task<bool> CompleteConnectAsync(
        string deviceCode, string instanceId, string entitlementToken, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var updated = await db.RelayRegistrations
            .Where(r => r.Id == Id && r.PendingDeviceCode == deviceCode)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.InstanceId, instanceId)
                .SetProperty(r => r.PublicJwk, r => r.PendingPublicJwk)
                .SetProperty(r => r.ProtectedPrivateKey, r => r.PendingProtectedPrivateKey)
                .SetProperty(r => r.ConnectedAt, now.UtcDateTime)
                .SetProperty(r => r.EntitlementToken, entitlementToken)
                .SetProperty(r => r.EntitlementFetchedAt, now.UtcDateTime)
                .SetProperty(r => r.LastError, (string?)null)
                .SetProperty(r => r.PendingPublicJwk, (string?)null)
                .SetProperty(r => r.PendingProtectedPrivateKey, (byte[]?)null)
                .SetProperty(r => r.PendingDeviceCode, (string?)null)
                .SetProperty(r => r.PendingUserCode, (string?)null)
                .SetProperty(r => r.PendingVerificationUri, (string?)null)
                .SetProperty(r => r.PendingVerificationUriComplete, (string?)null)
                .SetProperty(r => r.PendingExpiresAt, (DateTime?)null)
                .SetProperty(r => r.PendingIntervalSeconds, (int?)null)
                .SetProperty(r => r.PendingNextPollAt, (DateTime?)null)
                .SetProperty(r => r.SysUpdatedAt, now.UtcDateTime), ct);
        return updated == 1;
    }

    public async Task EndConnectAsync(string deviceCode, RelayProblem? problem, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var code = problem is { } p ? ProblemCode(p) : null;
        await db.RelayRegistrations
            .Where(r => r.Id == Id && r.PendingDeviceCode == deviceCode)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.LastError, r => code ?? r.LastError)
                .SetProperty(r => r.PendingPublicJwk, (string?)null)
                .SetProperty(r => r.PendingProtectedPrivateKey, (byte[]?)null)
                .SetProperty(r => r.PendingDeviceCode, (string?)null)
                .SetProperty(r => r.PendingUserCode, (string?)null)
                .SetProperty(r => r.PendingVerificationUri, (string?)null)
                .SetProperty(r => r.PendingVerificationUriComplete, (string?)null)
                .SetProperty(r => r.PendingExpiresAt, (DateTime?)null)
                .SetProperty(r => r.PendingIntervalSeconds, (int?)null)
                .SetProperty(r => r.PendingNextPollAt, (DateTime?)null), ct);
    }

    public async Task SaveEntitlementAsync(string keyThumbprint, RelayEntitlement entitlement, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var row = await db.RelayRegistrations.SingleOrDefaultAsync(r => r.Id == Id, ct);
        if (row?.ProtectedPrivateKey is null || row.InstanceId != entitlement.InstanceId)
            return;

        if (RelayKey.FromPrivateKey(_protector.Unprotect(row.ProtectedPrivateKey)).Thumbprint != keyThumbprint)
            return;

        row.EntitlementToken = entitlement.Token;
        row.EntitlementFetchedAt = now.UtcDateTime;
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkKeyRefusedAsync(string keyThumbprint, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var row = await db.RelayRegistrations.SingleOrDefaultAsync(r => r.Id == Id, ct);
        if (row?.ProtectedPrivateKey is null
            || RelayKey.FromPrivateKey(_protector.Unprotect(row.ProtectedPrivateKey)).Thumbprint != keyThumbprint)
        {
            return;
        }

        row.LastError = ProblemCode(RelayProblem.KeyRefused);
        await db.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.RelayRegistrations.Where(r => r.Id == Id).ExecuteDeleteAsync(ct);
    }

    public async Task<bool> TryHoldSocketAsync(Guid holder, DateTimeOffset now, DateTimeOffset until, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var at = now.UtcDateTime;
        var updated = await db.RelayRegistrations
            .Where(r => r.Id == Id
                && (r.SocketHolder == null || r.SocketHolder == holder || r.SocketLeaseExpiresAt == null || r.SocketLeaseExpiresAt < at))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.SocketHolder, holder)
                .SetProperty(r => r.SocketLeaseExpiresAt, until.UtcDateTime), ct);
        return updated == 1;
    }

    public async Task ReleaseSocketAsync(Guid holder, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.RelayRegistrations
            .Where(r => r.Id == Id && r.SocketHolder == holder)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.SocketHolder, (Guid?)null)
                .SetProperty(r => r.SocketLeaseExpiresAt, (DateTime?)null), ct);
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    internal static string ProblemCode(RelayProblem problem) => problem switch
    {
        RelayProblem.AccessDenied => RelayProtocol.Errors.AccessDenied,
        RelayProblem.ExpiredToken => RelayProtocol.Errors.ExpiredToken,
        RelayProblem.KeyRefused => "key_refused",
        RelayProblem.InvalidResponse => "invalid_response",
        _ => throw new ArgumentOutOfRangeException(nameof(problem), problem, null),
    };

    private static RelayProblem? ParseProblem(string? code) =>
        Enum.GetValues<RelayProblem>().Cast<RelayProblem?>().FirstOrDefault(p => ProblemCode(p!.Value) == code);
}
