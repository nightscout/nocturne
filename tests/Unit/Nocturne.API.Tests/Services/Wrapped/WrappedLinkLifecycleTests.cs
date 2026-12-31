using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.Wrapped;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Wrapped;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using SkiaSharp;

namespace Nocturne.API.Tests.Services.Wrapped;

/// <summary>
/// A public link from create to purge, over SQLite: what the public read serves, the live link handed back, a
/// delete that stops the read at once, expiry and the purge.
/// </summary>
[Trait("Category", "Unit")]
public sealed class WrappedLinkLifecycleTests : IDisposable
{
    private delegate bool TryDecryptCall(string? ciphertext, out string? plaintext);

    private static readonly Guid Tenant = Guid.CreateVersion7();
    private static readonly DateTime ExpiresAtUtc = new(2027, 1, 31, 13, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant);
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero));
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Mock<IWrappedService> _wrapped = new();
    private readonly Mock<IReferralLinkSource> _referrals = new();

    private readonly Mock<ISecretEncryptionService> _secrets = new();
    private readonly Guid _subject = Guid.CreateVersion7();

    private static readonly byte[] CardPng = Png(1080, 1350);
    private static readonly byte[] PreviewPng = Png(1200, 630);

    public WrappedLinkLifecycleTests()
    {
        using (var db = _db.CreateContext())
        {
            db.Subjects.Add(new SubjectEntity { Id = _subject, Name = "Alex" });
            db.SaveChanges();
        }

        _wrapped.Setup(w => w.GetStoryAsync(2026, It.IsAny<WrappedCaller>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WrappedTestStories.Full());
        _secrets.SetupGet(s => s.IsConfigured).Returns(true);
        _secrets.Setup(s => s.Encrypt(It.IsAny<string>())).Returns((string t) => "enc:" + t);
        string? plaintext;
        _secrets.Setup(s => s.TryDecrypt(It.IsAny<string?>(), out plaintext)).Returns(new TryDecryptCall((string? c, out string? p) =>
        {
            p = string.IsNullOrEmpty(c) ? string.Empty
                : c.StartsWith("enc:", StringComparison.Ordinal) ? c[4..]
                : null;
            return p is not null;
        }));
    }

    public void Dispose()
    {
        _cache.Dispose();
        _db.Dispose();
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.MidnightBlue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private INocturneDbContextFactory Contexts() => _db.CreateContext().AsFactory();

    private INocturneDbContextFactory Contexts(FirstTransactionFault fault) => new SuppliedContextFactory(
        () => new NocturneDbContext(TransactionFaultOptions.RetryingSqlite(_db.Connection, fault)) { TenantId = Tenant });

    private WrappedLinkService Service(FirstTransactionFault? fault = null) => new(
        _wrapped.Object,
        fault is null ? Contexts() : Contexts(fault),
        new SubjectRepository(Contexts(), AccountLinkRoutes.Off, time: TimeProvider.System),
        SettableTenantAccessor.Resolved(Tenant, slug: "test"),
        new ShareTokenGenerator(),
        _secrets.Object,
        _referrals.Object,
        Clock(),
        _cache,
        Options.Create(new BaseDomainOptions { BaseDomain = "nocturne.run:8443" }),
        _time,
        NullLogger<WrappedLinkService>.Instance);

    private static TenantClockResolver Clock()
    {
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("Australia/Sydney");
        return new TenantClockResolver(
            therapy.Object, new CategoryReadContext(), new ShareClockDouble(therapy.Object), NullLogger<TenantClockResolver>.Instance);
    }

    private WrappedPublicReader Reader() => new(
        _db.CreateContext(Guid.Empty).AsFactory(), new TenantRepository(_db.CreateContext(Guid.Empty).AsFactory()), _cache, _time);

    private async Task PauseAsync(Guid subject, DateTime? pausedAt)
    {
        await using var db = _db.CreateContext();
        var member = await db.TenantMembers.FirstOrDefaultAsync(m => m.SubjectId == subject);
        if (member is null)
        {
            member = new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = Tenant, SubjectId = subject };
            db.TenantMembers.Add(member);
        }

        member.PausedAt = pausedAt;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_link_serves_neither_its_snapshot_nor_its_images_while_its_maker_is_paused_and_serves_them_again_after()
    {
        var token = TokenOf((await CreateStoryAsync()).Link!);
        await PauseAsync(_subject, pausedAt: null);
        (await Reader().ReadAsync(token, CancellationToken.None)).Should().NotBeNull("a member who is not paused stops nothing");
        var image = (await Reader().ReadImageAsync(token, WrappedCardFormat.Card, [], CancellationToken.None))!;

        await PauseAsync(_subject, _time.GetUtcNow().UtcDateTime);

        (await Reader().ReadAsync(token, CancellationToken.None)).Should().BeNull();
        (await Reader().ReadImageAsync(token, WrappedCardFormat.Card, [], CancellationToken.None)).Should().BeNull();
        (await Reader().ReadImageAsync(token, WrappedCardFormat.Card, [image.Sha256], CancellationToken.None)).Should().BeNull();

        await PauseAsync(_subject, pausedAt: null);

        (await Reader().ReadAsync(token, CancellationToken.None)).Should().NotBeNull();
        (await Reader().ReadImageAsync(token, WrappedCardFormat.Card, [], CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_link_goes_on_while_another_member_is_paused_or_its_maker_is_no_member()
    {
        var token = TokenOf((await CreateStoryAsync()).Link!);
        var other = Guid.CreateVersion7();
        await using (var db = _db.CreateContext())
        {
            db.Subjects.Add(new SubjectEntity { Id = other, Name = "Sam" });
            await db.SaveChangesAsync();
        }

        await PauseAsync(other, _time.GetUtcNow().UtcDateTime);

        (await Reader().ReadAsync(token, CancellationToken.None)).Should().NotBeNull();
    }

    /// <summary>The public controller over <see cref="Reader"/>, on the wrapped host unless <paramref name="wrappedHost"/> is false.</summary>
    private WrappedPublicController Public(bool wrappedHost = true, string? ifNoneMatch = null)
    {
        var http = new DefaultHttpContext();
        if (wrappedHost)
            http.SetWrappedPublicAccess();
        if (ifNoneMatch is not null)
            http.Request.Headers.IfNoneMatch = ifNoneMatch;
        return new WrappedPublicController(Reader()) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private WrappedCaller Caller() => new(_subject, new HashSet<string> { Scope.ReportsRead, Scope.GlucoseRead }, true, false);

    private Task<WrappedLinkResult> CreateStoryAsync(byte[]? card = null) => Service().CreateAsync(
        WrappedLinkKind.Story, 2026, null, new WrappedLinkUploads(card ?? CardPng, PreviewPng), Caller(), maker: null, CancellationToken.None);

    private static string TokenOf(WrappedLinkDto link) => link.Url!.Split('/')[^1];

    private async Task PurgeAsync(FirstTransactionFault? fault = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(fault is null ? Contexts() : Contexts(fault))
            .AddSingleton<IMemoryCache>(_cache)
            .BuildServiceProvider();
        await new WrappedLinkPurgeJob(NullLogger<WrappedLinkPurgeJob>.Instance).RunAsync(
            new JobRun(new TenantContext(Tenant, "test", "Test", true, false), null, 0, services, _time.GetUtcNow()),
            CancellationToken.None);
    }

    [Fact]
    public async Task ANewLinkServesTheStrippedStoryAndItsImages()
    {
        var result = await CreateStoryAsync();

        result.Created.Should().BeTrue();
        var link = result.Link!;
        link.IsMine.Should().BeTrue();
        link.Url.Should().MatchRegex("^https://wrapped\\.nocturne\\.run:8443/[0-9a-z]{16}$");
        link.ExpiresAt.Should().Be(new DateTimeOffset(ExpiresAtUtc));
        link.EndsOn.Should().Be(new DateOnly(2027, 2, 1), "the link ends at midnight in the tenant's zone");
        link.Expired.Should().BeFalse();
        link.CreatedByName.Should().Be("Alex");

        var served = await Reader().ReadAsync(TokenOf(link), CancellationToken.None);
        served!.Kind.Should().Be(WrappedLinkKind.Story);
        served.Story!.TimeZone.Should().BeNull();
        served.Story.Slides.Select(s => s.Kind).Should().NotContain(WrappedSlideKind.TimeZones);
        served.Story.Slides.Single(s => s.Kind == WrappedSlideKind.Crew).Crew!.People.Should().BeEmpty();

        var image = await Reader().ReadImageAsync(TokenOf(link), WrappedCardFormat.Card, [], CancellationToken.None);
        image!.ContentType.Should().Be("image/png");
        image.Data.Should().NotBeNull();

        var again = await Reader().ReadImageAsync(TokenOf(link), WrappedCardFormat.Card, [image.Sha256], CancellationToken.None);
        again!.Sha256.Should().Be(image.Sha256);
        again.Data.Should().BeNull();
    }

    [Fact]
    public async Task MakingTheSameLinkAgainHandsBackTheLiveOneWithoutCheckingTheUploads()
    {
        var first = (await CreateStoryAsync()).Link!;

        var second = await CreateStoryAsync(card: [1, 2, 3]);

        second.Created.Should().BeFalse();
        second.Link!.Id.Should().Be(first.Id);
        second.Link.IsMine.Should().BeTrue();
        second.Link.Url.Should().Be(first.Url);
    }

    [Fact]
    public async Task ALiveLinkWithoutAReferralAsksForItAgain()
    {
        var first = (await CreateStoryAsync()).Link!;
        first.HasReferral.Should().BeFalse();
        _referrals.Setup(r => r.GetLinkAsync(Tenant, "test", It.IsAny<CancellationToken>())).ReturnsAsync("https://nocturne.run/r/abc");

        var second = (await CreateStoryAsync()).Link!;

        second.HasReferral.Should().BeTrue();
        (await Reader().ReadAsync(TokenOf(first), CancellationToken.None))!.ReferralLink.Should().Be("https://nocturne.run/r/abc");
    }

    [Fact]
    public async Task ARevokeStopsTheReadAtOnceEvenWithTheRouteKept()
    {
        var link = (await CreateStoryAsync()).Link!;
        (await Reader().ReadAsync(TokenOf(link), CancellationToken.None)).Should().NotBeNull();
        await using (var db = _db.CreateContext())
        {
            // A revoke alone: the payload, the images, the route row and the kept route all stay.
            (await db.WrappedLinks.SingleAsync()).RevokedAt = _time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();
        }

        (await Reader().ReadAsync(TokenOf(link), CancellationToken.None)).Should().BeNull();
        (await Reader().ReadImageAsync(TokenOf(link), WrappedCardFormat.Preview, [], CancellationToken.None)).Should().BeNull();
        await using var check = _db.CreateContext();
        (await check.WrappedLinkImages.CountAsync()).Should().Be(2);
        (await check.WrappedLinkRoutes.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ADeactivatedTenantStopsTheReadAtOnceEvenWithTheRouteKept()
    {
        var link = (await CreateStoryAsync()).Link!;
        (await Reader().ReadAsync(TokenOf(link), CancellationToken.None)).Should().NotBeNull();
        await using (var db = _db.CreateContext())
        {
            (await db.Tenants.SingleAsync(t => t.Id == Tenant)).IsActive = false;
            await db.SaveChangesAsync();
        }

        (await Reader().ReadAsync(TokenOf(link), CancellationToken.None)).Should().BeNull();
        (await Reader().ReadImageAsync(TokenOf(link), WrappedCardFormat.Preview, [], CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ARouteEvictedWhileItIsReadIsNotKept()
    {
        var link = (await CreateStoryAsync()).Link!;
        var platform = _db.CreateContext(Guid.Empty).AsFactory();
        var contexts = new Mock<INocturneDbContextFactory>();
        contexts.Setup(c => c.CreatePlatformAsync(It.IsAny<CancellationToken>())).Returns((CancellationToken ct) =>
        {
            WrappedPublicReader.Evict(_cache, CredentialHash.ShareToken(TokenOf(link)));
            return platform.CreatePlatformAsync(ct);
        });
        contexts.Setup(c => c.CreateSystemPinnedAsync(Tenant, It.IsAny<CancellationToken>()))
            .Returns((Guid tenant, CancellationToken ct) => platform.CreateSystemPinnedAsync(tenant, ct));
        var reader = new WrappedPublicReader(contexts.Object, new TenantRepository(platform), _cache, _time);

        (await reader.ReadAsync(TokenOf(link), CancellationToken.None)).Should().NotBeNull();
        await reader.ReadAsync(TokenOf(link), CancellationToken.None);

        contexts.Verify(c => c.CreatePlatformAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ADeleteStopsTheReadAndForgetsThePayloadTheImagesAndTheRoute()
    {
        var link = (await CreateStoryAsync()).Link!;
        (await Reader().ReadAsync(TokenOf(link), CancellationToken.None)).Should().NotBeNull();

        (await Service().DeleteAsync(link.Id, _subject, CancellationToken.None)).Should().BeTrue();

        (await Reader().ReadAsync(TokenOf(link), CancellationToken.None)).Should().BeNull();
        (await Reader().ReadImageAsync(TokenOf(link), WrappedCardFormat.Preview, [], CancellationToken.None)).Should().BeNull();
        var listed = (await Service().ListAsync(_subject, CancellationToken.None)).Links.Single();
        listed.RevokedAt.Should().NotBeNull();
        listed.Expired.Should().BeFalse("someone deleted it");
        listed.Url.Should().BeNull();
        await using var db = _db.CreateContext();
        (await db.WrappedLinks.SingleAsync()).Payload.Should().BeNull();
        (await db.WrappedLinkImages.CountAsync()).Should().Be(0);
        (await db.WrappedLinkRoutes.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task TheListMarksOnlyTheCallersOwnLinks()
    {
        await CreateStoryAsync();

        (await Service().ListAsync(_subject, CancellationToken.None)).Links.Single().IsMine.Should().BeTrue();
        (await Service().ListAsync(Guid.CreateVersion7(), CancellationToken.None)).Links.Single().IsMine.Should().BeFalse();
        (await Service().ListAsync(null, CancellationToken.None)).Links.Single().IsMine.Should().BeFalse();
    }

    [Fact]
    public async Task OnlyItsMakerIsGivenTheUrl()
    {
        var made = (await CreateStoryAsync()).Link!;

        (await Service().ListAsync(_subject, CancellationToken.None)).Links.Single().Url.Should().Be(made.Url);
        var other = (await Service().ListAsync(Guid.CreateVersion7(), CancellationToken.None)).Links.Single();
        other.Url.Should().BeNull();
        other.Id.Should().Be(made.Id);
        (await Service().ListAsync(null, CancellationToken.None)).Links.Single().Url.Should().BeNull();
    }

    [Fact]
    public async Task ALinkWithNoStoredCopyOfItsTokenListsWithoutAUrl()
    {
        await CreateStoryAsync();
        await using (var db = _db.CreateContext())
        {
            await db.WrappedLinks.ExecuteUpdateAsync(s => s.SetProperty(l => l.TokenEncrypted, (string?)null));
        }

        (await Service().ListAsync(_subject, CancellationToken.None)).Links.Single().Url.Should().BeNull();
    }

    [Fact]
    public async Task ADeletedLinkIsReplacedByANewOne()
    {
        var first = (await CreateStoryAsync()).Link!;
        await Service().DeleteAsync(first.Id, _subject, CancellationToken.None);

        var second = await CreateStoryAsync();

        second.Created.Should().BeTrue();
        second.Link!.Url.Should().NotBe(first.Url);
    }

    [Fact]
    public async Task WithNoKeptTokenALiveLinkIsReplacedSoTheCreateCanHandBackAUrl()
    {
        _secrets.SetupGet(s => s.IsConfigured).Returns(false);
        var first = (await CreateStoryAsync()).Link!;

        var second = await CreateStoryAsync();

        second.Created.Should().BeTrue();
        (await Reader().ReadAsync(TokenOf(first), CancellationToken.None)).Should().BeNull();
        (await Reader().ReadAsync(TokenOf(second.Link!), CancellationToken.None)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARouteWhoseRemovalLandedAndThrewIsNoLongerCached(bool purges)
    {
        var link = (await CreateStoryAsync()).Link!;
        (await Reader().ReadAsync(TokenOf(link), CancellationToken.None)).Should().NotBeNull();
        _cache.Count.Should().Be(1, "the read cached the route");
        var fault = TransactionFaultOptions.LandedCommitThrows();
        if (purges)
            _time.SetUtcNow(new DateTimeOffset(ExpiresAtUtc.AddDays(1)));

        var remove = purges
            ? () => PurgeAsync(fault)
            : (Func<Task>)(() => Service(fault).DeleteAsync(link.Id, _subject, CancellationToken.None));

        await remove.Should().ThrowAsync<IOException>();
        fault.Fired.Should().BeTrue();
        _cache.Count.Should().Be(0);
    }

    [Fact]
    public async Task AnExpiredLinkServesNothingIsEndedByThePurgeAndForgottenLater()
    {
        var link = (await CreateStoryAsync()).Link!;
        await Reader().ReadAsync(TokenOf(link), CancellationToken.None);

        _time.SetUtcNow(new DateTimeOffset(ExpiresAtUtc).AddMinutes(1));
        (await Reader().ReadAsync(TokenOf(link), CancellationToken.None)).Should().BeNull();

        await PurgeAsync();
        await using (var db = _db.CreateContext())
        {
            var row = await db.WrappedLinks.SingleAsync();
            row.RevokedAt.Should().Be(ExpiresAtUtc);
            row.Payload.Should().BeNull();
            (await db.WrappedLinkImages.CountAsync()).Should().Be(0);
            (await db.WrappedLinkRoutes.CountAsync()).Should().Be(0);
        }

        var ended = (await Service().ListAsync(_subject, CancellationToken.None)).Links.Should().ContainSingle().Subject;
        ended.Expired.Should().BeTrue("nobody deleted it");
        ended.EndsOn.Should().Be(new DateOnly(2027, 2, 1));

        _time.Advance(WrappedLinkService.DeletedRetention + TimeSpan.FromHours(1));
        await PurgeAsync();
        await using (var db = _db.CreateContext())
            (await db.WrappedLinks.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task ACardOfASlideTheStoryLacksIsRefused()
    {
        var result = await Service().CreateAsync(
            WrappedLinkKind.Card, 2026, WrappedSlideKind.BestDay, new WrappedLinkUploads(CardPng, PreviewPng), Caller(),
            maker: null, CancellationToken.None);

        result.Refusal.Should().Be(WrappedLinkProblemCodes.SlideNotInStory);
    }

    [Fact]
    public async Task ACardServesItsSlideAlone()
    {
        var result = await Service().CreateAsync(
            WrappedLinkKind.Card, 2026, WrappedSlideKind.Crew, new WrappedLinkUploads(CardPng, PreviewPng), Caller(),
            maker: null, CancellationToken.None);

        var served = await Reader().ReadAsync(TokenOf(result.Link!), CancellationToken.None);
        served!.Story.Should().BeNull();
        served.Card!.Slide.Kind.Should().Be(WrappedSlideKind.Crew);
        served.Card.Slide.Crew!.Hero.Should().BeNull();
    }

    [Fact]
    public async Task AnImageThatIsNotThePngAskedForIsRefused()
    {
        var result = await CreateStoryAsync(card: PreviewPng);

        result.Refusal.Should().Be(WrappedLinkProblemCodes.InvalidImage);
        await using var db = _db.CreateContext();
        (await db.WrappedLinks.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AStoryWithNoDataIsRefusedWithItsReason()
    {
        _wrapped.Setup(w => w.GetStoryAsync(2026, It.IsAny<WrappedCaller>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WrappedStory { Year = 2026, Reason = WrappedUnavailableReason.NotEnoughData });

        var result = await CreateStoryAsync();

        result.Refusal.Should().Be(WrappedLinkProblemCodes.NotEnoughData);
    }

    [Fact]
    public async Task ALinkOfADeactivatedTenantServesNothing()
    {
        var link = (await CreateStoryAsync()).Link!;
        await using (var db = _db.CreateContext())
        {
            (await db.Tenants.SingleAsync(t => t.Id == Tenant)).IsActive = false;
            await db.SaveChangesAsync();
        }

        (await Reader().ReadAsync(TokenOf(link), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task AMalformedTokenIsNotLookedUp()
    {
        // Strict mocks: any read of the database or the tenants throws.
        var reader = new WrappedPublicReader(
            new Mock<INocturneDbContextFactory>(MockBehavior.Strict).Object,
            new Mock<ITenantRepository>(MockBehavior.Strict).Object, _cache, _time);

        (await reader.ReadAsync("not-a-token!", CancellationToken.None)).Should().BeNull();
        (await reader.ReadAsync("ilou0000ilou0000", CancellationToken.None)).Should().BeNull();
        (await reader.ReadImageAsync("short", WrappedCardFormat.Card, [], CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task ThePublicSnapshotIsServedNoStoreAndUnindexed()
    {
        var link = (await CreateStoryAsync()).Link!;
        var controller = Public();

        var result = await controller.GetPublicLink(TokenOf(link));

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WrappedPublicLink>()
            .Which.Story.Should().NotBeNull();
        typeof(WrappedPublicLink).GetProperties().Select(p => p.Name).Should().NotContain("ExpiresAt");
        controller.Response.Headers.CacheControl.ToString().Should().Be("private, no-store");
        controller.Response.Headers["X-Robots-Tag"].ToString().Should().Be(WrappedPublicController.RobotsTag);
    }

    [Fact]
    public async Task AnImageIsPublicWithItsHashAsTheETagAndA304ForThatTag()
    {
        var link = (await CreateStoryAsync()).Link!;
        var first = Public();

        var image = (await first.GetImage(TokenOf(link), WrappedCardFormat.Card)).Should().BeOfType<FileContentResult>().Subject;

        image.ContentType.Should().Be("image/png");
        first.Response.Headers.CacheControl.ToString().Should().Be(WrappedPublicController.ImageCacheControl);
        first.Response.Headers["X-Robots-Tag"].ToString().Should().Be(WrappedPublicController.RobotsTag);
        var etag = first.Response.Headers.ETag.ToString();
        etag.Should().MatchRegex("^\"[0-9a-f]{64}\"$");

        foreach (var tag in new[] { etag, "W/" + etag, "\"other\", " + etag })
        {
            var again = Public(ifNoneMatch: tag);
            (await again.GetImage(TokenOf(link), WrappedCardFormat.Card)).Should().BeOfType<StatusCodeResult>()
                .Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);
            again.Response.Headers.ETag.ToString().Should().Be(etag);
        }

        (await Public(ifNoneMatch: "\"other\"").GetImage(TokenOf(link), WrappedCardFormat.Card)).Should().BeOfType<FileContentResult>();
    }

    [Fact]
    public async Task EveryMissIsTheSameEmptyNoStore404()
    {
        var link = (await CreateStoryAsync()).Link!;
        var deleted = (await Service().CreateAsync(
            WrappedLinkKind.Card, 2026, WrappedSlideKind.Crew, new WrappedLinkUploads(CardPng, PreviewPng), Caller(),
            maker: null, CancellationToken.None)).Link!;
        await Service().DeleteAsync(deleted.Id, _subject, CancellationToken.None);

        var misses = new (string Token, bool WrappedHost)[]
        {
            ("not-a-token!", true),
            ("abcdefgh23456789", true),
            (TokenOf(deleted), true),
            (TokenOf(link), false),
        };
        foreach (var (token, wrappedHost) in misses)
        {
            var read = Public(wrappedHost);
            (await read.GetPublicLink(token)).Result.Should().BeOfType<EmptyResult>();
            read.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
            read.Response.Headers.CacheControl.ToString().Should().Be("private, no-store");
            read.Response.Headers.ContainsKey("X-Robots-Tag").Should().BeFalse();

            var image = Public(wrappedHost);
            (await image.GetImage(token, WrappedCardFormat.Preview)).Should().BeOfType<EmptyResult>();
            image.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
            image.Response.Headers.CacheControl.ToString().Should().Be("private, no-store");
            image.Response.Headers.ContainsKey("ETag").Should().BeFalse();
        }
    }

    [Fact]
    public void AnImageAnswersAHead() =>
        typeof(WrappedPublicController).GetMethod(nameof(WrappedPublicController.GetImage))!
            .GetCustomAttributes(typeof(HttpHeadAttribute), false).Should().ContainSingle();
}
