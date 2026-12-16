using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Relay;

/// <summary>What the relay last said about Discord for this instance, as every replica reads it.</summary>
/// <param name="ApplicationId">
/// The shared Discord application; null when the relay never offered Discord to this registration.
/// Kept when the relay withdraws Discord (<see cref="Withdrawn"/>), so the bot keeps sending through
/// the relay and each send fails as the relay's fault, which makes the alert fall back.
/// </param>
/// <param name="ConnectCode">
/// What a person types after <c>/connect</c> in Discord to reach this instance; null while the relay
/// does not offer Discord. Every hello that offers Discord carries one (<see cref="RelayDiscordHello.Read"/>).
/// </param>
public sealed record RelayDiscordRecord(string? ApplicationId, string? ConnectCode)
{
    public static readonly RelayDiscordRecord None = new(null, null);

    /// <summary>Whether the relay's latest hello offers Discord.</summary>
    public bool Offered => ApplicationId is not null && ConnectCode is not null;

    /// <summary>Whether the relay offered Discord and its latest hello did not.</summary>
    public bool Withdrawn => ApplicationId is not null && ConnectCode is null;
}

/// <summary>A relay-signed proof naming a Discord user, held until their link reaches the relay.</summary>
public sealed record RelayLinkProof(string UserId, string Proof, DateTimeOffset ExpiresAt);

/// <summary>
/// The Discord side of the relay registration, and the proofs held for people linking: what the
/// process holding the socket learns from the relay, kept where every replica reads it.
/// </summary>
public interface IRelayDiscordStore
{
    Task<RelayDiscordRecord> ReadAsync(CancellationToken ct);

    /// <summary>
    /// Records the hello's <c>discord</c> block. A hello without one clears the connect code and
    /// keeps the application (<see cref="RelayDiscordRecord.Withdrawn"/>).
    /// </summary>
    Task SaveHelloAsync(RelayDiscordHello? discord, CancellationToken ct);

    /// <summary>Keeps <paramref name="proof"/>, replacing any held for the same user.</summary>
    Task SaveProofAsync(RelayLinkProof proof, CancellationToken ct);

    /// <summary>The proofs that have not expired at <paramref name="now"/>; expired ones are deleted.</summary>
    Task<IReadOnlyList<RelayLinkProof>> ReadProofsAsync(DateTimeOffset now, CancellationToken ct);

    Task DeleteProofAsync(string userId, CancellationToken ct);

    /// <summary>The Discord users linked to any site on this instance.</summary>
    Task<IReadOnlySet<string>> LinkedUsersAsync(CancellationToken ct);

    /// <summary>The Discord users <paramref name="subjectId"/> has linked to <paramref name="tenantId"/>.</summary>
    Task<IReadOnlySet<string>> LinkedUsersOfAsync(Guid tenantId, Guid subjectId, CancellationToken ct);
}

/// <inheritdoc />
public sealed class RelayDiscordStore(INocturneDbContextFactory contexts, TimeProvider time) : IRelayDiscordStore
{
    /// <summary>The longest proof the store holds: the width of its column.</summary>
    public const int MaxProofLength = 4096;

    private static readonly Guid Id = RelayRegistrationEntity.SingletonId;

    public async Task<RelayDiscordRecord> ReadAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var row = await db.RelayRegistrations.AsNoTracking()
            .Where(r => r.Id == Id && r.InstanceId != null)
            .Select(r => new RelayDiscordRecord(r.DiscordApplicationId, r.DiscordConnectCode))
            .SingleOrDefaultAsync(ct);
        return row ?? RelayDiscordRecord.None;
    }

    public async Task SaveHelloAsync(RelayDiscordHello? discord, CancellationToken ct)
    {
        var applicationId = discord?.ApplicationId;
        var connectCode = discord?.ConnectCode;
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.RelayRegistrations
            .Where(r => r.Id == Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.DiscordApplicationId, r => applicationId ?? r.DiscordApplicationId)
                .SetProperty(r => r.DiscordConnectCode, connectCode), ct);
    }

    /// <remarks>One statement, so a claim and an inbound proof for the same person at once both land.</remarks>
    public async Task SaveProofAsync(RelayLinkProof proof, CancellationToken ct)
    {
        var expiresAt = proof.ExpiresAt.UtcDateTime;
        var createdAt = time.GetUtcNow().UtcDateTime;
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO relay_link_proofs (platform_user_id, proof, expires_at, created_at)
            VALUES ({proof.UserId}, {proof.Proof}, {expiresAt}, {createdAt})
            ON CONFLICT (platform_user_id) DO UPDATE
            SET proof = EXCLUDED.proof, expires_at = EXCLUDED.expires_at, created_at = EXCLUDED.created_at
            """,
            ct);
    }

    public async Task<IReadOnlyList<RelayLinkProof>> ReadProofsAsync(DateTimeOffset now, CancellationToken ct)
    {
        var at = now.UtcDateTime;
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.RelayLinkProofs.Where(p => p.ExpiresAt <= at).ExecuteDeleteAsync(ct);
        return await db.RelayLinkProofs.AsNoTracking()
            .Select(p => new RelayLinkProof(p.PlatformUserId, p.Proof, new DateTimeOffset(p.ExpiresAt, TimeSpan.Zero)))
            .ToListAsync(ct);
    }

    public async Task DeleteProofAsync(string userId, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        await db.RelayLinkProofs.Where(p => p.PlatformUserId == userId).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlySet<string>> LinkedUsersAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var users = await db.ChatIdentityDirectory.AsNoTracking()
            .Where(e => e.Platform == RelayProtocol.DiscordPlatform && e.RevokedAt == null)
            .Select(e => e.PlatformUserId)
            .Distinct()
            .ToListAsync(ct);
        return users.ToHashSet(StringComparer.Ordinal);
    }

    public async Task<IReadOnlySet<string>> LinkedUsersOfAsync(Guid tenantId, Guid subjectId, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformAsync(ct);
        var users = await ChatLinks.OfMemberInTenant(db, tenantId, subjectId)
            .AsNoTracking()
            .Where(e => e.Platform == RelayProtocol.DiscordPlatform && e.RevokedAt == null)
            .Select(e => e.PlatformUserId)
            .ToListAsync(ct);
        return users.ToHashSet(StringComparer.Ordinal);
    }
}
