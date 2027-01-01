using Microsoft.EntityFrameworkCore.Diagnostics;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Demo;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.API.Services.Caching;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.API.Tests.Services.Auth;
using Nocturne.API.Tests.Services.Identity;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Demo;

/// <summary>
/// Tests that a demo reset clears configuration as well as data while keeping the
/// tenant's identity, so cached tenant contexts and the public share link survive it.
/// </summary>
public class DemoTenantServiceResetTests : IDisposable
{
    private const string DemoSlug = "demo";
    private const string ShareToken = "sharetoken123";
    private static readonly DateTime NextVisitorReset = new(2031, 5, 6, 8, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db;
    private readonly Mock<ITenantService> _tenantService = new();
    private readonly Mock<ILogger<DemoTenantService>> _logger = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2031, 5, 6, 7, 8, 9, TimeSpan.Zero));
    private readonly InMemoryGoals _goals;
    private readonly DemoTenantService _service;
    private readonly Mock<ITenantCache> _tenantCache = new();
    private readonly MemoryCache _rows = new(new MemoryCacheOptions());
    private LandedWipeThrows? _wipeFault;

    public DemoTenantServiceResetTests()
    {
        _goals = new InMemoryGoals(_time);
        _db = TestDbContextFactory.CreateSqlite();

        var dbFactory = new Mock<IDbContextFactory<NocturneDbContext>>();
        dbFactory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _wipeFault is null
                ? _db.CreateContext()
                : new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>(_db.Options).AddInterceptors(_wipeFault).Options));

        // Stand in for the real re-seed, which recreates the seed roles and the Public
        // membership that ConfigureAccessAsync then grants on top.
        _tenantService
            .Setup(t => t.SeedAfterResetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid tenantId, CancellationToken _) => SeedRolesAndPublicMemberAsync(tenantId));

        // Every reset provisions the clinic, which makes each person's tenant through this.
        _tenantService
            .Setup(t => t.CreateWithoutOwnerAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string slug, string name, CancellationToken _) => CreateTenantAsync(slug, name));

        var views = new Mock<Nocturne.Core.Contracts.Identity.IPeopleViewRepository>();
        views.Setup(v => v.GetOfSubjectAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Nocturne.Core.Models.Identity.PeopleView>());
        var rules = new Mock<Nocturne.Core.Contracts.Identity.IFlagRuleRepository>();
        rules.Setup(r => r.GetOfSubjectAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Nocturne.Core.Models.Identity.FlagRule>());

        var contexts = dbFactory.Object.AsNocturneFactory();
        var members = new TenantMembershipRepository(contexts, AccountLinkRoutes.Off);
        var subjects = new SubjectRepository(contexts, AccountLinkRoutes.Off, time: TimeProvider.System);
        var deletion = new SubjectDeletion(
            contexts, subjects, AccountLinkRoutes.Off,
            new GrantRevocationService(new GuestSessionCacheService(new MemoryCache(new MemoryCacheOptions())), new MemoryCache(new MemoryCacheOptions())),
            new NoProviderGrants(), _time, InertTeamStaff.Announcer(), InertTeamStaff.Sites(), NullLogger<SubjectDeletion>.Instance);
        _service = new DemoTenantService(
            contexts, new TenantRepository(contexts), members, subjects, deletion,
            new EfFirstPartyTokenRepository(dbFactory.Object.AsNocturneFactory()),
            _tenantService.Object,
            new PublicAccessCacheService(_rows, members, NullLogger<PublicAccessCacheService>.Instance),
            _tenantCache.Object,
            _time,
            _logger.Object, AccountLinkRoutes.Off,
            new Nocturne.API.Services.Auth.GrantRevocationService(new Nocturne.API.Services.Auth.GuestSessionCacheService(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions())),
            _rows,
            views.Object,
            rules.Object,
            _goals.Scopes());
    }

    /// <summary>Throws once the commit that puts a wiped tenant's row back has landed.</summary>
    private sealed class LandedWipeThrows : ISaveChangesInterceptor, IDbTransactionInterceptor
    {
        private bool _wiping;

        public ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _wiping |= eventData.Context!.ChangeTracker.Entries<TenantEntity>().Any(e => e.State == EntityState.Deleted);
            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(
            System.Data.Common.DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
            _wiping ? throw new IOException("The connection was lost after the commit.") : Task.CompletedTask;
    }

    [Fact]
    public async Task AWipeThatLandedAndThrewStillClearsEveryCopyOfTheSite()
    {
        var tenantId = SeedDemoTenant();
        string[] keys = [Nocturne.API.Multitenancy.TenantResolutionMiddleware.TenantCacheKey(DemoSlug), $"share-token:{ShareToken}", $"public-permissions:{tenantId}"];
        foreach (var key in keys)
            _rows.Set(key, "stale");
        _wipeFault = new LandedWipeThrows();

        await FluentActions.Awaiting(() => _service.ResetAsync()).Should().ThrowAsync<IOException>();

        keys.Where(key => _rows.TryGetValue(key, out _)).Should().BeEmpty();
        _tenantCache.Verify(c => c.RemoveTenantAsync(tenantId, CancellationToken.None), Times.AtLeastOnce);
    }

    [Fact]
    public async Task ResetAsync_WhoseProvisionAfterAFailureFailsToo_ThrowsTheFirstFailureAndLogsTheOther()
    {
        SeedDemoTenant();
        _tenantCache.Setup(c => c.RemoveTenantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("The wipe failed"));
        _tenantService.Setup(t => t.SeedAfterResetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("The provision failed"));

        await FluentActions.Awaiting(() => _service.ResetAsync()).Should().ThrowAsync<IOException>();

        VerifyLogged(LogLevel.Error, "after a failed reset", typeof(TimeoutException), Times.Once());
    }

    [Fact]
    public async Task IsClinicPersonaAsync_IsTrueOnlyForThePersonaTheClinicProvisionRecorded()
    {
        var tenantId = SeedDemoTenant();
        await _service.ResetAsync();

        var host = (await _service.FindDemoTenantAsync())!;
        var persona = await _service.FindClinicPersonaAsync(host);
        var member = await _service.FindDemoMemberSubjectIdAsync(tenantId);

        persona.Should().NotBeNull();
        (await _service.IsClinicPersonaAsync(persona!.Value)).Should().BeTrue();
        (await _service.IsClinicPersonaAsync(Guid.CreateVersion7())).Should().BeFalse();
        if (member is { } memberId)
            (await _service.IsClinicPersonaAsync(memberId)).Should().BeFalse();
    }

    [Fact]
    public async Task ProvisionAsync_GivesEachPersonSiteADemoOwnerNamedForThePersonAndSeedsTheirGoals()
    {
        var hostId = SeedDemoTenant();

        await _service.ProvisionAsync(hostId);

        var persona = (await _service.FindClinicPersonaAsync((await _service.FindDemoTenantAsync())!))!.Value;
        foreach (var person in DemoClinic.People)
        {
            var (siteId, owner) = await PersonOwnerAsync(person);
            owner.Subject!.Name.Should().Be(person.DisplayName);
            owner.Subject.IsDemoSubject.Should().BeTrue("a reset retires it, and nothing that names who can sign in counts it");
            owner.MemberRoles.Select(r => r.TenantRole.Slug).Should().Equal(RoleSeeds.Owner);

            var seeds = DemoClinicSeeds.Goals.GetValueOrDefault(person.Key) ?? [];
            var goals = _goals.Sites.GetValueOrDefault(siteId) ?? [];
            goals.Select(g => (g.Field, g.Value)).Should().Equal(seeds.Select(g => (g.Field, g.Value)), person.Key);
            goals.SelectMany(g => g.Events).Where(e => e.SubjectId is not null).Select(e => e.SubjectId)
                .Should().OnlyContain(id => id == owner.SubjectId || id == persona, "{0}'s goals name its owner or the clinic", person.Key);
        }
    }

    [Fact]
    public async Task ProvisionAsync_RunAgain_AddsNoOwnerAndNoGoal()
    {
        var hostId = SeedDemoTenant();
        await _service.ProvisionAsync(hostId);
        var owners = await AllPersonOwnersAsync();
        var goals = _goals.Sites.ToDictionary(s => s.Key, s => s.Value.Select(g => g.Id).ToList());

        await _service.ProvisionAsync(hostId);

        (await AllPersonOwnersAsync()).Should().Equal(owners);
        _goals.Sites.ToDictionary(s => s.Key, s => s.Value.Select(g => g.Id).ToList()).Should().BeEquivalentTo(goals);
    }

    [Fact]
    public async Task ProvisionAsync_ClearsTheGoalsCacheOfEachSiteItSeedsGoalsIn()
    {
        var hostId = SeedDemoTenant();

        await _service.ProvisionAsync(hostId);

        var seededSites = new List<Guid>();
        foreach (var person in DemoClinic.People.Where(p => DemoClinicSeeds.Goals.ContainsKey(p.Key)))
            seededSites.Add((await PersonOwnerAsync(person)).SiteId);
        _goals.ClearedFamilies.Should().BeEquivalentTo(seededSites.Select(s => (s, TenantCacheFamily.Goals)));

        _goals.ClearedFamilies.Clear();
        await _service.ProvisionAsync(hostId);
        _goals.ClearedFamilies.Should().BeEmpty("a provision that writes no goal leaves the cache as it is");
    }

    [Fact]
    public async Task ProvisionAsync_LogsAPersonWhoseSeedStopsClearsTheirCacheAndSeedsThePeopleAfterThem()
    {
        var hostId = SeedDemoTenant();
        _goals.RefuseReached = true;

        await _service.ProvisionAsync(hostId);

        var (liamsSite, _) = await PersonOwnerAsync(Person("liam"));
        _goals.Sites[liamsSite].Should().ContainSingle("the first step is written before its reached event is refused");
        _goals.ClearedFamilies.Should().Contain((liamsSite, TenantCacheFamily.Goals));
        var (samsSite, _) = await PersonOwnerAsync(Person("sam"));
        _goals.Sites[samsSite].Select(g => g.Field).Should().Equal("timeInRangePercent", "cv");
        VerifyLogged(LogLevel.Error, "Liam Loop", typeof(InvalidOperationException), Times.Once());
    }

    [Fact]
    public async Task ProvisionAsync_LogsARowAGoalOfAnEarlierSeedHoldsAndWritesTheOtherRows()
    {
        var hostId = SeedDemoTenant();
        await _service.ProvisionAsync(hostId);
        var (samsSite, _) = await PersonOwnerAsync(Person("sam"));
        var earlier = _goals.Sites[samsSite][0] with { Value = 65 };
        _goals.Sites[samsSite].Clear();
        _goals.Sites[samsSite].Add(earlier);

        await _service.ProvisionAsync(hostId);

        _goals.Sites[samsSite].Select(g => (g.Field, g.Value, g.State)).Should().Equal(
            ("timeInRangePercent", 65.0, GoalState.Active), ("cv", 36.0, GoalState.Active));
        VerifyLogged(LogLevel.Warning, "ActiveForFact", null, Times.Once());
        VerifyLogged(LogLevel.Error, "", null, Times.Never());
    }

    [Fact]
    public async Task ProvisionAsync_LogsAFailedCacheClearWithoutHidingTheFailedWriteAndNeverPassesTheCallersToken()
    {
        var hostId = SeedDemoTenant();
        _goals.RefuseReached = true;
        _goals.FailClears = true;
        using var cts = new CancellationTokenSource();

        await _service.ProvisionAsync(hostId, cts.Token);

        VerifyLogged(LogLevel.Error, "Liam Loop", typeof(InvalidOperationException), Times.Once());
        VerifyLogged(LogLevel.Error, "Clearing the cached goals", typeof(TimeoutException), Times.Exactly(_goals.ClearedFamilies.Count));
        _goals.ClearTokens.Should().NotBeEmpty().And.OnlyContain(t => t == CancellationToken.None);
    }

    [Fact]
    public async Task ResetVisitorStateAsync_LogsAPersonWhoseResetFailsAndResetsThePeopleAfterThem()
    {
        var hostId = SeedDemoTenant();
        await _service.ProvisionAsync(hostId);
        var persona = (await _service.FindClinicPersonaAsync((await _service.FindDemoTenantAsync())!))!.Value;
        var (liamsSite, _) = await PersonOwnerAsync(Person("liam"));
        var (maddiesSite, _) = await PersonOwnerAsync(Person("maddie"));
        _goals.Sites[liamsSite].Clear();
        _goals.RefuseReached = true;
        await _goals.For(maddiesSite).CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 70, null, null),
            persona, false, _time.GetUtcNow().UtcDateTime, default);

        (await _service.ResetVisitorStateAsync()).Should().BeTrue();

        _goals.Sites[maddiesSite].Should().BeEmpty();
        VerifyLogged(LogLevel.Error, "Liam Loop", typeof(InvalidOperationException), Times.Once());
    }

    [Fact]
    public async Task ResetVisitorStateAsync_RemovesAVisitorsProposalWithTheTermsOfARowOfTheClinic()
    {
        var hostId = SeedDemoTenant();
        await _service.ProvisionAsync(hostId);
        var persona = (await _service.FindClinicPersonaAsync((await _service.FindDemoTenantAsync())!))!.Value;
        var (rorysSite, _) = await PersonOwnerAsync(Person("rory"));
        _goals.Sites[rorysSite].Clear();
        var visitors = (await _goals.For(rorysSite).CreateAsync(
            new GoalDraft("glucose_statistics", "timeAbove", 14, GoalComparison.AtMost, 25, null, null),
            persona, false, _time.GetUtcNow().UtcDateTime, default)).Goal!;

        (await _service.ResetVisitorStateAsync()).Should().BeTrue();

        var goal = _goals.Sites[rorysSite].Should().ContainSingle().Subject;
        (goal.Id == visitors.Id, goal.State, goal.ProposedBy, goal.Events[0].At).Should().Be(
            (false, GoalState.Proposed, (Guid?)persona, _time.GetUtcNow().UtcDateTime.AddDays(-2)));
    }

    [Fact]
    public async Task ResetVisitorStateAsync_RemovesTheProposalsVisitorsMadeAndPutsEachPersonsGoalsBackToTheSeed()
    {
        var hostId = SeedDemoTenant();
        await _service.ProvisionAsync(hostId);
        var persona = (await _service.FindClinicPersonaAsync((await _service.FindDemoTenantAsync())!))!.Value;
        var sites = new Dictionary<string, Guid>();
        foreach (var person in DemoClinic.People)
            sites[person.Key] = (await PersonOwnerAsync(person)).SiteId;
        var seeded = DemoClinic.People.ToDictionary(p => p.Key, p => (_goals.Sites.GetValueOrDefault(sites[p.Key]) ?? []).ToList());
        var now = _time.GetUtcNow().UtcDateTime;
        static GoalDraft Draft(string field, GoalComparison comparison, double value, Guid? previous = null) =>
            new("glucose_statistics", field, 14, comparison, value, null, previous);
        await _goals.For(sites["maddie"]).CreateAsync(Draft("timeInRangePercent", GoalComparison.AtLeast, 70), persona, false, now, default);
        var liamsStep = _goals.Sites[sites["liam"]].Single(g => g.State == GoalState.Active);
        await _goals.For(sites["liam"]).CreateAsync(
            Draft("timeInRangePercent", GoalComparison.AtLeast, 80, liamsStep.Id), persona, false, now, default);
        await _goals.For(sites["rory"]).CreateAsync(Draft("timeAbove", GoalComparison.AtMost, 25), persona, false, now, default);
        _goals.Sites[sites["sam"]].RemoveAt(1);
        _goals.ClearedFamilies.Clear();

        (await _service.ResetVisitorStateAsync()).Should().BeTrue();

        foreach (var person in DemoClinic.People.Where(p => p.Key != "sam"))
            (_goals.Sites.GetValueOrDefault(sites[person.Key]) ?? []).Should().Equal(seeded[person.Key], person.Key);
        _goals.Sites[sites["sam"]].Select(g => (g.Field, g.State)).Should().Equal(
            ("timeInRangePercent", GoalState.Active), ("cv", GoalState.Active));
        _goals.ClearedFamilies.Should().BeEquivalentTo(
            new[] { "maddie", "liam", "rory", "sam" }.Select(key => (sites[key], TenantCacheFamily.Goals)));
    }

    [Fact]
    public async Task ProvisionAsync_WritesTheGoalsASiteLacksBesideTheGoalsItHolds()
    {
        var hostId = SeedDemoTenant();
        await _service.ProvisionAsync(hostId);
        var (siteId, _) = await PersonOwnerAsync(DemoClinic.People.Single(p => p.Key == "sam"));
        var kept = _goals.Sites[siteId][0];
        _goals.Sites[siteId].RemoveAt(1);
        _goals.ClearedFamilies.Clear();

        await _service.ProvisionAsync(hostId);

        _goals.Sites[siteId].Select(g => g.Field).Should().Equal("timeInRangePercent", "cv");
        _goals.Sites[siteId][0].Should().Be(kept);
        _goals.ClearedFamilies.Should().Equal((siteId, TenantCacheFamily.Goals));
    }

    [Fact]
    public async Task ResetAsync_RetiresEachPersonOwnerQuietlyAndGivesTheSiteAFreshOne()
    {
        var hostId = SeedDemoTenant();
        await _service.ProvisionAsync(hostId);
        var before = await AllPersonOwnersAsync();
        // The wipe's tenant cascade clears the goals, which the in-memory store stands outside of.
        foreach (var goals in _goals.Sites.Values)
            goals.Clear();

        await _service.ResetAsync();

        var after = await AllPersonOwnersAsync();
        after.Should().HaveCount(DemoClinic.People.Count).And.NotIntersectWith(before);
        await using (var db = _db.CreateContext())
            (await db.Subjects.AnyAsync(s => before.Contains(s.Id))).Should().BeFalse("a reset retires each owner it unseats");
        _logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains("no owner who can sign in")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task ProvisionAsync_LeavesTheGoalsOfASiteWhoseOwnerMembershipIsNotADemoSubjectUnseeded()
    {
        var hostId = SeedDemoTenant();
        await _service.ProvisionAsync(hostId);
        var sam = DemoClinic.People.Single(p => p.Key == "sam");
        var (siteId, owner) = await PersonOwnerAsync(sam);
        await using (var db = _db.CreateContext())
        {
            (await db.Subjects.SingleAsync(s => s.Id == owner.SubjectId)).IsDemoSubject = false;
            await db.SaveChangesAsync();
        }
        _goals.Sites[siteId].Clear();

        await _service.ProvisionAsync(hostId);

        _goals.Sites[siteId].Should().BeEmpty();
        _logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains(sam.DisplayName)),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task ResetAsync_PreservesTenantIdentity()
    {
        var tenantId = SeedDemoTenant();

        var result = await _service.ResetAsync();

        result.Should().Be(tenantId);

        await using var db = _db.CreateContext();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId);
        tenant.Slug.Should().Be(DemoSlug);
        tenant.ShareToken.Should().Be(ShareToken, "share links must keep resolving across a reset");
        tenant.IsDemo.Should().BeTrue();
        tenant.OnboardingCompletedAt.Should().NotBeNull("a demo visitor must not be sent to /setup");
    }

    /// <summary>
    /// The column defaults to off, so the demo's own reference depends on the reset re-applying it.
    /// </summary>
    [Fact]
    public async Task ResetAsync_LeavesTheDocumentationSurfaceOn()
    {
        var tenantId = SeedDemoTenant();

        await _service.ResetAsync();

        await using var db = _db.CreateContext();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId);
        tenant.AllowPublicDocs.Should().BeTrue();
    }

    [Fact]
    public async Task ResetAsync_StampsTheResetAndOnboardingFromTheClock()
    {
        var tenantId = SeedDemoTenant();

        await _service.ResetAsync();

        await using var db = _db.CreateContext();
        var config = await db.Set<TenantDemoConfigEntity>().SingleAsync(c => c.TenantId == tenantId);
        config.LastResetAt.Should().Be(_time.GetUtcNow().UtcDateTime);
        var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId);
        tenant.OnboardingCompletedAt.Should().Be(_time.GetUtcNow().UtcDateTime);
    }

    [Fact]
    public async Task ResetAsync_CarriesDemoScheduleAcross()
    {
        var tenantId = SeedDemoTenant();

        await _service.ResetAsync();

        await using var db = _db.CreateContext();
        var config = await db.Set<TenantDemoConfigEntity>().SingleAsync(c => c.TenantId == tenantId);
        config.ResetIntervalMinutes.Should().Be(1440);
        config.NextVisitorResetAt.Should().Be(NextVisitorReset);
        config.BackfillDays.Should().Be(90);
        config.LastResetAt.Should().NotBeNull();
        config.NextResetAt.Should().BeNull("the reset that was due is done, and the demo service records the next one after its seed");
    }

    [Fact]
    public async Task ProvisionAsync_LeavesATenantThatIsNotADemoAsItIs()
    {
        var tenantId = SeedDemoTenant();
        await using (var db = _db.CreateContext())
        {
            await db.Tenants.ExecuteUpdateAsync(t => t.SetProperty(x => x.IsDemo, false).SetProperty(x => x.AllowPublicDocs, false));
            await db.TenantMembers.Where(m => m.Username == DemoTenantService.DemoMemberUsername).ExecuteDeleteAsync();
        }

        await _service.ProvisionAsync(tenantId);

        await using var after = _db.CreateContext();
        (await after.Tenants.SingleAsync()).AllowPublicDocs.Should().BeFalse();
        (await after.TenantMembers.AnyAsync(m => m.Username == DemoTenantService.DemoMemberUsername)).Should().BeFalse();
    }

    [Fact]
    public async Task ResetAsync_ClearsVisitorConfigurationChanges()
    {
        var tenantId = SeedDemoTenant();
        SeedVisitorChanges(tenantId);

        await _service.ResetAsync();

        await using var db = _db.CreateContext();
        db.TenantId = tenantId;

        (await db.AlertRules.CountAsync()).Should().Be(0, "alert rules are configuration and must be reset");
        (await db.TrackerDefinitions.CountAsync()).Should().Be(0, "tracker definitions must be reset");
        (await db.Foods.CountAsync()).Should().Be(0, "the food catalog must be reset");
        (await db.SensorGlucose.CountAsync()).Should().Be(0, "generated data must be reset");
    }

    [Fact]
    public async Task ResetAsync_ReinstatesDemoMemberAndPublicAccess()
    {
        var tenantId = SeedDemoTenant();
        SeedVisitorChanges(tenantId);

        await _service.ResetAsync();

        var subjectId = await _service.FindDemoMemberSubjectIdAsync(tenantId);
        subjectId.Should().NotBeNull("visitors are signed in as the demo member after a reset");

        await using var db = _db.CreateContext();
        db.TenantId = tenantId;

        var members = await db.TenantMembers
            .Include(m => m.Subject)
            .Include(m => m.MemberRoles)
            .Where(m => m.TenantId == tenantId)
            .ToListAsync();

        members.Select(m => m.Subject!.Name).Should().BeEquivalentTo(
            [PublicSubjectFilter.PublicSubjectName, DemoTenantService.DemoMemberName, DemoClinic.PersonaName],
            "only the Public subject, the demo member and the rebuilt clinic persona remain");

        var publicMember = members.Single(m => m.Subject!.IsSystemSubject);
        publicMember.LimitTo24Hours.Should().BeFalse();
        publicMember.DirectPermissions.Should().BeEquivalentTo(
            Scope.PublicShareScopes,
            "the share link shows every shareable category, and nothing beyond that vocabulary");
        publicMember.MemberRoles.Should().BeEmpty(
            "the Public subject must not hold the demo member's write and administration atoms");

        var demoMember = members.Single(m => m.Username == DemoTenantService.DemoMemberUsername);
        demoMember.Username.Should().Be(DemoTenantService.DemoMemberUsername);
        demoMember.MemberRoles.Should().HaveCount(1);
    }

    [Fact]
    public async Task ConfigureAccessAsync_StripsAPreExistingRoleFromThePublicMembership()
    {
        // The reset path wipes the tenant first, so the cascade removes any stale role for
        // free. POST /provision on an already-provisioned tenant does NOT wipe — it calls
        // ConfigureAccessAsync alone — and that is the state production is in, because the
        // code this branch replaced assigned the seed admin role to the Public membership.
        // Effective permissions union roles with direct permissions, so leaving that row
        // would keep tenant.settings and members.manage on the anonymous share viewer and
        // make writing DirectPermissions pointless.
        var tenantId = SeedDemoTenant();

        // Put the tenant back into the state the replaced code left it in: the Public
        // membership carrying the seed admin role.
        await using (var db = _db.CreateContext())
        {
            db.TenantId = tenantId;
            var publicMemberId = await db.TenantMembers
                .Where(m => m.TenantId == tenantId && m.Subject!.IsSystemSubject)
                .Select(m => m.Id)
                .SingleAsync();
            var adminRoleId = await db.TenantRoles
                .Where(r => r.TenantId == tenantId && r.Slug == RoleSeeds.Admin)
                .Select(r => r.Id)
                .SingleAsync();

            db.TenantMemberRoles.Add(new TenantMemberRoleEntity
            {
                Id = Guid.CreateVersion7(),
                TenantMemberId = publicMemberId,
                TenantRoleId = adminRoleId,
                SysCreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        await _service.ConfigureAccessAsync(tenantId);

        await using (var db = _db.CreateContext())
        {
            db.TenantId = tenantId;
            var publicMember = await db.TenantMembers
                .Include(m => m.MemberRoles)
                    .ThenInclude(mr => mr.TenantRole)
                .Include(m => m.Subject)
                .SingleAsync(m => m.TenantId == tenantId && m.Subject!.IsSystemSubject);

            publicMember.MemberRoles.Should().BeEmpty(
                "provisioning rewrites the Public grant from source, so a stale admin role must go");
            publicMember.DirectPermissions.Should().BeEquivalentTo(Scope.PublicShareScopes);
        }
    }

    [Fact]
    public async Task ConfigureAccessAsync_RestoringADriftedDemoRole_AuditsThePermissionsItGainedAndLost()
    {
        var tenantId = SeedDemoTenant();
        Guid roleId;
        await using (var db = _db.CreateContext())
        {
            var role = await db.TenantRoles.SingleAsync(r => r.TenantId == tenantId && r.Slug == "demo-visitor");
            roleId = role.Id;
            role.Permissions = [Scope.DemoVisitorPermissions.First(), Scope.MembersManage];
            await db.SaveChangesAsync();
        }

        await _service.ConfigureAccessAsync(tenantId);

        await using var read = _db.CreateContext();
        var row = await read.AuthAuditLog.AsNoTracking().SingleAsync(a => a.EventType == AuthAuditEventType.RolePermissionsChanged);
        row.TenantId.Should().Be(tenantId);
        var gained = string.Join(",", Scope.DemoVisitorPermissions.Skip(1).Order(StringComparer.Ordinal).Select(p => $"\"{p}\""));
        row.DetailsJson.Should().Be(
            $$"""{"role_id":"{{roleId}}","role":"demo-visitor","gained":[{{gained}}],"lost":["{{Scope.MembersManage}}"],"kind":"tenant"}""");
        row.ActorSubjectId.Should().BeNull();
        row.ActorCredential.Should().Be("system");
        row.TargetSubjectId.Should().BeNull();
    }

    [Fact]
    public async Task ConfigureAccessAsync_WhenATeamHoldsTheDemoRole_LogsTheOutcomeOfTheEditThatDidNotChangeIt()
    {
        var tenantId = SeedDemoTenant();
        await using (var db = _db.CreateContext())
        {
            var role = await db.TenantRoles.SingleAsync(r => r.TenantId == tenantId && r.Slug == "demo-visitor");
            role.Permissions = [Scope.DemoVisitorPermissions.First()];
            var team = new TeamEntity { Id = Guid.CreateVersion7(), Name = "Clinic" };
            var access = new TeamTenantAccessEntity { Id = Guid.CreateVersion7(), TeamId = team.Id, TenantId = tenantId };
            db.Teams.Add(team);
            db.TeamTenantAccess.Add(access);
            db.TeamTenantAccessRoles.Add(new TeamTenantAccessRoleEntity
            {
                Id = Guid.CreateVersion7(),
                TeamTenantAccessId = access.Id,
                TenantRoleId = role.Id,
            });
            await db.SaveChangesAsync();
        }

        await _service.ConfigureAccessAsync(tenantId);

        _logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains(tenantId.ToString())),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
        await using var read = _db.CreateContext();
        (await read.TenantRoles.AsNoTracking().SingleAsync(r => r.TenantId == tenantId && r.Slug == "demo-visitor"))
            .Permissions.Should().Equal([Scope.DemoVisitorPermissions.First()], "the refused edit left the role as it was");
    }

    [Fact]
    public async Task ConfigureAccessAsync_RunAgainOverAnUnchangedDemoRole_AuditsNothing()
    {
        var tenantId = SeedDemoTenant();

        await _service.ConfigureAccessAsync(tenantId);

        await using var db = _db.CreateContext();
        (await db.AuthAuditLog.AsNoTracking().Where(a => a.EventType == AuthAuditEventType.RolePermissionsChanged).ToListAsync())
            .Should().BeEmpty();
    }

    /// <summary>
    /// One write changes both memberships, the Public one first, and a context here refuses a lock out of order.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfigureAccessAsync_RunAgain_ChangesBothMembershipsWhicheverLockComesFirst(bool publicFirst)
    {
        var tenantId = Guid.CreateVersion7();
        Guid[] byKey = [.. new[] { Guid.CreateVersion7(), Guid.CreateVersion7() }
            .OrderBy(subject => AdvisoryLockExtensions.LockKey(tenantId, subject))];
        var (publicSubject, demoSubject) = publicFirst ? (byKey[0], byKey[1]) : (byKey[1], byKey[0]);
        await using (var db = _db.CreateContext(tenantId))
        {
            db.Tenants.Add(new TenantEntity { Id = tenantId, Slug = DemoSlug, DisplayName = "Nocturne Demo", IsActive = true, IsDemo = true });
            if (await db.Subjects.FirstOrDefaultAsync(s => s.IsSystemSubject && s.Name == PublicSubjectFilter.PublicSubjectName) is { } seeded)
                db.Subjects.Remove(seeded);
            await db.SaveChangesAsync();
            db.Subjects.AddRange(
                new SubjectEntity { Id = publicSubject, Name = PublicSubjectFilter.PublicSubjectName, IsSystemSubject = true, IsActive = true },
                new SubjectEntity { Id = demoSubject, Name = "Demo", IsDemoSubject = true, IsActive = true });
            await db.SaveChangesAsync();
        }

        await SeedRolesAndPublicMemberAsync(tenantId);
        await using (var db = _db.CreateContext(tenantId))
            await new TenantMembershipRepository(db.AsFactory(), AccountLinkRoutes.Off).AddMemberAsync(
                new NewTenantMember(tenantId, demoSubject, [], Username: DemoTenantService.DemoMemberUsername, LimitTo24Hours: true)
                { How = MembershipJoinHow.System, By = null },
                CancellationToken.None);

        await _service.ConfigureAccessAsync(tenantId);
        await _service.ConfigureAccessAsync(tenantId);

        await using var read = _db.CreateContext(tenantId);
        (await read.TenantMembers.AsNoTracking().Where(m => m.TenantId == tenantId)
                .Select(m => new { m.SubjectId, m.LimitTo24Hours }).ToListAsync())
            .Should().BeEquivalentTo(new[]
            {
                new { SubjectId = publicSubject, LimitTo24Hours = false },
                new { SubjectId = demoSubject, LimitTo24Hours = false },
            });
    }

    [Fact]
    public async Task ConfigureAccessAsync_DoesNotBindDemoMemberToAnUnrelatedSubjectNamedDemo()
    {
        // subjects.username carries no unique index and any operator or invitee can pick
        // one, so resolving the demo member by global username could hand an anonymous
        // caller a session for someone else's account.
        Guid impostorId;
        using (var db = _db.CreateContext())
        {
            var impostor = new SubjectEntity
            {
                Id = Guid.CreateVersion7(),
                Name = "Real Operator",
                Username = DemoTenantService.DemoMemberUsername,
                IsActive = true,
                IsPlatformAdmin = true,
            };
            db.Subjects.Add(impostor);
            db.SaveChanges();
            impostorId = impostor.Id;
        }

        var tenantId = SeedDemoTenant();

        var subjectId = await _service.FindDemoMemberSubjectIdAsync(tenantId);
        subjectId.Should().NotBeNull().And.NotBe(impostorId);

        await using var check = _db.CreateContext();
        var impostorAfter = await check.Subjects.SingleAsync(s => s.Id == impostorId);
        impostorAfter.IsPlatformAdmin.Should().BeTrue("the demo must not touch an unrelated account");
        (await check.TenantMembers.AnyAsync(m => m.SubjectId == impostorId))
            .Should().BeFalse("the impostor must not become a member of the demo tenant");
    }

    [Fact]
    public async Task ResetAsync_RevokesDemoVisitorSessions()
    {
        var tenantId = SeedDemoTenant();
        var subjectId = (await _service.FindDemoMemberSubjectIdAsync(tenantId))!.Value;

        using (var db = _db.CreateContext())
        {
            db.RefreshTokens.Add(new RefreshTokenEntity
            {
                Id = Guid.CreateVersion7(),
                SubjectId = subjectId,
                TokenHash = "visitor-token",
                IssuedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(30),
                IpAddress = "203.0.113.7",
            });
            db.SaveChanges();
        }

        await _service.ResetAsync();

        await using var check = _db.CreateContext();
        (await check.RefreshTokens.CountAsync()).Should().Be(
            0, "a reset must not leave visitor sessions or their recorded IPs behind");
    }

    [Fact]
    public async Task ConfigureAccessAsync_MarksTheDemoMemberAsADemoSubject()
    {
        var tenantId = SeedDemoTenant();

        var subjectId = (await _service.FindDemoMemberSubjectIdAsync(tenantId))!.Value;

        await using var db = _db.CreateContext();
        var subject = await db.Subjects.SingleAsync(s => s.Id == subjectId);
        subject.IsDemoSubject.Should().BeTrue(
            "anyone can obtain a session for it, so endpoints that assume a real user must refuse it");
    }

    /// <summary>
    /// The lookup is what the anonymous session endpoint decides on, so holding the membership
    /// under the demo username must not be enough on its own.
    /// </summary>
    /// <remarks>
    /// Provisioning adopts a pre-existing membership under that username rather than asserting it
    /// created the subject behind it, and nothing downstream of the lookup re-examines whose subject
    /// it is — so without the flag check here a real account holding that membership would be handed
    /// out as a session.
    /// </remarks>
    [Fact]
    public async Task FindDemoMemberSubjectIdAsync_IgnoresAMembershipHeldByANonDemoSubject()
    {
        var tenantId = SeedDemoTenant();
        var subjectId = (await _service.FindDemoMemberSubjectIdAsync(tenantId))!.Value;

        // Mutation of the state, not of the assertion: the membership is untouched and still
        // matches on username, so only the flag can be what makes this fail to resolve.
        await using (var db = _db.CreateContext())
        {
            var subject = await db.Subjects.SingleAsync(s => s.Id == subjectId);
            subject.IsDemoSubject = false;
            await db.SaveChangesAsync();
        }

        (await _service.FindDemoMemberSubjectIdAsync(tenantId)).Should().BeNull(
            "a subject that is not flagged as the demo account must not be resolvable as one");
    }

    [Fact]
    public async Task ResetAsync_RemovesMembershipsTheDemoSubjectAcquiredElsewhere()
    {
        // A visitor could accept a leaked invite to a real tenant. Publicly-obtainable
        // credentials must not survive the reset against that tenant.
        var tenantId = SeedDemoTenant();
        var subjectId = (await _service.FindDemoMemberSubjectIdAsync(tenantId))!.Value;

        var otherTenantId = Guid.CreateVersion7();
        using (var db = _db.CreateContext())
        {
            db.Add(new TenantEntity
            {
                Id = otherTenantId,
                Slug = "alice",
                DisplayName = "Alice",
                IsActive = true,
            });
            db.TenantMembers.Add(new TenantMemberEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = otherTenantId,
                SubjectId = subjectId,
            });
            db.SaveChanges();
        }

        await _service.ResetAsync();

        await using var check = _db.CreateContext();
        (await check.TenantMembers.AnyAsync(m => m.SubjectId == subjectId))
            .Should().BeFalse("the retired demo subject must hold no memberships anywhere");
        (await check.Subjects.AnyAsync(s => s.Id == subjectId))
            .Should().BeFalse("and the subject itself must be gone");
        (await check.Tenants.AnyAsync(t => t.Id == otherTenantId))
            .Should().BeTrue("the unrelated tenant must survive untouched");
    }

    [Fact]
    public async Task ResetAsync_RemovesTheDemoSubjectEvenWhenItIsTheOnlyOwnerOfAnotherTenant()
    {
        var tenantId = SeedDemoTenant();
        var subjectId = (await _service.FindDemoMemberSubjectIdAsync(tenantId))!.Value;

        var otherTenantId = Guid.CreateVersion7();
        var ownerRoleId = Guid.CreateVersion7();
        var memberId = Guid.CreateVersion7();
        using (var db = _db.CreateContext())
        {
            db.Add(new TenantEntity { Id = otherTenantId, Slug = "alice", DisplayName = "Alice", IsActive = true });
            db.TenantRoles.Add(new TenantRoleEntity
            {
                Id = ownerRoleId,
                TenantId = otherTenantId,
                Name = "Owner",
                Slug = RoleSeeds.Owner,
                Permissions = [Scope.FullAccess],
                IsSystem = true,
            });
            db.TenantMembers.Add(new TenantMemberEntity { Id = memberId, TenantId = otherTenantId, SubjectId = subjectId });
            db.TenantMemberRoles.Add(new TenantMemberRoleEntity
            {
                Id = Guid.CreateVersion7(),
                TenantMemberId = memberId,
                TenantRoleId = ownerRoleId,
            });
            db.SaveChanges();
        }

        await _service.ResetAsync();

        await using var check = _db.CreateContext();
        (await check.TenantMembers.AnyAsync(m => m.SubjectId == subjectId))
            .Should().BeFalse("a publicly-obtainable account keeps no membership, an owner's included");
        (await check.Subjects.AnyAsync(s => s.Id == subjectId)).Should().BeFalse();
        _logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains("alice")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once,
            "the tenant the retirement leaves without an owner is named in the log");
    }

    [Fact]
    public async Task ResetAsync_RevokesTheGuestLinksTheRetiredDemoMemberMadeElsewhere()
    {
        var tenantId = SeedDemoTenant();
        var subjectId = (await _service.FindDemoMemberSubjectIdAsync(tenantId))!.Value;

        var otherTenantId = Guid.CreateVersion7();
        var dataOwnerId = Guid.CreateVersion7();
        var linkId = Guid.CreateVersion7();
        using (var db = _db.CreateContext())
        {
            db.Add(new TenantEntity { Id = otherTenantId, Slug = "alice", DisplayName = "Alice", IsActive = true });
            db.Subjects.Add(new SubjectEntity { Id = dataOwnerId, Name = "Alice", IsActive = true });
            db.TenantMembers.Add(new TenantMemberEntity { Id = Guid.CreateVersion7(), TenantId = otherTenantId, SubjectId = subjectId });
            db.OAuthGrants.Add(new OAuthGrantEntity
            {
                Id = linkId,
                TenantId = otherTenantId,
                SubjectId = dataOwnerId,
                CreatedBySubjectId = subjectId,
                GrantType = OAuthGrantTypes.Guest,
                Scopes = [Scope.GlucoseRead],
                TokenHash = linkId.ToString("N"),
                ExpiresAt = _time.GetUtcNow().UtcDateTime.AddDays(7),
            });
            db.SaveChanges();
        }

        await _service.ResetAsync();

        await using var check = _db.CreateContext();
        var link = await check.OAuthGrants.IgnoreQueryFilters().SingleAsync(g => g.Id == linkId);
        link.RevokedAt.Should().NotBeNull("a link the publicly-obtainable account handed out must not outlive it");
        (await check.Subjects.AnyAsync(s => s.Id == subjectId)).Should().BeFalse();
    }

    [Fact]
    public async Task ResetAsync_ReturnsNull_WhenNoDemoTenantExists()
    {
        var result = await _service.ResetAsync();

        result.Should().BeNull();
        _tenantService.Verify(
            t => t.SeedAfterResetAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Seeds a provisioned demo tenant: roles, Public membership, demo member, demo config.</summary>
    private Guid SeedDemoTenant()
    {
        using var db = _db.CreateContext();

        var tenant = new TenantEntity
        {
            Id = Guid.CreateVersion7(),
            Slug = DemoSlug,
            DisplayName = "Nocturne Demo",
            IsActive = true,
            IsDemo = true,
            ShareToken = ShareToken,
            ShareTokenSetAt = DateTime.UtcNow,
            OnboardingCompletedAt = DateTime.UtcNow,
        };
        db.Add(tenant);
        db.Set<TenantDemoConfigEntity>().Add(new TenantDemoConfigEntity
        {
            TenantId = tenant.Id,
            ResetIntervalMinutes = 1440,
            NextVisitorResetAt = NextVisitorReset,
            BackfillDays = 90,
            IntervalMinutes = 5,
        });
        db.SaveChanges();

        SeedRolesAndPublicMemberAsync(tenant.Id).GetAwaiter().GetResult();
        _service.ConfigureAccessAsync(tenant.Id).GetAwaiter().GetResult();

        return tenant.Id;
    }

    private static DemoClinicPerson Person(string key) => DemoClinic.People.Single(p => p.Key == key);

    /// <summary>
    /// Checks how often the service logged at <paramref name="level"/> a message containing <paramref name="text"/> with an
    /// exception of <paramref name="exceptionType"/>, or with any exception or none when it is null.
    /// </summary>
    private void VerifyLogged(LogLevel level, string text, Type? exceptionType, Times times) =>
        _logger.Verify(
            l => l.Log(
                level,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => LoggedState.Text(state).Contains(text)),
                It.Is<Exception?>(e => exceptionType == null || exceptionType.IsInstanceOfType(e)),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            times);

    /// <summary>The site of <paramref name="person"/> and its owner membership.</summary>
    private async Task<(Guid SiteId, TenantMemberEntity Owner)> PersonOwnerAsync(DemoClinicPerson person)
    {
        await using var db = _db.CreateContext();
        var siteId = await db.Tenants.Where(t => t.Slug == DemoClinic.SlugOf(DemoSlug, person)).Select(t => t.Id).SingleAsync();
        var owner = await db.TenantMembers
            .Include(m => m.Subject)
            .Include(m => m.MemberRoles).ThenInclude(r => r.TenantRole)
            .SingleAsync(m => m.TenantId == siteId && m.Username == DemoTenantService.PersonOwnerUsername);
        return (siteId, owner);
    }

    private async Task<List<Guid>> AllPersonOwnersAsync()
    {
        var owners = new List<Guid>();
        foreach (var person in DemoClinic.People)
            owners.Add((await PersonOwnerAsync(person)).Owner.SubjectId);
        return owners;
    }

    /// <summary>Configuration and data a visitor could leave behind, all of which a reset must clear.</summary>
    private void SeedVisitorChanges(Guid tenantId)
    {
        using var db = _db.CreateContext();
        db.TenantId = tenantId;

        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = "Visitor rule",
        });
        db.TrackerDefinitions.Add(new TrackerDefinitionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = "Visitor tracker",
        });
        db.Foods.Add(new FoodEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = "Visitor food",
        });
        db.SensorGlucose.Add(new SensorGlucoseEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Timestamp = DateTime.UtcNow,
            Mgdl = 120,
        });

        // A member the visitor invited, plus its subject.
        var invited = new SubjectEntity
        {
            Id = Guid.CreateVersion7(),
            Name = "Invited",
            Username = "invited",
            IsActive = true,
        };
        db.Subjects.Add(invited);
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            SubjectId = invited.Id,
        });

        db.SaveChanges();
    }

    private async Task<TenantCreatedDto> CreateTenantAsync(string slug, string name)
    {
        var tenant = new TenantEntity { Id = Guid.CreateVersion7(), Slug = slug, DisplayName = name, IsActive = true };
        await using (var db = _db.CreateContext())
        {
            db.Add(tenant);
            await db.SaveChangesAsync();
        }

        await SeedRolesAndPublicMemberAsync(tenant.Id);
        return new TenantCreatedDto(tenant.Id, slug, name, true, DateTime.UtcNow);
    }

    /// <summary>
    /// Mirrors the seed-roles + Public-membership half of provisioning, and reproduces the
    /// state an already-provisioned demo tenant is in: the code this branch replaced assigned
    /// the seed <c>admin</c> role to the Public membership, so production carries one and
    /// provisioning has to remove it. Without that role here, the assertion that the Public
    /// membership ends with none would only pin "does not add one".
    /// </summary>
    private async Task SeedRolesAndPublicMemberAsync(Guid tenantId)
    {
        await using var db = _db.CreateContext();

        var roles = new Dictionary<string, Guid>();
        foreach (var (slug, permissions) in RoleSeeds.Permissions)
        {
            var roleId = Guid.CreateVersion7();
            roles[slug] = roleId;
            db.TenantRoles.Add(new TenantRoleEntity
            {
                Id = roleId,
                TenantId = tenantId,
                Name = RoleSeeds.DisplayNames[slug],
                Slug = slug,
                Permissions = new List<string>(permissions),
                IsSystem = true,
            });
        }

        var publicSubject = await db.Subjects
            .FirstOrDefaultAsync(s => s.IsSystemSubject && s.Name == PublicSubjectFilter.PublicSubjectName);

        if (publicSubject is null)
        {
            publicSubject = new SubjectEntity
            {
                Id = Guid.CreateVersion7(),
                Name = "Public",
                IsSystemSubject = true,
                IsActive = true,
            };
            db.Subjects.Add(publicSubject);
        }

        var publicMemberId = Guid.CreateVersion7();
        db.TenantMembers.Add(new TenantMemberEntity
        {
            Id = publicMemberId,
            TenantId = tenantId,
            SubjectId = publicSubject.Id,
            LimitTo24Hours = true,
            Label = "Public Access",
        });

        db.TenantMemberRoles.Add(new TenantMemberRoleEntity
        {
            Id = Guid.CreateVersion7(),
            TenantMemberId = publicMemberId,
            TenantRoleId = roles[RoleSeeds.Admin],
            SysCreatedAt = DateTime.UtcNow,
        });

        await db.SaveChangesAsync();
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }
}
