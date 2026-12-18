using System.Security.Cryptography;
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
/// reconnect swaps the key of (<see cref="RelayRegistration.ReconnectsInstanceId"/>), null for a
/// first connect.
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
    string? ReplacesInstanceId)
{
    /// <summary>The public origin of the apex the connect registers this instance by.</summary>
    public string? Origin { get; init; }
}

/// <summary>
/// This instance's registration with the relay as stored, with its keys readable.
/// <see cref="Key"/> is the key the relay holds: null until a connect is approved, and null with
/// <see cref="RelayProblem.KeyUnreadable"/> when the key ring can no longer read it.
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

    /// <summary>
    /// The public origin of the apex the relay registered this instance by. Null for a registration
    /// approved before it was stored.
    /// </summary>
    public string? Origin { get; init; }

    public bool IsConnected => InstanceId is not null && Key is not null;

    /// <summary>
    /// The registration a connect started now asks the relay to swap the key of. None once the relay
    /// refused the key, since it removed that registration. An unreadable key keeps it: the account
    /// that owns the registration approves the swap, which needs no proof from the old key.
    /// </summary>
    public string? ReconnectsInstanceId => Problem == RelayProblem.KeyRefused ? null : InstanceId;
}

/// <summary>
/// The registration without its private keys: enough to read the stored entitlement token and the
/// socket, for the reads that run on every page, every alert and every hour.
/// </summary>
public sealed record RelayRegistrationSummary(
    string? InstanceId,
    string? KeyThumbprint,
    string? EntitlementToken,
    DateTimeOffset? EntitlementFetchedAt,
    RelayProblem? Problem,
    DateTimeOffset? ConnectedAt = null,
    RelaySocketRecord? Socket = null,
    DateTimeOffset? OutageSince = null)
{
    /// <summary>
    /// The chat platforms the bot reaches through the relay, from its latest heartbeat; null when it
    /// has not reported since this server connected.
    /// </summary>
    public IReadOnlySet<string>? RelayPlatforms { get; init; }

    /// <summary>
    /// Whether the relay offered Discord and its latest hello did not (<see cref="RelayDiscordRecord.Withdrawn"/>):
    /// Discord counts as a failing transport, so its channels fall back until the relay offers it
    /// again or an admin gives the bot a Discord of its own or turns Discord off.
    /// </summary>
    public bool DiscordWithdrawn { get; init; }

    /// <summary>The reason of the failing Discord transport while <see cref="DiscordWithdrawn"/>.</summary>
    public const string DiscordWithdrawnReason = "withdrawn";

    public static readonly RelayRegistrationSummary None = new(null, null, null, null, null);

    /// <inheritdoc cref="RelayRegistration.Origin"/>
    public string? Origin { get; init; }

    public bool IsConnected => InstanceId is not null && KeyThumbprint is not null;
}

/// <summary>The stored registration (<c>relay_registration</c>). Replicas share it.</summary>
public interface IRelayRegistrationStore
{
    /// <summary>
    /// The registration with its keys. A key the key ring cannot read comes back null, with
    /// <see cref="RelayProblem.KeyUnreadable"/>; a pending connect whose key it cannot read is left out.
    /// </summary>
    Task<RelayRegistration> ReadAsync(CancellationToken ct);

    /// <summary>The registration without reading its private keys.</summary>
    Task<RelayRegistrationSummary> ReadSummaryAsync(CancellationToken ct);

    /// <summary>Records a connect that waits for approval, replacing any earlier one. The key in use stays until approval.</summary>
    Task BeginConnectAsync(RelayPendingConnectState pending, CancellationToken ct);

    /// <summary>Sets when the connect with <paramref name="deviceCode"/> is polled next.</summary>
    Task ReschedulePollAsync(string deviceCode, int intervalSeconds, DateTimeOffset nextPollAt, CancellationToken ct);

    /// <summary>
    /// Swaps in the pending key of the connect with <paramref name="deviceCode"/>, with the first
    /// entitlement token when one passed the checks. False when that connect is no longer pending, so
    /// nothing changed.
    /// </summary>
    Task<bool> CompleteConnectAsync(string deviceCode, string instanceId, string? entitlementToken, DateTimeOffset now, CancellationToken ct);

    /// <summary>Drops the connect with <paramref name="deviceCode"/>, recording <paramref name="problem"/> when given.</summary>
    Task EndConnectAsync(string deviceCode, RelayProblem? problem, CancellationToken ct);

    /// <summary>
    /// Stores a valid entitlement token, unless the key or the registration changed since it was
    /// fetched, or the stored token was issued after it. True when it was stored.
    /// </summary>
    Task<bool> SaveEntitlementAsync(string keyThumbprint, RelayEntitlement entitlement, DateTimeOffset now, CancellationToken ct);

    /// <summary>Records that the relay refused the key with <paramref name="keyThumbprint"/>, unless it was swapped since.</summary>
    Task MarkKeyRefusedAsync(string keyThumbprint, CancellationToken ct);

    /// <summary>Forgets the registration: the key, the pending connect and the token.</summary>
    Task DeleteAsync(CancellationToken ct);

    /// <summary>
    /// Takes or renews the right to hold the socket until <paramref name="until"/>, recording
    /// <paramref name="report"/> of it. False while another process holds it.
    /// </summary>
    Task<bool> TryHoldSocketAsync(Guid holder, DateTimeOffset now, DateTimeOffset until, RelaySocketReport report, CancellationToken ct);

    /// <summary>Gives up the socket, recording it closed at <paramref name="now"/>.</summary>
    Task ReleaseSocketAsync(Guid holder, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Counts a send through the relay at <paramref name="now"/>: a failure through the relay's own
    /// fault adds one to the failures in a row, a delivery clears them. Replicas share the count.
    /// </summary>
    Task RecordSendAsync(bool delivered, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Records the chat platforms the bot reaches through the relay, so that every replica, and a
    /// process that just started, reads the same ones.
    /// </summary>
    Task RecordRelayPlatformsAsync(IReadOnlyCollection<string> platforms, CancellationToken ct);

    /// <summary>
    /// Records that the relay stopped delivering at <paramref name="now"/>, unless an outage is
    /// recorded already. True for the one caller that recorded it.
    /// </summary>
    Task<bool> TryBeginOutageAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Clears the recorded outage. Its start for the one caller that cleared it; null when none was
    /// recorded or another caller cleared it first.
    /// </summary>
    Task<DateTimeOffset?> TryEndOutageAsync(CancellationToken ct);
}

/// <inheritdoc />
/// <remarks>
/// The private keys are Data Protection payloads under <see cref="Purpose"/>, for the reason
/// <see cref="Peers.PeerSigningKeyStore"/> gives. No settings read returns them, and only
/// <see cref="ReadAsync"/> unprotects them: every write compares the public key.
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

        var problem = ParseProblem(row.LastError);
        RelayKey? key = null;
        if (row.ProtectedPrivateKey is { } active && (key = TryUnprotect(active)) is null)
            problem = RelayProblem.KeyUnreadable;

        RelayPendingConnectState? pending = null;
        if (row is
            {
                PendingProtectedPrivateKey: { } pendingKey, PendingDeviceCode: { } deviceCode, PendingUserCode: { } userCode,
                PendingVerificationUri: { } uri, PendingExpiresAt: { } expiresAt, PendingIntervalSeconds: { } interval,
                PendingNextPollAt: { } nextPoll,
            }
            && TryUnprotect(pendingKey) is { } readablePendingKey)
        {
            pending = new RelayPendingConnectState(
                readablePendingKey, deviceCode, userCode, uri,
                row.PendingVerificationUriComplete, Utc(expiresAt), interval, Utc(nextPoll),
                row.LastError == ProblemCode(RelayProblem.KeyRefused) ? null : row.InstanceId)
            {
                Origin = row.PendingOrigin,
            };
        }

        return new RelayRegistration(
            row.InstanceId,
            key,
            row.ConnectedAt is { } connectedAt ? Utc(connectedAt) : null,
            pending,
            row.EntitlementToken,
            row.EntitlementFetchedAt is { } fetchedAt ? Utc(fetchedAt) : null,
            problem)
        {
            Origin = row.Origin,
        };
    }

    public async Task<RelayRegistrationSummary> ReadSummaryAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var row = await db.RelayRegistrations.AsNoTracking()
            .Where(r => r.Id == Id)
            .Select(r => new
            {
                r.InstanceId,
                r.PublicJwk,
                r.EntitlementToken,
                r.EntitlementFetchedAt,
                r.LastError,
                r.ConnectedAt,
                r.SocketOpen,
                r.SocketChangedAt,
                r.SocketHeartbeatAt,
                r.SocketTransports,
                r.SocketLeaseExpiresAt,
                r.SendFailures,
                r.SendFailedAt,
                r.RelayPlatforms,
                r.OutageSince,
                r.Origin,
                DiscordWithdrawn = r.DiscordApplicationId != null && r.DiscordConnectCode == null,
            })
            .SingleOrDefaultAsync(ct);
        if (row is null)
            return RelayRegistrationSummary.None;

        var report = new RelaySocketReport(
            row.SocketOpen,
            Utc(row.SocketChangedAt),
            Utc(row.SocketHeartbeatAt),
            ReadTransports(row.SocketTransports));
        return new RelayRegistrationSummary(
            row.InstanceId,
            ThumbprintOf(row.PublicJwk),
            row.EntitlementToken,
            Utc(row.EntitlementFetchedAt),
            ParseProblem(row.LastError),
            Utc(row.ConnectedAt),
            new RelaySocketRecord(report, Utc(row.SocketLeaseExpiresAt), row.SendFailures, Utc(row.SendFailedAt)),
            Utc(row.OutageSince))
        {
            RelayPlatforms = RelayPlatformList.Read(row.RelayPlatforms),
            DiscordWithdrawn = row.DiscordWithdrawn,
            Origin = row.Origin,
        };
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
        row.PendingOrigin = pending.Origin;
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
        string deviceCode, string instanceId, string? entitlementToken, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        DateTime? fetchedAt = entitlementToken is null ? null : now.UtcDateTime;
        var updated = await db.RelayRegistrations
            .Where(r => r.Id == Id && r.PendingDeviceCode == deviceCode)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.InstanceId, instanceId)
                .SetProperty(r => r.PublicJwk, r => r.PendingPublicJwk)
                .SetProperty(r => r.ProtectedPrivateKey, r => r.PendingProtectedPrivateKey)
                .SetProperty(r => r.ConnectedAt, now.UtcDateTime)
                .SetProperty(r => r.Origin, r => r.PendingOrigin)
                .SetProperty(r => r.PendingOrigin, (string?)null)
                .SetProperty(r => r.SendFailures, 0)
                .SetProperty(r => r.SendFailedAt, (DateTime?)null)
                .SetProperty(r => r.RelayPlatforms, (string?)null)
                .SetProperty(r => r.DiscordApplicationId, r => r.InstanceId == instanceId ? r.DiscordApplicationId : null)
                .SetProperty(r => r.DiscordConnectCode, r => r.InstanceId == instanceId ? r.DiscordConnectCode : null)
                .SetProperty(r => r.EntitlementToken, entitlementToken)
                .SetProperty(r => r.EntitlementFetchedAt, fetchedAt)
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
                .SetProperty(r => r.PendingOrigin, (string?)null)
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

    public async Task<bool> SaveEntitlementAsync(string keyThumbprint, RelayEntitlement entitlement, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);

        // Compare and swap on the token read, so a token fetched before a newer one was pushed, or
        // pushed before a newer one was fetched, never replaces it, whichever write lands last.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var row = await db.RelayRegistrations.AsNoTracking()
                .Where(r => r.Id == Id)
                .Select(r => new { r.InstanceId, r.PublicJwk, r.EntitlementToken })
                .SingleOrDefaultAsync(ct);
            if (row is null || row.InstanceId != entitlement.InstanceId || ThumbprintOf(row.PublicJwk) != keyThumbprint)
                return false;
            if (RelayEntitlement.IssuedAtOf(row.EntitlementToken) is { } storedAt && storedAt > entitlement.IssuedAt)
                return false;

            var seen = row.EntitlementToken;
            var publicJwk = row.PublicJwk;
            var updated = await db.RelayRegistrations
                .Where(r => r.Id == Id && r.PublicJwk == publicJwk && r.EntitlementToken == seen)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.EntitlementToken, entitlement.Token)
                    .SetProperty(r => r.EntitlementFetchedAt, now.UtcDateTime), ct);
            if (updated == 1)
                return true;
        }

        return false;
    }

    public async Task MarkKeyRefusedAsync(string keyThumbprint, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var publicJwk = await db.RelayRegistrations.AsNoTracking()
            .Where(r => r.Id == Id)
            .Select(r => r.PublicJwk)
            .SingleOrDefaultAsync(ct);
        if (publicJwk is null || ThumbprintOf(publicJwk) != keyThumbprint)
            return;

        var refused = ProblemCode(RelayProblem.KeyRefused);
        await db.RelayRegistrations
            .Where(r => r.Id == Id && r.PublicJwk == publicJwk)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.LastError, refused), ct);
    }

    public async Task DeleteAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.RelayRegistrations.Where(r => r.Id == Id).ExecuteDeleteAsync(ct);
    }

    public async Task<bool> TryHoldSocketAsync(
        Guid holder, DateTimeOffset now, DateTimeOffset until, RelaySocketReport report, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var at = now.UtcDateTime;
        var changedAt = report.ChangedAt?.UtcDateTime;
        var heartbeatAt = report.HeartbeatAt?.UtcDateTime;
        var transports = JsonSerializer.Serialize(report.Transports);
        var opened = report.Open;
        var updated = await db.RelayRegistrations
            .Where(r => r.Id == Id
                && (r.SocketHolder == null || r.SocketHolder == holder || r.SocketLeaseExpiresAt == null || r.SocketLeaseExpiresAt < at))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.SocketHolder, holder)
                .SetProperty(r => r.SocketLeaseExpiresAt, until.UtcDateTime)
                .SetProperty(r => r.SendFailures, r => opened && (!r.SocketOpen || r.SocketChangedAt != changedAt) ? 0 : r.SendFailures)
                .SetProperty(r => r.SocketOpen, report.Open)
                .SetProperty(r => r.SocketChangedAt, changedAt)
                .SetProperty(r => r.SocketHeartbeatAt, heartbeatAt)
                .SetProperty(r => r.SocketTransports, transports), ct);
        return updated == 1;
    }

    public async Task ReleaseSocketAsync(Guid holder, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var at = now.UtcDateTime;
        await db.RelayRegistrations
            .Where(r => r.Id == Id && r.SocketHolder == holder)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.SocketHolder, (Guid?)null)
                .SetProperty(r => r.SocketLeaseExpiresAt, (DateTime?)null)
                .SetProperty(r => r.SocketOpen, false)
                .SetProperty(r => r.SocketChangedAt, at), ct);
    }

    public async Task RecordSendAsync(bool delivered, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var rows = db.RelayRegistrations.Where(r => r.Id == Id);
        var at = now.UtcDateTime;
        if (delivered)
            await rows.Where(r => r.SendFailures != 0).ExecuteUpdateAsync(s => s.SetProperty(r => r.SendFailures, 0), ct);
        else
            await rows.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.SendFailures, r => r.SendFailures + 1)
                .SetProperty(r => r.SendFailedAt, at), ct);
    }

    public async Task RecordRelayPlatformsAsync(IReadOnlyCollection<string> platforms, CancellationToken ct)
    {
        var stored = RelayPlatformList.Write(platforms);
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.RelayRegistrations
            .Where(r => r.Id == Id && (r.RelayPlatforms == null || r.RelayPlatforms != stored))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RelayPlatforms, stored), ct);
    }

    public async Task<bool> TryBeginOutageAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var at = now.UtcDateTime;
        return await db.RelayRegistrations
            .Where(r => r.Id == Id && r.OutageSince == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.OutageSince, at), ct) == 1;
    }

    public async Task<DateTimeOffset?> TryEndOutageAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var since = await db.RelayRegistrations.AsNoTracking()
            .Where(r => r.Id == Id)
            .Select(r => r.OutageSince)
            .SingleOrDefaultAsync(ct);
        if (since is not { } recorded)
            return null;

        var cleared = await db.RelayRegistrations
            .Where(r => r.Id == Id && r.OutageSince == recorded)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.OutageSince, (DateTime?)null), ct);
        return cleared == 1 ? Utc(recorded) : null;
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static DateTimeOffset? Utc(DateTime? value) => value is { } v ? Utc(v) : null;

    private static List<RelayTransportStatus> ReadTransports(string? json)
    {
        if (json is null)
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<RelayTransportStatus>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The key in <paramref name="payload"/>, or null when the key ring no longer holds the key that
    /// protected it: lost, revoked, or a database restored without its key ring.
    /// </summary>
    private RelayKey? TryUnprotect(byte[] payload)
    {
        try
        {
            return RelayKey.FromPrivateKey(_protector.Unprotect(payload));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static string? ThumbprintOf(string? publicJwk)
    {
        if (publicJwk is null)
            return null;

        try
        {
            return JsonSerializer.Deserialize<RelayPublicJwk>(publicJwk)?.Thumbprint();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string ProblemCode(RelayProblem problem) => problem switch
    {
        RelayProblem.AccessDenied => RelayProtocol.Errors.AccessDenied,
        RelayProblem.ExpiredToken => RelayProtocol.Errors.ExpiredToken,
        RelayProblem.KeyRefused => "key_refused",
        RelayProblem.InvalidResponse => "invalid_response",
        RelayProblem.KeyUnreadable => "key_unreadable",
        _ => throw new ArgumentOutOfRangeException(nameof(problem), problem, null),
    };

    private static RelayProblem? ParseProblem(string? code) =>
        Enum.GetValues<RelayProblem>().Cast<RelayProblem?>().FirstOrDefault(p => ProblemCode(p!.Value) == code);
}
