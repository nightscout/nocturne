using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Nocturne.API.Multitenancy;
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

public interface IWrappedLinkService
{
    /// <summary>
    /// Every link of the request's tenant, newest first, including links deleted in the last
    /// <see cref="WrappedLinkService.DeletedRetention"/>; those <paramref name="caller"/> made are marked theirs.
    /// </summary>
    Task<WrappedLinkList> ListAsync(Guid? caller, CancellationToken ct);

    /// <summary>
    /// Makes a public link to the caller's own story of <paramref name="year"/>, or to its <paramref name="slideKind"/>
    /// card, or returns the caller's link to it that still works.
    /// </summary>
    Task<WrappedLinkResult> CreateAsync(
        WrappedLinkKind kind, int year, WrappedSlideKind? slideKind, WrappedLinkUploads uploads, WrappedCaller caller, CancellationToken ct);

    /// <summary>Deletes a link of the request's tenant; false when it has no link of that id. Deleting a deleted link changes nothing.</summary>
    Task<bool> DeleteAsync(Guid id, Guid deletedBy, CancellationToken ct);
}

/// <summary>
/// The tenant's public year-in-review links. A link serves a snapshot the server composes from the caller's own
/// story (<see cref="IWrappedService"/>) and strips (<see cref="WrappedPublicSnapshot"/>) when the link is made; no
/// part of it comes from the request but the two images, which are checked and re-encoded
/// (<see cref="WrappedLinkImages"/>).
/// </summary>
/// <remarks>
/// A person has one live link per story and per slide (<c>ux_wrapped_links_live</c>): making it again returns that
/// one, unless the instance kept no copy of its token, when it is replaced, since a create always hands back a URL.
/// The link, its images and its route are written in one save, and a delete removes the route and the images and
/// nulls the snapshot in one transaction before evicting the route kept in memory.
/// <para>
/// The referral link is asked for once, when a link is made, and stored, so a public view never reaches the
/// operator. A live link returned without one is asked again, so a failed call does not leave it without one for
/// good.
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
        return new WrappedLinkList
        {
            Links =
            [
                .. rows.Select(r => ToDto(
                    r with { CreatedByName = names.GetValueOrDefault(r.CreatedBy) },
                    r.Works(now) ? Decrypt(r.TokenEncrypted) : null,
                    now,
                    caller)),
            ],
        };
    }

    public async Task<WrappedLinkResult> CreateAsync(
        WrappedLinkKind kind,
        int year,
        WrappedSlideKind? slideKind,
        WrappedLinkUploads uploads,
        WrappedCaller caller,
        CancellationToken ct)
    {
        var subject = caller.SubjectId ?? throw new InvalidOperationException("A public link is made by a person.");
        if ((kind == WrappedLinkKind.Card) != slideKind.HasValue)
            throw new ArgumentException("A card link names a slide and a story link does not.", nameof(slideKind));

        var story = await wrapped.GetStoryAsync(year, caller, ct);
        if (story.Reason is { } reason)
            return WrappedLinkResult.Refused(WrappedLinkProblemCodes.Of(reason));

        var key = new LinkKey(subject, year, WrappedLinkMapper.ToColumn(kind), slideKind is { } s ? WrappedLinkMapper.ToColumn(s) : null);
        if (await ReuseAsync(key, ct) is { } live)
            return WrappedLinkResult.Existing(live);

        var card = WrappedLinkImages.Check(uploads.Card, WrappedCardFormat.Card);
        var preview = WrappedLinkImages.Check(uploads.Preview, WrappedCardFormat.Preview);
        if (card is null || preview is null)
            return WrappedLinkResult.Refused(WrappedLinkProblemCodes.InvalidImage);

        string payload;
        if (kind == WrappedLinkKind.Story)
            payload = WrappedLinkPayload.Write(WrappedPublicSnapshot.Strip(story));
        else if (WrappedPublicSnapshot.Card(story, slideKind!.Value) is { } publicCard)
            payload = WrappedLinkPayload.Write(publicCard);
        else
            return WrappedLinkResult.Refused(WrappedLinkProblemCodes.SlideNotInStory);
        if (Encoding.UTF8.GetByteCount(payload) > MaxPayloadBytes)
            return WrappedLinkResult.Refused(WrappedLinkProblemCodes.SnapshotTooLarge);

        await using var db = await contexts.CreateAsync(ct);
        var now = Now;
        if (await db.WrappedLinks.CountAsync(l => l.RevokedAt == null && l.ExpiresAt > now, ct) >= MaxLiveLinks)
            return WrappedLinkResult.Refused(WrappedLinkProblemCodes.TooManyLinks);

        var tenantId = tenant.TenantId;
        var referral = await referrals.GetLinkAsync(tenantId, tenant.Context?.Slug ?? string.Empty, ct);
        var token = await UniqueTokenAsync(db, ct);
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
            Payload = payload,
            ReferralLink = referral,
            TokenEncrypted = Encrypt(token),
            CreatedAt = now,
            ExpiresAt = ExpiresAt(year, story.TimeZone),
        };
        link.Images.Add(Image(link, WrappedLinkImageEntity.CardFormat, card));
        link.Images.Add(Image(link, WrappedLinkImageEntity.PreviewFormat, preview));
        db.WrappedLinks.Add(link);
        db.WrappedLinkRoutes.Add(new WrappedLinkRouteEntity
        {
            TokenHash = CredentialHash.ShareToken(token),
            TenantId = tenantId,
            LinkId = link.Id,
            ExpiresAt = link.ExpiresAt,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // The same person made the same link at the same time; theirs is the one to hand back.
            if (await ReuseAsync(key, ct) is { } raced)
                return WrappedLinkResult.Existing(raced);
            throw;
        }

        return WrappedLinkResult.New(ToDto(
            new LinkRow(link.Id, link.Kind, link.Year, link.SlideKind, link.Final, link.TokenEncrypted, link.CreatedAt,
                link.ExpiresAt, null, subject, await NameOfAsync(subject, ct), referral is not null),
            token,
            now,
            subject));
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

    /// <summary>
    /// Stamps <paramref name="link"/> revoked, nulls its snapshot and deletes its images and route, on
    /// <paramref name="db"/>'s open transaction; returns the hashes of the routes removed.
    /// </summary>
    private async Task<IReadOnlyList<string>> RevokeAsync(NocturneDbContext db, WrappedLinkEntity link, Guid? by, CancellationToken ct)
    {
        if (link.RevokedAt is not null)
            return [];

        var hashes = await db.WrappedLinkRoutes.Where(r => r.LinkId == link.Id).Select(r => r.TokenHash).ToListAsync(ct);
        await db.WrappedLinkImages.Where(i => i.LinkId == link.Id).ExecuteDeleteAsync(ct);
        await db.WrappedLinkRoutes.Where(r => r.LinkId == link.Id).ExecuteDeleteAsync(ct);
        link.RevokedAt = Now;
        link.RevokedBySubjectId = by;
        link.Payload = null;
        await db.SaveChangesAsync(ct);
        return hashes;
    }

    /// <summary>
    /// The caller's live link of <paramref name="key"/> when it can be handed back: one that has not expired and
    /// whose token the instance kept. One that cannot is revoked here, so a new one takes its place.
    /// </summary>
    private async Task<WrappedLinkDto?> ReuseAsync(LinkKey key, CancellationToken ct)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(contexts, ct);
        var reuse = await unit.CommitAsync(async t =>
        {
            var link = await unit.Context.WrappedLinks.FirstOrDefaultAsync(l =>
                l.CreatedBySubjectId == key.Subject && l.Year == key.Year && l.Kind == key.Kind
                && l.SlideKind == key.SlideKind && l.RevokedAt == null, t);
            if (link is null)
                return new Reuse(null, null, []);

            if (link.ExpiresAt > Now && Decrypt(link.TokenEncrypted) is { } token)
            {
                if (link.ReferralLink is null
                    && await referrals.GetLinkAsync(link.TenantId, tenant.Context?.Slug ?? string.Empty, t) is { } referral)
                {
                    link.ReferralLink = referral;
                    await unit.Context.SaveChangesAsync(t);
                }
                return new Reuse(link, token, []);
            }

            return new Reuse(null, null, await RevokeAsync(unit.Context, link, key.Subject, t));
        }, ct: ct);

        foreach (var hash in reuse.Hashes)
            WrappedPublicReader.Evict(cache, hash);
        if (reuse is not { Link: { } l, Token: { } token })
            return null;

        return ToDto(
            new LinkRow(l.Id, l.Kind, l.Year, l.SlideKind, l.Final, l.TokenEncrypted, l.CreatedAt, l.ExpiresAt, null,
                l.CreatedBySubjectId, await NameOfAsync(l.CreatedBySubjectId, ct), l.ReferralLink is not null),
            token,
            Now,
            key.Subject);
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

    private WrappedLinkDto ToDto(LinkRow row, string? token, DateTime now, Guid? caller) => new()
    {
        Id = row.Id,
        Kind = WrappedLinkMapper.KindOf(row.Kind),
        Year = row.Year,
        SlideKind = WrappedLinkMapper.SlideKindOf(row.SlideKind),
        Final = row.Final,
        Url = token is null ? null : $"https://{SubdomainParser.WrappedHostLabel}.{baseDomain.Value.BaseDomain}/{token}",
        CreatedAt = Utc(row.CreatedAt),
        ExpiresAt = Utc(row.ExpiresAt),
        RevokedAt = row.RevokedAt is { } revoked ? Utc(revoked) : row.ExpiresAt <= now ? Utc(row.ExpiresAt) : null,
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
        encrypted is not null && secrets.CanDecrypt(encrypted) ? secrets.Decrypt(encrypted) : null;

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
