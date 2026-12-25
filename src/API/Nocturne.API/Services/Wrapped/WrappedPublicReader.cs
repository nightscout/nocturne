using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Wrapped;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Wrapped;

/// <summary>
/// One image of a public link. <paramref name="Sha256"/> is the lowercase hex SHA-256 of the bytes, the image's ETag;
/// <paramref name="Data"/> is null when the caller's <c>If-None-Match</c> named it.
/// </summary>
public sealed record WrappedPublicImage(string Sha256, string ContentType, byte[]? Data);

/// <summary>
/// Reads what a public year-in-review token serves. The request carries no tenant: the token resolves through the
/// platform table <c>wrapped_link_routes</c> to a tenant and a link, and the link and its images are read by that id
/// alone, as no reader, with revoke, expiry and the pause of the member who made it checked in the query.
/// </summary>
/// <remarks>
/// A route found is kept in memory for <see cref="RouteLifetime"/>, keyed by the token's SHA-256, and a miss is not
/// kept, as <see cref="ShareTokenCacheService"/> does; a revoke evicts it (<see cref="Evict"/>), and a route kept
/// past its link's revoke still finds no row, since the link read checks <c>revoked_at</c> itself. The snapshot is
/// never cached here and nothing goes in the tenant cache.
/// </remarks>
public sealed class WrappedPublicReader(
    INocturneDbContextFactory contexts, ITenantRepository tenants, IMemoryCache cache, TimeProvider time)
{
    public static readonly TimeSpan RouteLifetime = TimeSpan.FromMinutes(2);

    private sealed record Route(Guid TenantId, Guid LinkId, DateTime ExpiresAt);

    /// <summary>Whether <paramref name="token"/> has the shape of a token: 16 characters of the token alphabet, either case.</summary>
    public static bool IsWellFormed(string? token) =>
        token is { Length: ShareTokenGenerator.TokenLength }
        && token.All(c => ShareTokenGenerator.Alphabet.Contains(char.ToLowerInvariant(c)));

    /// <summary>Drops the route kept for a token, by its stored hash.</summary>
    public static void Evict(IMemoryCache cache, string tokenHash) => cache.Remove(CacheKey(tokenHash));

    /// <summary>The snapshot <paramref name="token"/> serves, or null for an unknown, expired or revoked token.</summary>
    public async Task<WrappedPublicLink?> ReadAsync(string token, CancellationToken ct)
    {
        if (await RouteAsync(token, ct) is not { } route)
            return null;

        var now = time.GetUtcNow().UtcDateTime;
        await using var db = await OpenLinkContextAsync(route, ct);
        var row = await Open(db, now)
            .Where(l => l.Id == route.LinkId && l.Payload != null)
            .Select(l => new { l.Kind, l.FormatVersion, l.Year, l.Final, l.ExpiresAt, l.Payload, l.ReferralLink })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        var kind = WrappedLinkMapper.KindOf(row.Kind);
        var readable = row.FormatVersion == WrappedLinkEntity.CurrentFormatVersion;
        return new WrappedPublicLink
        {
            Kind = kind,
            FormatVersion = row.FormatVersion,
            Year = row.Year,
            Final = row.Final,
            ExpiresAt = new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAt, DateTimeKind.Utc)),
            Story = readable && kind == WrappedLinkKind.Story ? WrappedLinkPayload.Read<WrappedStory>(row.Payload!) : null,
            Card = readable && kind == WrappedLinkKind.Card ? WrappedLinkPayload.Read<WrappedPublicCard>(row.Payload!) : null,
            ReferralLink = row.ReferralLink,
        };
    }

    /// <summary>
    /// One image of the link <paramref name="token"/> serves, or null as for <see cref="ReadAsync"/>. Its bytes are
    /// left out when <paramref name="knownTags"/> holds its tag.
    /// </summary>
    public async Task<WrappedPublicImage?> ReadImageAsync(
        string token, WrappedCardFormat format, IReadOnlyCollection<string> knownTags, CancellationToken ct)
    {
        if (await RouteAsync(token, ct) is not { } route)
            return null;

        var now = time.GetUtcNow().UtcDateTime;
        var column = WrappedLinkMapper.ToColumn(format);
        await using var db = await OpenLinkContextAsync(route, ct);
        var images =
            from i in db.WrappedLinkImages.AsNoTracking()
            join l in Open(db, now) on i.LinkId equals l.Id
            where i.LinkId == route.LinkId && i.Format == column
            select i;

        var head = await images.Select(i => new { i.Sha256, i.ContentType }).FirstOrDefaultAsync(ct);
        if (head is null)
            return null;
        if (knownTags.Contains(head.Sha256))
            return new WrappedPublicImage(head.Sha256, head.ContentType, null);

        var data = await images.Select(i => i.Data).FirstOrDefaultAsync(ct);
        return data is null ? null : new WrappedPublicImage(head.Sha256, head.ContentType, data);
    }

    /// <summary>The links that serve what they hold at <paramref name="now"/>.</summary>
    private static IQueryable<WrappedLinkEntity> Open(NocturneDbContext db, DateTime now) =>
        db.WrappedLinks.AsNoTracking()
            .Where(l => l.RevokedAt == null && l.ExpiresAt > now)
            .Where(MembershipLiveness.NotMadeByPausedMember<WrappedLinkEntity>(
                db.TenantMembers, l => l.TenantId, l => l.CreatedBySubjectId));

    private async Task<Route?> RouteAsync(string token, CancellationToken ct)
    {
        if (!IsWellFormed(token))
            return null;

        var hash = CredentialHash.ShareToken(token);
        var now = time.GetUtcNow().UtcDateTime;
        if (cache.TryGetValue(CacheKey(hash), out Route? cached) && cached is not null)
            return cached.ExpiresAt > now ? cached : null;

        Route? route;
        await using (var db = await contexts.CreatePlatformAsync(ct))
        {
            route = await db.WrappedLinkRoutes.AsNoTracking()
                .Where(r => r.TokenHash == hash && r.ExpiresAt > now)
                .Select(r => new Route(r.TenantId, r.LinkId, r.ExpiresAt))
                .FirstOrDefaultAsync(ct);
        }

        if (route is null || !await tenants.IsActiveAsync(route.TenantId, ct))
            return null;

        cache.Set(CacheKey(hash), route, RouteLifetime);
        return route;
    }

    /// <summary>
    /// The one system-pinned context of the public read: it reads only a published snapshot and its images by the
    /// link id the route named, as no reader, since the request has no tenant, share or caller to read as.
    /// </summary>
    private ValueTask<NocturneDbContext> OpenLinkContextAsync(Route route, CancellationToken ct) =>
        contexts.CreateSystemPinnedAsync(route.TenantId, ct);

    private static string CacheKey(string tokenHash) => $"wrapped-route:{tokenHash}";
}

/// <summary>The JSON a <see cref="WrappedLinkEntity.Payload"/> holds: the stripped story or the card.</summary>
public static class WrappedLinkPayload
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Write<T>(T payload) => JsonSerializer.Serialize(payload, Json);

    public static T? Read<T>(string payload) => JsonSerializer.Deserialize<T>(payload, Json);
}
