using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Wrapped;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Wrapped;

/// <summary>The two images a link stores, as uploaded.</summary>
public sealed record WrappedLinkUploads(byte[] Card, byte[] Preview);

/// <summary>What a create came to: the link, and whether it is new; or the problem code of the refusal.</summary>
public sealed record WrappedLinkResult(WrappedLinkDto? Link, bool Created, string? Refusal)
{
    public static WrappedLinkResult New(WrappedLinkDto link) => new(link, true, null);

    public static WrappedLinkResult Existing(WrappedLinkDto link) => new(link, false, null);

    public static WrappedLinkResult Refused(string code) => new(null, false, code);
}

/// <summary>
/// What a link of one kind would store, composed from the caller's story as a create composes it; or the problem
/// code of the refusal.
/// </summary>
/// <param name="Composed">The caller's story as composed, before the strip: its zone and whether it is final.</param>
/// <param name="Story">The stripped story: what a story link stores, and what a card is cut from.</param>
/// <param name="Card">What a card link stores; null for a story link.</param>
/// <param name="Payload">The JSON the link stores.</param>
/// <param name="Refusal">The problem code of the refusal, with nothing else set; null when the link can be stored.</param>
public sealed record WrappedLinkComposition(
    WrappedStory? Composed, WrappedStory? Story, WrappedPublicCard? Card, string? Payload, string? Refusal)
{
    public static WrappedLinkComposition Refused(string code) => new(null, null, null, null, code);
}

public interface IWrappedLinkService
{
    /// <summary>
    /// Every link of the request's tenant, newest first, including links deleted in the last
    /// <see cref="WrappedLinkService.DeletedRetention"/>; those <paramref name="caller"/> made are marked theirs, and only
    /// those carry their URL.
    /// </summary>
    Task<WrappedLinkList> ListAsync(Guid? caller, CancellationToken ct);

    /// <summary>
    /// The snapshot a link to the caller's story of <paramref name="year"/>, or to its <paramref name="slideKind"/>
    /// card, would store, through the same composition as <see cref="CreateAsync"/>, without saving anything.
    /// </summary>
    Task<WrappedLinkComposition> ComposeAsync(
        WrappedLinkKind kind, int year, WrappedSlideKind? slideKind, WrappedCaller caller, CancellationToken ct);

    /// <summary>
    /// Makes a public link to the caller's own story of <paramref name="year"/>, or to its <paramref name="slideKind"/>
    /// card, or returns the caller's link to it that still works.
    /// </summary>
    /// <remarks>
    /// <paramref name="maker"/> is the caller to read again under their membership lock before the link is stored; null for
    /// one held to no membership, whose access is the request's.
    /// </remarks>
    /// <exception cref="CallerAccessLoweredException">The caller holds less than the request read; no link is stored.</exception>
    Task<WrappedLinkResult> CreateAsync(
        WrappedLinkKind kind, int year, WrappedSlideKind? slideKind, WrappedLinkUploads uploads, WrappedCaller caller,
        CallerStanding? maker, CancellationToken ct);

    /// <summary>Deletes a link of the request's tenant; false when it has no link of that id. Deleting a deleted link changes nothing.</summary>
    Task<bool> DeleteAsync(Guid id, Guid deletedBy, CancellationToken ct);
}

/// <summary>
/// The tenant's public year-in-review links. A link serves a snapshot the server composes from the caller's own
/// story (<see cref="IWrappedService"/>) and strips (<see cref="WrappedPublicSnapshot"/>) when the link is made; no
/// part of it comes from the request but the two images, which are checked and re-encoded
/// (<see cref="WrappedLinkImages"/>). The browser draws those images from the same composition
/// (<see cref="ComposeAsync"/>), never from the story the person sees.
/// </summary>
/// <remarks>
/// A person has one live link per story and per slide (<c>ux_wrapped_links_live</c>): making it again returns that
/// one, unless the instance kept no copy of its token, when it is replaced, since a create always hands back a URL.
/// The link, its images and its route are written in one transaction, which reads the maker again under their
/// membership lock and counts the tenant's live links under a per-tenant lock, and a delete removes the route and
/// the images and nulls the snapshot in one transaction before evicting the route kept in memory.
/// <para>
/// The referral link is asked for once, when a link is made, and stored, so a public view never reaches the
/// operator. A live link returned without one is asked again, so a failed call does not leave it without one for
/// good. The operator is asked outside any transaction, so its timeout never holds a connection.
/// </para>
/// </remarks>
public sealed class WrappedLinkService(
    IWrappedService wrapped,
    INocturneDbContextFactory contexts,
    ISubjectRepository subjects,
    ITenantAccessor tenant,
    IShareTokenGenerator tokens,
    ISecretEncryptionService secrets,
    IReferralLinkSource referrals,
    TenantClockResolver clock,
    IMemoryCache cache,
    IOptions<BaseDomainOptions> baseDomain,
    TimeProvider time,
    ILogger<WrappedLinkService> logger) : IWrappedLinkService
{
    /// <summary>The most links that work one tenant holds.</summary>
    public const int MaxLiveLinks = 100;

    /// <summary>The largest snapshot one link stores, as UTF-8 JSON.</summary>
    public const int MaxPayloadBytes = 1024 * 1024;

    /// <summary>How long a deleted or expired link stays in the list.</summary>
    public static readonly TimeSpan DeletedRetention = TimeSpan.FromDays(30);

    /// <summary>
    /// Serialises the creates of one tenant, so the count of its live links holds to the insert. Taken after the
    /// maker's membership lock (<c>MembershipLock</c>).
    /// </summary>
    private const int CreateLockClass = 0x4E57_4C4B;

    private const int MaxTokenAttempts = 5;

    public async Task<WrappedLinkList> ListAsync(Guid? caller, CancellationToken ct)
    {
        var now = Now;
        var shownSince = now - DeletedRetention;
        List<LinkRow> rows;
        await using (var db = await contexts.CreateAsync(ct))
        {
            rows = await db.WrappedLinks.AsNoTracking()
                .Where(l => (l.RevokedAt == null && l.ExpiresAt > shownSince) || l.RevokedAt > shownSince)
                .OrderByDescending(l => l.CreatedAt)
                .Select(l => new LinkRow(
                    l.Id, l.Kind, l.Year, l.SlideKind, l.Final, l.TokenEncrypted, l.CreatedAt, l.ExpiresAt, l.RevokedAt,
                    l.CreatedBySubjectId, null, l.ReferralLink != null))
                .ToListAsync(ct);
        }

        var names = (await subjects.GetManyAsync([.. rows.Select(r => r.CreatedBy).Distinct()], ct))
            .ToDictionary(s => s.Id, s => s.Name);
        var zone = (await clock.ResolveAsync(ct)).Zone;
        return new WrappedLinkList
        {
            Links =
            [
                .. rows.Select(r => ToDto(
                    r with { CreatedByName = names.GetValueOrDefault(r.CreatedBy) },
                    r.CreatedBy == caller && r.Works(now) ? Decrypt(r.TokenEncrypted) : null,
                    now,
                    caller,
                    zone)),
            ],
        };
    }

    public async Task<WrappedLinkComposition> ComposeAsync(
        WrappedLinkKind kind, int year, WrappedSlideKind? slideKind, WrappedCaller caller, CancellationToken ct)
    {
        if ((kind == WrappedLinkKind.Card) != slideKind.HasValue)
            throw new ArgumentException("A card link names a slide and a story link does not.", nameof(slideKind));

        var story = await wrapped.GetStoryAsync(year, caller, ct);
        if (story.Reason is { } reason)
            return WrappedLinkComposition.Refused(WrappedLinkProblemCodes.Of(reason));

        var stripped = WrappedPublicSnapshot.Strip(story);
        WrappedPublicCard? card = null;
        if (slideKind is { } cardKind)
        {
            card = WrappedPublicSnapshot.CardOf(stripped, cardKind);
            if (card is null)
                return WrappedLinkComposition.Refused(WrappedLinkProblemCodes.SlideNotInStory);
        }

        var payload = card is null ? WrappedLinkPayload.Write(stripped) : WrappedLinkPayload.Write(card);
        if (Encoding.UTF8.GetByteCount(payload) > MaxPayloadBytes)
            return WrappedLinkComposition.Refused(WrappedLinkProblemCodes.SnapshotTooLarge);

        return new WrappedLinkComposition(story, stripped, card, payload, null);
    }

    public async Task<WrappedLinkResult> CreateAsync(
        WrappedLinkKind kind,
        int year,
        WrappedSlideKind? slideKind,
        WrappedLinkUploads uploads,
        WrappedCaller caller,
        CallerStanding? maker,
        CancellationToken ct)
    {
        var subject = caller.SubjectId ?? throw new InvalidOperationException("A public link is made by a person.");
        var composed = await ComposeAsync(kind, year, slideKind, caller, ct);
        if (composed.Refusal is { } refusal)
            return WrappedLinkResult.Refused(refusal);
        var story = composed.Composed!;

        var key = new LinkKey(subject, year, WrappedLinkMapper.ToColumn(kind), slideKind is { } s ? WrappedLinkMapper.ToColumn(s) : null);
        if (await ReuseAsync(key, ct) is { } live)
            return WrappedLinkResult.Existing(live);

        var card = WrappedLinkImages.Check(uploads.Card, WrappedCardFormat.Card);
        var preview = WrappedLinkImages.Check(uploads.Preview, WrappedCardFormat.Preview);
        if (card is null || preview is null)
            return WrappedLinkResult.Refused(WrappedLinkProblemCodes.InvalidImage);

        var tenantId = tenant.TenantId;
        var referral = await referrals.GetLinkAsync(tenantId, tenant.Context?.Slug ?? string.Empty, ct);
        var now = Now;
        var link = new WrappedLinkEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            CreatedBySubjectId = subject,
            Kind = key.Kind,
            Year = year,
            SlideKind = key.SlideKind,
            Final = story.Final,
            FormatVersion = WrappedLinkEntity.CurrentFormatVersion,
            Payload = composed.Payload,
            ReferralLink = referral,
            CreatedAt = now,
            ExpiresAt = ExpiresAt(year, story.TimeZone),
        };
        link.Images.Add(Image(link, WrappedLinkImageEntity.CardFormat, card));
        link.Images.Add(Image(link, WrappedLinkImageEntity.PreviewFormat, preview));

        string? token;
        try
        {
            await using var unit = await DbUnitOfWork.OpenAsync(contexts, ct);
            token = await unit.CommitAsync(
                async t =>
                {
                    var db = unit.Context;
                    await unit.LockSubjectRowsSharedAsync([subject], t);
                    await unit.LockMembershipAsync(tenantId, subject, t);
                    await TenantMembershipRepository.RequireCallerAsync(unit, tenantId, maker, t);
                    await db.LockForTransactionAsync(CreateLockClass, tenantId, t);
                    if (await db.WrappedLinks.CountAsync(l => l.RevokedAt == null && l.ExpiresAt > now, t) >= MaxLiveLinks)
                        return null;

                    var minted = await UniqueTokenAsync(db, t);
                    link.TokenEncrypted = Encrypt(minted);
                    db.WrappedLinks.Add(link);
                    db.WrappedLinkRoutes.Add(new WrappedLinkRouteEntity
                    {
                        TokenHash = CredentialHash.ShareToken(minted),
                        TenantId = tenantId,
                        LinkId = link.Id,
                        ExpiresAt = link.ExpiresAt,
                    });
                    await db.SaveChangesAsync(t);
                    return minted;
                },
                verifySucceeded: async (minted, t) =>
                    minted is not null && await unit.Context.WrappedLinks.AsNoTracking().AnyAsync(l => l.Id == link.Id, t),
                detachBeforeEachAttempt: e => e is WrappedLinkEntity or WrappedLinkImageEntity or WrappedLinkRouteEntity,
                ct: ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // The same person made the same link at the same time; theirs is the one to hand back.
            if (await ReuseAsync(key, ct) is { } raced)
                return WrappedLinkResult.Existing(raced);
            throw;
        }

        if (token is null)
            return WrappedLinkResult.Refused(WrappedLinkProblemCodes.TooManyLinks);

        return WrappedLinkResult.New(ToDto(
            new LinkRow(link.Id, link.Kind, link.Year, link.SlideKind, link.Final, link.TokenEncrypted, link.CreatedAt,
                link.ExpiresAt, null, subject, await NameOfAsync(subject, ct), referral is not null),
            token,
            now,
            subject,
            (await clock.ResolveAsync(ct)).Zone));
    }

    public async Task<bool> DeleteAsync(Guid id, Guid deletedBy, CancellationToken ct)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(contexts, ct);
        var hashes = await unit.CommitAsync(async t =>
        {
            var link = await unit.Context.WrappedLinks.FirstOrDefaultAsync(l => l.Id == id, t);
            if (link is null)
                return null;
            return await RevokeAsync(unit.Context, link, deletedBy, t);
        }, ct: ct);

        if (hashes is null)
            return false;
        foreach (var hash in hashes)
            WrappedPublicReader.Evict(cache, hash);
        return true;
    }

    private async Task<IReadOnlyList<string>> RevokeAsync(NocturneDbContext db, WrappedLinkEntity link, Guid? by, CancellationToken ct)
    {
        var hashes = await StageRevokeAsync(db, link, by, Now, ct);
        await db.SaveChangesAsync(ct);
        return hashes;
    }

    /// <summary>
    /// Stamps the tracked <paramref name="link"/> revoked by <paramref name="by"/> at <paramref name="now"/> and nulls its
    /// snapshot, for the caller's save, and deletes its images and route at once on <paramref name="db"/>'s open
    /// transaction. Returns the hashes of the routes removed, which the caller evicts
    /// (<see cref="WrappedPublicReader.Evict"/>) once the transaction commits. A revoked link changes nothing.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> StageRevokeAsync(
        NocturneDbContext db, WrappedLinkEntity link, Guid? by, DateTime now, CancellationToken ct)
    {
        if (link.RevokedAt is not null)
            return [];

        var hashes = await db.WrappedLinkRoutes.Where(r => r.LinkId == link.Id).Select(r => r.TokenHash).ToListAsync(ct);
        await db.WrappedLinkImages.Where(i => i.LinkId == link.Id).ExecuteDeleteAsync(ct);
        await db.WrappedLinkRoutes.Where(r => r.LinkId == link.Id).ExecuteDeleteAsync(ct);
        link.RevokedAt = now;
        link.RevokedBySubjectId = by;
        link.Payload = null;
        return hashes;
    }

    /// <summary>
    /// The caller's live link of <paramref name="key"/> when it can be handed back: one that has not expired and
    /// whose token the instance kept. One that cannot is revoked here, so a new one takes its place.
    /// </summary>
    private async Task<WrappedLinkDto?> ReuseAsync(LinkKey key, CancellationToken ct)
    {
        Reuse reuse;
        await using (var unit = await DbUnitOfWork.OpenAsync(contexts, ct))
        {
            reuse = await unit.CommitAsync(async t =>
            {
                var link = await unit.Context.WrappedLinks.FirstOrDefaultAsync(l =>
                    l.CreatedBySubjectId == key.Subject && l.Year == key.Year && l.Kind == key.Kind
                    && l.SlideKind == key.SlideKind && l.RevokedAt == null, t);
                if (link is null)
                    return new Reuse(null, null, []);

                if (link.ExpiresAt > Now && Decrypt(link.TokenEncrypted) is { } token)
                    return new Reuse(link, token, []);

                return new Reuse(null, null, await RevokeAsync(unit.Context, link, key.Subject, t));
            }, ct: ct);
        }

        foreach (var hash in reuse.Hashes)
            WrappedPublicReader.Evict(cache, hash);
        if (reuse is not { Link: { } l, Token: { } liveToken })
            return null;

        var hasReferral = l.ReferralLink is not null || await StoreReferralAsync(l, ct);
        return ToDto(
            new LinkRow(l.Id, l.Kind, l.Year, l.SlideKind, l.Final, l.TokenEncrypted, l.CreatedAt, l.ExpiresAt, null,
                l.CreatedBySubjectId, await NameOfAsync(l.CreatedBySubjectId, ct), hasReferral),
            liveToken,
            Now,
            key.Subject,
            (await clock.ResolveAsync(ct)).Zone);
    }

    /// <summary>
    /// Asks the operator again for the referral link of a live link made without one, and stores it unless one was
    /// stored meanwhile; true when the link has one now.
    /// </summary>
    private async Task<bool> StoreReferralAsync(WrappedLinkEntity link, CancellationToken ct)
    {
        if (await referrals.GetLinkAsync(link.TenantId, tenant.Context?.Slug ?? string.Empty, ct) is not { } referral)
            return false;

        await using var db = await contexts.CreateAsync(ct);
        var row = await db.WrappedLinks.FirstOrDefaultAsync(l => l.Id == link.Id && l.RevokedAt == null, ct);
        if (row is null)
            return false;
        if (row.ReferralLink is null)
        {
            row.ReferralLink = referral;
            await db.SaveChangesAsync(ct);
        }
        return true;
    }

    private sealed record Reuse(WrappedLinkEntity? Link, string? Token, IReadOnlyList<string> Hashes);

    private async Task<string> UniqueTokenAsync(NocturneDbContext db, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxTokenAttempts; attempt++)
        {
            var candidate = tokens.Generate();
            var hash = CredentialHash.ShareToken(candidate);
            if (!await db.WrappedLinkRoutes.AnyAsync(r => r.TokenHash == hash, ct))
                return candidate;
        }

        throw new InvalidOperationException("Unable to generate a unique public link token after several attempts");
    }

    private async Task<string?> NameOfAsync(Guid subject, CancellationToken ct) =>
        (await subjects.GetManyAsync([subject], ct)).FirstOrDefault()?.Name;

    /// <summary>1 February 00:00 after <paramref name="year"/>'s window, in the tenant's zone (UTC without one).</summary>
    public static DateTime ExpiresAt(int year, string? timeZone)
    {
        var local = new DateOnly(year + 1, 2, 1).ToDateTime(TimeOnly.MinValue);
        return timeZone is not null && TimeZoneHelper.TryGetTimeZoneInfoFromId(timeZone, out var zone)
            ? TimeZoneHelper.ConvertTimeToUtc(local, zone)
            : DateTime.SpecifyKind(local, DateTimeKind.Utc);
    }

    private static WrappedLinkImageEntity Image(WrappedLinkEntity link, string format, CheckedWrappedImage image) => new()
    {
        LinkId = link.Id,
        TenantId = link.TenantId,
        Format = format,
        Data = image.Png,
        ContentType = "image/png",
        ByteSize = image.Png.Length,
        Sha256 = image.Sha256,
    };

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    private WrappedLinkDto ToDto(LinkRow row, string? token, DateTime now, Guid? caller, TimeZoneInfo? zone) => new()
    {
        Id = row.Id,
        Kind = WrappedLinkMapper.KindOf(row.Kind),
        Year = row.Year,
        SlideKind = WrappedLinkMapper.SlideKindOf(row.SlideKind),
        Final = row.Final,
        Url = token is null || baseDomain.Value.WrappedOrigin is not { } origin ? null : $"{origin}/{token}",
        CreatedAt = Utc(row.CreatedAt),
        ExpiresAt = Utc(row.ExpiresAt),
        EndsOn = DateOnly.FromDateTime(zone is null ? row.ExpiresAt : TimeZoneInfo.ConvertTimeFromUtc(Utc(row.ExpiresAt).UtcDateTime, zone)),
        RevokedAt = row.RevokedAt is { } revoked ? Utc(revoked) : row.ExpiresAt <= now ? Utc(row.ExpiresAt) : null,
        Expired = row.RevokedAt is { } at ? at >= row.ExpiresAt : row.ExpiresAt <= now,
        CreatedByName = string.IsNullOrWhiteSpace(row.CreatedByName) ? null : row.CreatedByName,
        HasReferral = row.HasReferral,
        IsMine = row.CreatedBy == caller,
    };

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    /// <summary>
    /// Ciphertext of <paramref name="token"/>, or null when it could not be produced; the link is still made, and the
    /// list then shows it without its URL.
    /// </summary>
    private string? Encrypt(string token)
    {
        if (!secrets.IsConfigured)
            return null;
        try
        {
            return secrets.Encrypt(token);
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            return Unkept(ex);
        }
        catch (SecretEncryptionNotConfiguredException ex)
        {
            return Unkept(ex);
        }
    }

    private string? Unkept(Exception ex)
    {
        logger.LogWarning(ex, "Could not keep a recoverable copy of a public year-in-review token");
        return null;
    }

    /// <summary>The token behind <paramref name="encrypted"/>, or null when there is none or it no longer decrypts.</summary>
    private string? Decrypt(string? encrypted) =>
        encrypted is not null && secrets.TryDecrypt(encrypted, out var token) ? token : null;

    private sealed record LinkKey(Guid Subject, int Year, string Kind, string? SlideKind);

    private sealed record LinkRow(
        Guid Id,
        string Kind,
        int Year,
        string? SlideKind,
        bool Final,
        string? TokenEncrypted,
        DateTime CreatedAt,
        DateTime ExpiresAt,
        DateTime? RevokedAt,
        Guid CreatedBy,
        string? CreatedByName,
        bool HasReferral)
    {
        public bool Works(DateTime now) => RevokedAt is null && ExpiresAt > now;
    }
}
