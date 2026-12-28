using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Controllers.V4.Wrapped;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Identity;
using Nocturne.API.Tests.Services.Wrapped;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.Wrapped;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using SkiaSharp;

namespace Nocturne.API.Tests.Controllers.V4.Identity;

/// <summary>
/// A member's recovery code, a guest link and a year-in-review link are decided on what their maker holds under the
/// locks of the transaction that stores them, on PostgreSQL under the runtime role: each race queues the other change
/// and then the maker's request at a held lock before either can run.
/// </summary>
[Trait("Category", "Integration")]
public class MakersDecideUnderLocksPostgresTests(MakersDecideUnderLocksPostgresTests.Database database)
    : IClassFixture<MakersDecideUnderLocksPostgresTests.Database>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>What the caller holds: enough for all three, without the site settings, which exempt from the 24-hour limit.</summary>
    private static readonly string[] Held =
    [
        Scope.MembersManage, Scope.SharingGuest, Scope.SharingManage, Scope.ReportsRead, Scope.GlucoseRead, Scope.TreatmentsRead,
    ];

    private static readonly byte[] CardPng = Png(1080, 1350);
    private static readonly byte[] PreviewPng = Png(1200, 630);

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public sealed class Database() : MigratedDatabase("makers_under_locks");

    /// <param name="Member">A member with no way to sign in.</param>
    private sealed record Site(Guid Tenant, Guid Caller, Guid Member);

    /// <summary>What the makers' requests connect through; the test's own reads and held locks use the fixture's.</summary>
    private string _connection = database.AppConnectionString;

    private SuppliedContextFactory Contexts(Guid tenant, FirstTransactionFault? fault = null) => new(() => fault is null
        ? TestContexts.Context(_connection, tenant)
        : TestContexts.Context(
            _connection, tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d))));

    private TenantMembershipRepository Members(Guid tenant) => new(Contexts(tenant), AccountLinkRoutes.Off);

    private async Task<Site> SeedAsync(string slug, bool limited = false)
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant, $"{slug}-{tenant:N}", "makers-under-locks");
        var members = Members(tenant);
        await members.SeedRolesAsync(tenant, Ct);
        var subjects = new SubjectRepository(Contexts(Guid.Empty), AccountLinkRoutes.Off, time: TimeProvider.System);
        var site = new Site(
            tenant,
            await subjects.CreateAsync(new NewSubject($"{slug}-caller"), Ct),
            await subjects.CreateAsync(new NewSubject($"{slug}-member"), Ct));
        await JoinAsync(site.Caller, Held);
        await JoinAsync(site.Member, [Scope.GlucoseRead]);
        return site;

        async Task JoinAsync(Guid subject, string[] permissions) =>
            (await members.AddMemberAsync(
                new NewTenantMember(tenant, subject, [], permissions, LimitTo24Hours: limited)
                {
                    How = MembershipJoinHow.Direct,
                    By = null,
                }, Ct)).Should().BeTrue();
    }

    /// <summary>The caller's request, authenticated on what they hold as it starts.</summary>
    private async Task<ControllerContext> StartAsync(Site s)
    {
        var (read, _) = await RequestMembership.ReadAsync(
            Members(s.Tenant), s.Caller, s.Tenant, _clock.GetUtcNow().UtcDateTime, Ct);
        var subjects = new Mock<ISubjectRepository>();
        subjects.Setup(r => r.GetSignInStateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubjectSignInState(IsActive: true, IsPlatformAdmin: false, SubjectKind.Local));
        subjects.Setup(r => r.IsDemoSubjectAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var http = MemberRequests.Start(
            TestRequestServices.Build(
                clamped: false,
                also: services => services.AddSingleton<TimeProvider>(_clock).AddSingleton(subjects.Object)),
            read);
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("site.example.test");
        return new ControllerContext { HttpContext = http };
    }

    private Func<Task> Change(Site s, Guid subject, MemberChange change) => async () =>
        (await TestTenantService.Build(Contexts(s.Tenant), time: _clock).ChangeMemberAsync(
            s.Tenant, (await Members(s.Tenant).FindMemberAsync(s.Tenant, subject, Ct))!.Id, change,
            at: null, allows: null, caller: null, Ct)).Should().Be(OwnerGuardedChange.Changed);

    /// <summary>Leaves the caller without <paramref name="scope"/>.</summary>
    private Func<Task> TakeFromCaller(Site s, string scope) => Change(
        s, s.Caller,
        new MemberChange { DirectPermissions = new MemberPermissionsChange(Held, [.. Held.Where(held => held != scope)]) });

    private Func<Task> LimitCaller(Site s) => Change(s, s.Caller, new MemberChange { LimitTo24Hours = true });

    /// <summary>Far off, so that no clock a service reads has passed it.</summary>
    private Func<Task> EndCallersAccess(Site s) =>
        Change(s, s.Caller, new MemberChange { AccessEnd = new MemberAccessEnd(Now.UtcDateTime.AddYears(20)) });

    private Func<Task> Remove(Site s, Guid subject) => async () =>
        (await TestTenantService.Build(Contexts(s.Tenant), time: _clock)
            .RemoveMemberAsync(s.Tenant, subject, allows: null, caller: null, Ct)).Ok.Should().BeTrue();

    /// <summary>
    /// Queues <paramref name="ahead"/> behind the held lock of <paramref name="subject"/>'s membership and
    /// <paramref name="make"/> behind that, then lets them run in that order and answers with the result of
    /// <paramref name="make"/>.
    /// </summary>
    private async Task<T> QueueAsync<T>(Site s, Guid subject, Func<Task> ahead, Func<Task<T>> make)
    {
        await using var holder = TestContexts.Context(database.AppConnectionString, s.Tenant);
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        await holder.LockMembershipAsync(s.Tenant, subject, Ct);

        var first = ahead();
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 1, first);
        var second = make();
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 2, first, second);

        await held.RollbackAsync(Ct);
        await Task.WhenAll(first, second).WaitAsync(Eventually.DefaultPatience);
        return await second;
    }

    private static ProblemDetails ShouldBeForbidden(IActionResult result)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        return problem.Value.Should().BeAssignableTo<ProblemDetails>().Subject;
    }

    private LoginCodeService LoginCodes()
    {
        var jwt = new Mock<IJwtService>();
        jwt.Setup(j => j.GenerateRefreshToken()).Returns(() => Guid.NewGuid().ToString("N"));
        return new LoginCodeService(jwt.Object, Mock.Of<IAuthAuditService>(), _clock);
    }

    private Task<IActionResult> IssueCodeAsync(Site s, ControllerContext request, FirstTransactionFault? fault = null)
    {
        var members = Members(s.Tenant);
        return new MemberRecoveryController(
            Contexts(s.Tenant, fault), members, SettableTenantAccessor.Resolved(s.Tenant), AccountLinkRoutes.Off,
            new MemberRecoveryEligibility(new TenantMemberService(members, _clock), new TeamRepository(Contexts(s.Tenant)), AccountLinkRoutes.Off),
            Mock.Of<IRecoveryCodeService>(), LoginCodes())
        {
            ControllerContext = request,
        }.IssueRecoveryCode(s.Member, Ct);
    }

    private async Task<List<string>> LiveCodesAsync(Site s)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, s.Tenant);
        return await db.LoginCodes.AsNoTracking()
            .Where(c => c.SubjectId == s.Member && c.ConsumedAt == null).Select(c => c.CodeHash).ToListAsync(Ct);
    }

    private static string HashOf(IActionResult issued) => HashUtils.Sha256Hex(
        issued.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<LoginCode>().Which.Code);

    [Fact]
    public async Task A_caller_and_a_member_left_as_they_were_get_the_code()
    {
        var s = await SeedAsync("code-kept");

        var issued = await IssueCodeAsync(s, await StartAsync(s));

        (await LiveCodesAsync(s)).Should().Equal(HashOf(issued));
    }

    [Fact]
    public async Task A_caller_who_lost_member_management_while_the_code_waited_gets_the_refusal_for_missing_access()
    {
        var s = await SeedAsync("code-lowered");
        var request = await StartAsync(s);

        var result = await QueueAsync(s, s.Caller, TakeFromCaller(s, Scope.MembersManage), () => IssueCodeAsync(s, request));

        result.Should().BeOfType<ScopeForbiddenResult>().Which.Scopes.Should().Equal(Scope.MembersManage);
        (await LiveCodesAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_removed_while_the_code_waited_is_challenged()
    {
        var s = await SeedAsync("code-removed");
        var request = await StartAsync(s);

        var result = await QueueAsync(s, s.Caller, Remove(s, s.Caller), () => IssueCodeAsync(s, request));

        result.Should().BeOfType<ChallengeResult>();
        (await LiveCodesAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_limited_while_the_code_waited_cannot_recover_a_member_who_sees_more()
    {
        var s = await SeedAsync("code-limited");
        var request = await StartAsync(s);

        var result = await QueueAsync(s, s.Caller, LimitCaller(s), () => IssueCodeAsync(s, request));

        ShouldBeForbidden(result).Detail.Should().Be(HttpContextExtensions.HistoryCeilingDetail);
        (await LiveCodesAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_given_an_end_date_while_the_code_waited_cannot_recover_a_member_whose_access_has_none()
    {
        var s = await SeedAsync("code-ends");
        var request = await StartAsync(s);

        var result = await QueueAsync(s, s.Caller, EndCallersAccess(s), () => IssueCodeAsync(s, request));

        ShouldBeForbidden(result).Detail.Should().Be(HttpContextExtensions.AccessEndCeilingDetail);
        (await LiveCodesAsync(s)).Should().BeEmpty();
    }

    /// <summary>
    /// Both requests hold a connection of the pool while they wait, so the one that gets the locks has no other to
    /// read on.
    /// </summary>
    [Fact]
    public async Task Codes_that_fill_the_connection_pool_while_they_wait_are_both_made()
    {
        var s = await SeedAsync("code-pool");
        var requests = new[] { await StartAsync(s), await StartAsync(s) };
        _connection = new NpgsqlConnectionStringBuilder(database.AppConnectionString)
        {
            Pooling = true,
            MaxPoolSize = 2,
            Timeout = 5,
        }.ConnectionString;
        await using var holder = TestContexts.Context(database.AppConnectionString, s.Tenant);
        await using var held = await holder.Database.BeginTransactionAsync(Ct);
        await holder.LockTenantOwnersAsync(s.Tenant, Ct);

        var issuing = requests.Select(request => IssueCodeAsync(s, request)).ToArray();
        await PostgresLockWaits.UntilWaitingAsync(database.AppConnectionString, 2, issuing);
        await held.RollbackAsync(Ct);
        var issued = await Task.WhenAll(issuing).WaitAsync(Eventually.DefaultPatience);

        issued.Select(HashOf).Should().Contain((await LiveCodesAsync(s)).Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_member_given_more_than_the_caller_holds_while_the_code_waited_gets_none()
    {
        var s = await SeedAsync("code-raised");
        var request = await StartAsync(s);
        var raise = new MemberChange
        {
            DirectPermissions = new MemberPermissionsChange([Scope.GlucoseRead], [Scope.GlucoseRead, Scope.TenantSettings]),
        };

        var result = await QueueAsync(s, s.Member, Change(s, s.Member, raise), () => IssueCodeAsync(s, request));

        result.Should().BeOfType<ForbidResult>();
        (await LiveCodesAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_member_given_full_history_while_a_limited_callers_code_waited_gets_none()
    {
        var s = await SeedAsync("code-unlimited", limited: true);
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Member, Change(s, s.Member, new MemberChange { LimitTo24Hours = false }), () => IssueCodeAsync(s, request));

        ShouldBeForbidden(result).Detail.Should().Be(HttpContextExtensions.HistoryCeilingDetail);
        (await LiveCodesAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_member_removed_while_the_code_waited_is_not_found()
    {
        var s = await SeedAsync("code-member-removed");
        var request = await StartAsync(s);

        var result = await QueueAsync(s, s.Member, Remove(s, s.Member), () => IssueCodeAsync(s, request));

        result.Should().BeOfType<NotFoundResult>();
        (await LiveCodesAsync(s)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_code_whose_transaction_failed_once_is_the_one_live_code(TransactionFault at)
    {
        var s = await SeedAsync("code-again");
        await IssueCodeAsync(s, await StartAsync(s));
        var fault = new FirstTransactionFault(at);

        var issued = await IssueCodeAsync(s, await StartAsync(s), fault);

        fault.Fired.Should().BeTrue();
        (await LiveCodesAsync(s)).Should().Equal(HashOf(issued));
    }

    private Task<IActionResult> MakeGuestLinkAsync(
        Site s, ControllerContext request, List<string>? scopes = null, FirstTransactionFault? fault = null)
    {
        var contexts = Contexts(s.Tenant, fault);
        var sessions = new GuestSessionCacheService(_cache);
        var links = new GuestLinkService(
            contexts, new OAuthGrantRepository(contexts), new TenantMembershipRepository(contexts, AccountLinkRoutes.Off), sessions, new GrantRevocationService(sessions, _cache), _clock,
            NullLogger<GuestLinkService>.Instance);
        return new GuestLinkController(links, guestSessionHandler: null!) { ControllerContext = request }
            .CreateGuestLink(new CreateGuestLinkRequest("Camp nurse", scopes), Ct);
    }

    private async Task<List<OAuthGrantEntity>> GuestLinksAsync(Site s)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, s.Tenant);
        return await db.OAuthGrants.AsNoTracking()
            .Where(g => g.SubjectId == s.Caller && g.GrantType == OAuthGrantTypes.Guest).ToListAsync(Ct);
    }

    private static GuestLinkCreationResult LinkOf(IActionResult result) =>
        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GuestLinkCreationResult>().Subject;

    [Fact]
    public async Task A_guest_link_with_a_category_its_maker_lost_while_it_waited_is_refused()
    {
        var s = await SeedAsync("guest-lowered");
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Caller, TakeFromCaller(s, Scope.TreatmentsRead),
            () => MakeGuestLinkAsync(s, request, [Scope.GlucoseRead, Scope.TreatmentsRead]));

        ShouldBeForbidden(result).Title.Should().Be(GrantCeilingViolation.ExceedsGranter);
        (await GuestLinksAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_guest_link_with_the_default_categories_leaves_out_what_its_maker_lost_while_it_waited()
    {
        var s = await SeedAsync("guest-defaults");
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Caller, TakeFromCaller(s, Scope.TreatmentsRead), () => MakeGuestLinkAsync(s, request));

        LinkOf(result).Info.Scopes.Should().Contain(Scope.GlucoseRead).And.NotContain(Scope.TreatmentsRead);
        (await GuestLinksAsync(s)).Should().ContainSingle().Which.Scopes.Should().NotContain(Scope.TreatmentsRead);
    }

    [Fact]
    public async Task A_guest_link_whose_maker_was_limited_while_it_waited_is_limited_too()
    {
        var s = await SeedAsync("guest-limited");
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Caller, LimitCaller(s), () => MakeGuestLinkAsync(s, request, [Scope.GlucoseRead]));

        LinkOf(result);
        (await GuestLinksAsync(s)).Should().ContainSingle().Which.LimitTo24Hours.Should().BeTrue();
    }

    [Fact]
    public async Task A_maker_who_may_make_no_guest_links_by_the_time_theirs_runs_gets_the_refusal_for_missing_access()
    {
        var s = await SeedAsync("guest-scope");
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Caller, TakeFromCaller(s, Scope.SharingGuest), () => MakeGuestLinkAsync(s, request, [Scope.GlucoseRead]));

        result.Should().BeOfType<ScopeForbiddenResult>().Which.Scopes.Should().Equal(Scope.SharingGuest);
        (await GuestLinksAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_maker_removed_while_their_guest_link_waited_makes_none()
    {
        var s = await SeedAsync("guest-removed");
        var request = await StartAsync(s);

        var result = await QueueAsync(
            s, s.Caller, Remove(s, s.Caller), () => MakeGuestLinkAsync(s, request, [Scope.GlucoseRead]));

        ShouldBeForbidden(result).Detail.Should().Be(HttpContextExtensions.CallerAccessChangedDetail);
        (await GuestLinksAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task Two_guest_links_at_once_leave_five_at_most()
    {
        var s = await SeedAsync("guest-count");
        for (var i = 0; i < 4; i++)
            LinkOf(await MakeGuestLinkAsync(s, await StartAsync(s)));
        var fifth = await StartAsync(s);
        var sixth = await StartAsync(s);

        var refused = await QueueAsync(
            s, s.Caller,
            async () => LinkOf(await MakeGuestLinkAsync(s, fifth)),
            async () =>
            {
                var make = () => MakeGuestLinkAsync(s, sixth);
                return (await make.Should().ThrowAsync<InputRefusedException>()).Which;
            });

        refused.Message.Should().Contain("5");
        (await GuestLinksAsync(s)).Should().HaveCount(5);
    }

    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_guest_link_whose_transaction_failed_once_is_the_one_link(TransactionFault at)
    {
        var s = await SeedAsync("guest-again");
        var fault = new FirstTransactionFault(at);

        var link = LinkOf(await MakeGuestLinkAsync(s, await StartAsync(s), fault: fault));

        fault.Fired.Should().BeTrue();
        (await GuestLinksAsync(s)).Should().ContainSingle()
            .Which.TokenHash.Should().Be(CredentialHash.GuestCode(link.Code.Replace("-", "")));
    }

    private static byte[] Png(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(SKColors.MidnightBlue);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private static IFormFile File(byte[] png) => new FormFile(new MemoryStream(png), 0, png.Length, "image", "image.png");

    private async Task<IActionResult> MakeStoryLinkAsync(Site s, ControllerContext request, FirstTransactionFault? fault = null)
    {
        var contexts = Contexts(s.Tenant, fault);
        var stories = new Mock<IWrappedService>();
        stories.Setup(w => w.GetStoryAsync(2026, It.IsAny<WrappedCaller>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WrappedTestStories.Full());
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync("Australia/Sydney");
        var links = new WrappedLinkService(
            stories.Object, contexts,
            new SubjectRepository(Contexts(s.Tenant), AccountLinkRoutes.Off, time: TimeProvider.System),
            SettableTenantAccessor.Resolved(s.Tenant, slug: "test"), new ShareTokenGenerator(),
            Mock.Of<ISecretEncryptionService>(), Mock.Of<IReferralLinkSource>(),
            new TenantClockResolver(
                therapy.Object, new CategoryReadContext(), new ShareClockDouble(therapy.Object), NullLogger<TenantClockResolver>.Instance),
            _cache, Options.Create(new BaseDomainOptions { BaseDomain = "example.test" }), _clock,
            NullLogger<WrappedLinkService>.Instance);
        var made = await new WrappedLinksController(links, new CategoryReadContext(), Mock.Of<IAuthAuditService>())
        {
            ControllerContext = request,
        }.CreateStoryLink(2026, File(CardPng), File(PreviewPng), Ct);
        return made.Result!;
    }

    /// <summary>The token hashes of the site's year-in-review links; one for each link.</summary>
    private async Task<List<string>> StoryLinksAsync(Site s)
    {
        await using var db = TestContexts.Context(database.AppConnectionString, s.Tenant);
        var links = await db.WrappedLinks.AsNoTracking().Select(l => l.Id).ToListAsync(Ct);
        var routes = await db.WrappedLinkRoutes.AsNoTracking()
            .Where(r => r.TenantId == s.Tenant).Select(r => new { r.LinkId, r.TokenHash }).ToListAsync(Ct);
        routes.Select(r => r.LinkId).Should().BeEquivalentTo(links);
        return [.. routes.Select(r => r.TokenHash)];
    }

    private static string StoryTokenHashOf(IActionResult result)
    {
        var created = result.Should().BeOfType<ObjectResult>().Subject;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        return CredentialHash.ShareToken(created.Value.Should().BeOfType<WrappedLinkDto>().Which.Url!.Split('/')[^1]);
    }

    [Fact]
    public async Task A_maker_left_as_they_were_gets_the_year_in_review_link()
    {
        var s = await SeedAsync("story-kept");

        var made = await MakeStoryLinkAsync(s, await StartAsync(s));

        (await StoryLinksAsync(s)).Should().Equal(StoryTokenHashOf(made));
    }

    [Fact]
    public async Task A_maker_removed_while_their_year_in_review_link_waited_is_challenged()
    {
        var s = await SeedAsync("story-removed");
        var request = await StartAsync(s);

        var result = await QueueAsync(s, s.Caller, Remove(s, s.Caller), () => MakeStoryLinkAsync(s, request));

        result.Should().BeOfType<ChallengeResult>();
        (await StoryLinksAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_maker_limited_while_their_year_in_review_link_waited_gets_the_answer_of_a_limited_maker()
    {
        var limited = await SeedAsync("story-limited-before", limited: true);
        var today = ShouldBeForbidden(await MakeStoryLinkAsync(limited, await StartAsync(limited)));
        var s = await SeedAsync("story-limited");
        var request = await StartAsync(s);

        var result = await QueueAsync(s, s.Caller, LimitCaller(s), () => MakeStoryLinkAsync(s, request));

        var refused = ShouldBeForbidden(result);
        refused.Detail.Should().Be(today.Detail);
        refused.Extensions["code"].Should().Be(WrappedLinkProblemCodes.HistoryLimited).And.Be(today.Extensions["code"]);
        (await StoryLinksAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_maker_given_an_end_date_while_their_year_in_review_link_waited_makes_none()
    {
        var s = await SeedAsync("story-ends");
        var request = await StartAsync(s);

        var result = await QueueAsync(s, s.Caller, EndCallersAccess(s), () => MakeStoryLinkAsync(s, request));

        ShouldBeForbidden(result).Extensions["code"].Should().Be(WrappedLinkProblemCodes.AccessEnds);
        (await StoryLinksAsync(s)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_maker_who_lost_public_sharing_while_their_year_in_review_link_waited_gets_the_refusal_for_missing_access()
    {
        var s = await SeedAsync("story-scope");
        var request = await StartAsync(s);

        var result = await QueueAsync(s, s.Caller, TakeFromCaller(s, Scope.SharingManage), () => MakeStoryLinkAsync(s, request));

        result.Should().BeOfType<ScopeForbiddenResult>().Which.Scopes.Should().Equal(Scope.SharingManage);
        (await StoryLinksAsync(s)).Should().BeEmpty();
    }

    /// <summary>The read for a link to hand back commits first, so the fault lets that one through.</summary>
    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_year_in_review_link_whose_transaction_failed_once_is_the_one_link(TransactionFault at)
    {
        var s = await SeedAsync("story-again");
        var fault = new FirstTransactionFault(at, passing: 1);

        var made = await MakeStoryLinkAsync(s, await StartAsync(s), fault);

        fault.Fired.Should().BeTrue();
        (await StoryLinksAsync(s)).Should().Equal(StoryTokenHashOf(made));
    }
}
