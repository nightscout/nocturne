using Nocturne.Core.Models.Identity;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Tests.Shared.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Linq.Expressions;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using static Nocturne.API.Tests.Services.Identity.TenantOverviewTestKit;

namespace Nocturne.API.Tests.Services.Identity;

[Trait("Category", "Unit")]
public partial class TenantOverviewServiceTests : TenantOverviewDatabases
{
    private static readonly TenantOverviewThresholds Defaults = new(55, 80, 180, 260);

    // ---- membership filtering ----

    [Fact]
    public async Task GetOverview_filtersMembershipsByPermissionAndTenantState()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();

        SeedMembership(options, subjectId, "included", [Scope.GlucoseRead]);
        SeedMembership(options, subjectId, "superuser", [Scope.FullAccess]);
        SeedMembership(options, subjectId, "readwrite", [Scope.GlucoseReadWrite]);
        SeedMembership(options, subjectId, "direct-only", rolePermissions: null,
            directPermissions: [Scope.GlucoseRead]);
        SeedMembership(options, subjectId, "no-glucose", [Scope.TreatmentsRead]);
        SeedMembership(options, subjectId, "inactive", [Scope.GlucoseRead], tenantActive: false);
        SeedMembership(options, Guid.NewGuid(), "other-subject", [Scope.GlucoseRead]);

        var service = NewService(options);
        var response = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        response.Tenants.Select(t => t.Slug).Should().BeEquivalentTo(
            ["included", "superuser", "readwrite", "direct-only"]);
        response.Tenants.Should().OnlyContain(t =>
            t.Status == GlucoseStatus.Unknown && t.Latest == null);
    }

    [Fact]
    public async Task GetOverview_seesTenantsFromTheMembershipAlone()
    {
        // A login carries no scope grant: its JWT permission claims come from the subject's
        // GLOBAL roles, which are empty for a member who joined by invite. Intersecting against
        // them would empty the overview for every non-owner membership.
        var subjectId = Guid.NewGuid();
        var options = NewOptions();

        SeedMembership(options, subjectId, "member-tenant", [Scope.GlucoseRead]);
        SeedMembership(options, subjectId, "admin-tenant",
            RoleSeeds.Permissions[RoleSeeds.Admin]);
        SeedMembership(options, subjectId, "owner-tenant", [Scope.FullAccess]);
        SeedMembership(options, subjectId, "no-glucose", [Scope.TreatmentsRead]);
        SeedMembership(options, subjectId, "denied",
            RoleSeeds.Permissions[RoleSeeds.Denied]);

        var service = NewService(options);

        var session = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);
        session.Tenants.Select(t => t.Slug).Should().BeEquivalentTo(
            ["member-tenant", "admin-tenant", "owner-tenant"]);
    }

    [Fact]
    public async Task GetGlucoseReadTenants_leavesOutATenantWhoseMembershipHasEnded()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 22, 9, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var ended = SeedMembership(options, subjectId, "ended", [Scope.GlucoseRead], accessEndsAt: now.AddSeconds(-1));
        SeedMembership(options, subjectId, "ending-later", [Scope.GlucoseRead], accessEndsAt: now.AddSeconds(1));

        var service = NewService(options, clock: clock);

        (await service.GetGlucoseReadTenantsAsync(subjectId))
            .Select(t => t.Tenant.Slug).Should().Equal("ending-later");
        (await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty))
            .Tenants.Select(i => i.Slug).Should().Equal("ending-later");
        (await service.GetPersonAsync(subjectId, ended, OverviewRuleSet.All)).Should().BeNull();
    }

    [Fact]
    public async Task GetGlucoseReadTenants_seesTenantsFromTheMembershipAlone()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();

        SeedMembership(options, subjectId, "member-tenant", [Scope.GlucoseRead]);
        SeedMembership(options, subjectId, "admin-tenant",
            RoleSeeds.Permissions[RoleSeeds.Admin]);
        SeedMembership(options, subjectId, "no-glucose", [Scope.TreatmentsRead]);
        SeedMembership(options, subjectId, "denied",
            RoleSeeds.Permissions[RoleSeeds.Denied]);

        var service = NewService(options);

        var tenants = await service.GetGlucoseReadTenantsAsync(subjectId);
        tenants.Select(t => t.Tenant.Slug).Should().BeEquivalentTo(["member-tenant", "admin-tenant"]);
    }

    [Fact]
    public async Task GetGlucoseReadTenants_aSuperuserMembershipReachesTheCallerWhole()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "owner-tenant", [Scope.FullAccess]);

        var service = NewService(options);

        var tenants = await service.GetGlucoseReadTenantsAsync(subjectId);
        tenants.Single().AllowedScopes.Should().Contain(Scope.FullAccess);
    }

    // ---- alert permission gating ----

    [Fact]
    public async Task GetOverview_memberWithoutAlertsRead_hasNullAlertFields()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", [Scope.GlucoseRead]);
        SeedActiveExcursion(options, tenantId, AlertRuleSeverity.Warning);

        var service = NewService(options);
        var response = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        var item = response.Tenants.Should().ContainSingle().Subject;
        item.ActiveAlertCount.Should().BeNull();
        item.HighestActiveSeverity.Should().BeNull();
    }

    // ---- item building ----

    [Fact]
    public async Task GetOverview_classifiesLatestReadingAndCountsActiveAlerts()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();

        var tenantId = SeedMembership(options, subjectId, "family",
            [Scope.GlucoseRead, Scope.AlertsRead]);

        // One active excursion (warning) + one ended (critical, must not count).
        using (var db = new NocturneDbContext(options) { TenantId = tenantId })
        {
            var warningRule = new AlertRuleEntity
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Severity = AlertRuleSeverity.Warning,
                ConditionType = AlertConditionType.SignalLoss,
            };
            var criticalRule = new AlertRuleEntity
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Severity = AlertRuleSeverity.Critical,
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = """{"schema_version":2,"operator":"<","value":65}""",
            };
            db.AlertRules.AddRange(warningRule, criticalRule);
            db.AlertExcursions.AddRange(
                new AlertExcursionEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    AlertRuleId = warningRule.Id,
                    StartedAt = DateTime.UtcNow.AddMinutes(-10),
                },
                new AlertExcursionEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    AlertRuleId = criticalRule.Id,
                    StartedAt = DateTime.UtcNow.AddHours(-3),
                    EndedAt = DateTime.UtcNow.AddHours(-2),
                });
            db.SaveChanges();
        }

        var latest = new SensorGlucose
        {
            Mgdl = 62,
            Timestamp = DateTime.UtcNow.AddMinutes(-3),
            Direction = GlucoseDirection.SingleDown,
            Delta = -8,
            TrendRate = -1.6,
        };
        var service = NewService(options, latest);

        var response = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        var item = response.Tenants.Should().ContainSingle().Subject;
        item.Latest.Should().NotBeNull();
        item.Latest!.Mgdl.Should().Be(62);
        item.Latest.Direction.Should().Be(GlucoseDirection.SingleDown);
        // The enabled critical below-65 rule overrides the urgent-low default (55).
        item.Thresholds.UrgentLow.Should().Be(65);
        item.Status.Should().Be(GlucoseStatus.UrgentLow);
        item.ActiveAlertCount.Should().Be(1);
        item.HighestActiveSeverity.Should().Be(AlertRuleSeverity.Warning);
        item.LastReadingAt.Should().Be(latest.Timestamp);
    }

    [Fact]
    public async Task GetOverview_aReadingExactlyOnALimitItsRuleIncludes_hasTheStatusOfTheAlert()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", [Scope.GlucoseRead, Scope.AlertsRead]);
        SeedActiveExcursion(options, tenantId, AlertRuleSeverity.Warning,
            conditionParams: """{"schema_version":2,"operator":"<=","value":95}""");

        var response = await NewService(options, new SensorGlucose { Mgdl = 95, Timestamp = DateTime.UtcNow.AddMinutes(-2) })
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        var item = response.Tenants.Should().ContainSingle().Subject;
        item.Status.Should().Be(GlucoseStatus.Low);
        item.Thresholds.Should().Be(Defaults with { Low = 95 });
    }

    [Fact]
    public async Task GetOverview_otherTenantsRulesAndExcursions_doNotLeakAcrossTenants()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();

        var tenantA = SeedMembership(options, subjectId, "tenant-a",
            [Scope.GlucoseRead, Scope.AlertsRead]);
        var tenantB = SeedMembership(options, Guid.NewGuid(), "tenant-b", [Scope.GlucoseRead]);

        // Tenant B: an active critical excursion and a threshold rule that would move UrgentLow.
        SeedActiveExcursion(options, tenantB, AlertRuleSeverity.Critical,
            conditionParams: """{"schema_version":2,"operator":"<","value":100}""");

        var latest = new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-2) };
        var fakes = new Fakes();
        fakes.Data[tenantB] = new TenantData
        {
            Recent = [new SensorGlucose { Mgdl = 40, Timestamp = DateTime.UtcNow.AddMinutes(-1) }],
            OnBoard = OnBoard(iob: 9, cob: 90),
            Pump = new PumpSnapshot { Reservoir = 3, BatteryPercent = 4, Timestamp = DateTime.UtcNow },
            Trackers = [EventTracker("b-tracker", hoursUntil: 1, NotificationUrgency.Urgent)],
        };
        var service = NewService(options, latest, fakes: fakes);
        var response = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        var item = response.Tenants.Should().ContainSingle().Subject;
        item.TenantId.Should().Be(tenantA);
        item.ActiveAlertCount.Should().Be(0);
        item.HighestActiveSeverity.Should().BeNull();
        item.Thresholds.Should().Be(Defaults);
        item.RecentReadings.Should().BeEmpty();
        item.Therapy.Should().BeNull();
        item.Devices.Should().BeNull();
        item.Trackers.Should().BeEmpty();
        item.Attention.Should().BeEmpty();
    }

    [Fact]
    public async Task GetOverview_twoTenantsInOneCall_eachItemCarriesOnlyItsOwnData()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var all = new List<string> { Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.AlertsRead };
        var tenantA = SeedMembership(options, subjectId, "tenant-a", all);
        var tenantB = SeedMembership(options, subjectId, "tenant-b", all);

        var now = DateTime.UtcNow;
        var fakes = new Fakes();
        fakes.Data[tenantA] = new TenantData
        {
            Latest = new SensorGlucose { Mgdl = 100, Timestamp = now.AddMinutes(-1) },
            Recent = [new SensorGlucose { Mgdl = 100, Timestamp = now.AddMinutes(-1) }],
            OnBoard = OnBoard(iob: 1.5, cob: 10),
            Pump = new PumpSnapshot { Reservoir = 120, BatteryPercent = 80, Timestamp = now.AddMinutes(-2) },
            Trackers = [EventTracker("a-site", hoursUntil: 1, NotificationUrgency.Warn)],
        };
        fakes.Data[tenantB] = new TenantData
        {
            Latest = new SensorGlucose { Mgdl = 50, Timestamp = now.AddMinutes(-1) },
            Recent = [new SensorGlucose { Mgdl = 50, Timestamp = now.AddMinutes(-1) }],
            OnBoard = OnBoard(iob: 4, cob: 40),
            Pump = new PumpSnapshot { Reservoir = 10, BatteryPercent = 5, Timestamp = now.AddMinutes(-3) },
            Trackers = [EventTracker("b-sensor", hoursUntil: 1, NotificationUrgency.Hazard)],
        };

        var response = await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        var a = response.Tenants.Single(t => t.TenantId == tenantA);
        a.RecentReadings.Select(r => r.Mgdl).Should().Equal(100);
        a.Therapy.Should().Be(new TenantOverviewTherapy(1.5, true, 10, true));
        a.Devices!.ReservoirUnits.Should().Be(120);
        a.Trackers!.Select(t => t.Name).Should().Equal("a-site");
        a.Attention.Select(r => r.TrackerName).Should().NotContain("b-sensor");

        var b = response.Tenants.Single(t => t.TenantId == tenantB);
        b.RecentReadings.Select(r => r.Mgdl).Should().Equal(50);
        b.Therapy.Should().Be(new TenantOverviewTherapy(4, true, 40, true));
        b.Devices!.ReservoirUnits.Should().Be(10);
        b.Trackers!.Select(t => t.Name).Should().Equal("b-sensor");
        b.Attention.Select(r => r.TrackerName).Should().NotContain("a-site");
    }

    [Fact]
    public async Task GetOverview_oneTenantFailing_returnsFallbackItemAndOthersIntact()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();

        var okTenant = SeedMembership(options, subjectId, "ok-tenant", [Scope.GlucoseRead]);
        var badTenant = SeedMembership(options, subjectId, "bad-tenant", [Scope.GlucoseRead]);

        var latest = new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-2) };
        var service = NewService(options, latest, failingTenantId: badTenant);

        var response = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        response.Tenants.Should().HaveCount(2);

        var ok = response.Tenants.Single(t => t.TenantId == okTenant);
        ok.Status.Should().Be(GlucoseStatus.InRange);
        ok.Latest.Should().NotBeNull();

        var bad = response.Tenants.Single(t => t.TenantId == badTenant);
        bad.Status.Should().Be(GlucoseStatus.Unknown);
        bad.Latest.Should().BeNull();
        bad.ActiveAlertCount.Should().BeNull();
        bad.HighestActiveSeverity.Should().BeNull();
        bad.Thresholds.Should().Be(Defaults);
        bad.RecentReadings.Should().BeEmpty();
        bad.Therapy.Should().BeNull();
        bad.Devices.Should().BeNull();
        bad.Trackers.Should().BeNull();
        bad.Attention.Should().ContainSingle().Which.Should().Be(
            new TenantOverviewAttention(TenantOverviewAttentionKind.NoRecentReading, NotificationUrgency.Warn));
    }

    [Fact]
    public async Task GetOverview_failingTenantWithAFreshLastReading_carriesNoReason()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var badTenant = SeedMembership(
            options, subjectId, "bad-tenant", [Scope.GlucoseRead],
            lastReadingAt: DateTime.UtcNow.AddMinutes(-2));

        var service = NewService(options, latest: null, failingTenantId: badTenant);

        var response = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        var bad = response.Tenants.Single();
        bad.Status.Should().Be(GlucoseStatus.Unknown);
        bad.Attention.Should().BeEmpty("a reading two minutes old is not a missing reading");
    }

    [Fact]
    public async Task GetOverview_failingTenantWithAnOldLastReading_isStaleWithItsAge()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var badTenant = SeedMembership(
            options, subjectId, "bad-tenant", [Scope.GlucoseRead],
            lastReadingAt: DateTime.UtcNow.AddHours(-3));

        var service = NewService(options, latest: null, failingTenantId: badTenant);

        var response = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        var bad = response.Tenants.Single();
        bad.Status.Should().Be(GlucoseStatus.Stale);
        var reason = bad.Attention.Should().ContainSingle().Subject;
        reason.Kind.Should().Be(TenantOverviewAttentionKind.NoRecentReading);
        reason.MinutesSinceReading.Should().BeInRange(179, 181);
    }

    [Theory]
    [InlineData(true, 95, GlucoseStatus.Low)]
    [InlineData(false, 80, GlucoseStatus.InRange)]
    public async Task GetOverview_aRuleBelowTheTarget_readsThatPersonsTargetForAReaderOfTheProfile(
        bool readsProfile, double low, GlucoseStatus status)
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        // Every other scope is held, so only the therapy profile's opens the target.
        List<string> scopes = [Scope.GlucoseRead, Scope.AlertsRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.ReportsRead];
        if (readsProfile)
            scopes.Add(Scope.TherapyRead);
        var person = SeedMembership(options, subjectId, "person", scopes);
        var other = SeedMembership(options, subjectId, "other", scopes);
        const string belowTarget = """{"schema_version":2,"operator":"<","value_from":{"fact":"target_low"}}""";
        SeedActiveExcursion(options, person, AlertRuleSeverity.Warning, belowTarget);
        SeedActiveExcursion(options, other, AlertRuleSeverity.Warning, belowTarget);

        var fakes = new Fakes();
        fakes.Data[person] = new TenantData { Target = (95, 140) };
        fakes.Data[other] = new TenantData { Target = (72, 140) };
        var latest = new SensorGlucose { Mgdl = 90, Timestamp = DateTime.UtcNow.AddMinutes(-2) };

        var tenants = (await NewService(options, latest, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants;

        var item = tenants.Single(t => t.TenantId == person);
        item.Thresholds.Should().Be(Defaults with { Low = low });
        item.Status.Should().Be(status);
        tenants.Single(t => t.TenantId == other).Thresholds.Low.Should().Be(readsProfile ? 72 : Defaults.Low);
    }

    [Fact]
    public async Task GetOverview_malformedThresholdRule_isSkippedAndReadingPreserved()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", [Scope.GlucoseRead]);

        using (var db = new NocturneDbContext(options) { TenantId = tenantId })
        {
            db.AlertRules.AddRange(
                new AlertRuleEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    Severity = AlertRuleSeverity.Warning,
                    ConditionType = AlertConditionType.Threshold,
                    ConditionParams = """{"schema_version":2,"value":90}""", // no direction
                },
                new AlertRuleEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    Severity = AlertRuleSeverity.Critical,
                    ConditionType = AlertConditionType.Threshold,
                    ConditionParams = """{"schema_version":2,"operator":"<","value":60}""",
                });
            db.SaveChanges();
        }

        var latest = new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-2) };
        var service = NewService(options, latest);
        var response = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        var item = response.Tenants.Should().ContainSingle().Subject;
        // The bad rule is skipped, the good rule still applies, and the reading survives.
        item.Latest.Should().NotBeNull();
        item.Status.Should().Be(GlucoseStatus.InRange);
        item.Thresholds.UrgentLow.Should().Be(60);
        item.Thresholds.Low.Should().Be(Defaults.Low);
    }

    // ---- history clamp ----

    [Fact]
    public async Task GetOverview_readsEachTenantUnderTheCallersClampThere()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var oldReading = DateTime.UtcNow.AddDays(-3);
        var clampedTenant = SeedMembership(options, subjectId, "clamped", [Scope.GlucoseRead],
            limitTo24Hours: true, lastReadingAt: oldReading);
        var fullTenant = SeedMembership(options, subjectId, "full", [Scope.GlucoseRead],
            lastReadingAt: oldReading);
        var exemptTenant = SeedMembership(options, subjectId, "exempt", [Scope.TenantSettings, Scope.GlucoseRead],
            limitTo24Hours: true, lastReadingAt: oldReading);
        var ownerTenant = SeedMembership(options, subjectId, "owner", rolePermissions: null,
            directPermissions: [Scope.FullAccess], limitTo24Hours: true, lastReadingAt: oldReading);

        var (service, clampSeen, contextClampSeen) = NewClampObservingService(options);
        var response = await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        contextClampSeen.Should().Equal(clampSeen, "the alert and threshold reads run under the same clamp as the glucose read");

        clampSeen[clampedTenant].Should().BeTrue("the glucose read must run under the membership's clamp");
        clampSeen[fullTenant].Should().BeFalse();
        clampSeen[exemptTenant].Should().BeFalse("a tenant.settings holder is never clamped");
        clampSeen[ownerTenant].Should().BeFalse("an owner is never clamped by the membership flag");
        response.Tenants.Single(t => t.Slug == "owner").LastReadingAt.Should().Be(oldReading);
        response.Tenants.Single(t => t.Slug == "clamped").LastReadingAt.Should().BeNull(
            "the denormalised last-reading time would reveal a reading older than 24 hours");
        response.Tenants.Single(t => t.Slug == "full").LastReadingAt.Should().Be(oldReading);
    }

    [Fact]
    public async Task GetOverview_aClampedCredential_isClampedOnEveryTenant()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "full", [Scope.GlucoseRead]);
        var ownerTenant = SeedMembership(options, subjectId, "owner", [Scope.FullAccess]);

        var (service, clampSeen, _) = NewClampObservingService(options);
        await service.GetOverviewAsync(
            subjectId, OverviewRuleSet.All, PeopleQuery.Empty, credentialLimitTo24Hours: true);

        clampSeen[tenantId].Should().BeTrue();
        clampSeen[ownerTenant].Should().BeTrue("the exemption covers the membership flag, not a limit on the token");
    }

    /// <summary>
    /// A service whose per-tenant scopes carry a real <see cref="ICategoryReadContext"/>, recording
    /// whether it was history-clamped when that tenant's latest glucose was read.
    /// </summary>
    private static (TenantOverviewService Service, Dictionary<Guid, bool> ClampSeen, Dictionary<Guid, bool> ContextClampSeen)
        NewClampObservingService(DbContextOptions<NocturneDbContext> options)
    {
        var clampSeen = new Dictionary<Guid, bool>();
        var contextClampSeen = new Dictionary<Guid, bool>();
        var services = new ServiceCollection();
        services.AddScoped<ScopeConnection>();
        services.AddScoped<INocturneDbContextFactory>(sp => new ScopeContextFactory(
            options,
            () => sp.GetRequiredService<ITenantAccessor>().TenantId,
            sp.GetRequiredService<ICategoryReadContext>(),
            contextClampSeen));
        services.AddScoped<ICategoryReadContext>(_ => new Nocturne.Infrastructure.Data.Services.CategoryReadContext());
        services.AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor());
        services.AddScoped<IAlertRepository>(sp => new AlertRepository(sp.GetRequiredService<INocturneDbContextFactory>()));
        services.AddScoped(_ => Mock.Of<ITargetRangeResolver>());
        services.AddScoped(sp =>
        {
            var category = sp.GetRequiredService<ICategoryReadContext>();
            var accessor = sp.GetRequiredService<ITenantAccessor>();
            var canonical = new Mock<ICanonicalGlucoseService>();
            canonical.Setup(s => s.GetLatestTrustedAsync(It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    lock (clampSeen)
                        clampSeen[accessor.TenantId] = category.IsHistoryClamped;
                    return Task.FromResult<SensorGlucose?>(null);
                });
            canonical.Setup(s => s.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<SensorGlucose>());
            return canonical.Object;
        });
        var iobCob = new Mock<IIobCobReader>();
        iobCob.Setup(r => r.ReadTotalAsync(It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnBoard(0, 0, insulin: false, carbs: false));
        services.AddScoped(_ => iobCob.Object);
        var pumps = new Mock<IPumpSnapshotRepository>();
        pumps.Setup(r => r.GetLatestAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PumpSnapshot?)null);
        services.AddScoped(_ => pumps.Object);
        var trackers = new Mock<ITrackerRepository>();
        trackers.Setup(r => r.GetActiveInstancesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<TrackerInstance>());
        services.AddScoped(_ => trackers.Object);
        var provider = services.BuildServiceProvider();

        var service = new TenantOverviewService(
            new TenantMembershipRepository(TestDbContextFactory.ForOptions(options), AccountLinkRoutes.Off),
            TenantOverviewTestKit.InNoGroup().Object,
            provider.CreateScope().ServiceProvider,
            new GlucoseStatusClassifier(
                new ConfigurationBuilder().Build(), NullLogger<GlucoseStatusClassifier>.Instance),
            Mock.Of<IViewerFlagRules>(),
            TimeProvider.System,
            NullLogger<TenantOverviewService>.Instance);
        return (service, clampSeen, contextClampSeen);
    }

    // ---- recent readings ----

    [Fact]
    public async Task GetOverview_recentReadings_areOldestFirstAndOnePerFiveMinuteBucket()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "family", [Scope.GlucoseRead]);

        var bucketStart = new DateTime(
            (DateTime.UtcNow.AddHours(-1).Ticks / TimeSpan.FromMinutes(5).Ticks) * TimeSpan.FromMinutes(5).Ticks,
            DateTimeKind.Utc);
        var fakes = new Fakes();
        fakes.Default = new TenantData
        {
            Recent =
            [
                new SensorGlucose { Mgdl = 130, Timestamp = bucketStart.AddMinutes(10).AddSeconds(30) },
                new SensorGlucose { Mgdl = 120, Timestamp = bucketStart.AddMinutes(5).AddSeconds(10) },
                new SensorGlucose { Mgdl = 111, Timestamp = bucketStart.AddMinutes(4).AddSeconds(50) },
                new SensorGlucose { Mgdl = 110, Timestamp = bucketStart.AddMinutes(2) },
                new SensorGlucose { Mgdl = 100, Timestamp = bucketStart.AddSeconds(5) },
            ],
        };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.RecentReadings.Should().Equal(
            new TenantOverviewPoint(bucketStart.AddMinutes(4).AddSeconds(50), 111),
            new TenantOverviewPoint(bucketStart.AddMinutes(5).AddSeconds(10), 120),
            new TenantOverviewPoint(bucketStart.AddMinutes(10).AddSeconds(30), 130));
    }

    [Fact]
    public void ThinToBuckets_marksTheBucketAfterAGap_whicheverReadingOfItIsKept()
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        SensorGlucose At(double minutes) => new() { Mgdl = 100, Timestamp = start.AddMinutes(minutes) };
        // One reading a minute, four minutes without one (shorter than a bucket), then twenty.
        double[] minutes = [0, 1, 2, 3, 4, 8, 9, 10, 11, 31, 32, 33];

        var points = TenantOverviewService.ThinToBuckets(minutes.Select(At).Reverse());

        points.Select(p => ((p.Timestamp - start).TotalMinutes, p.StartsRun))
            .Should().Equal((4, false), (9, false), (11, false), (33, true));
    }

    [Fact]
    public async Task GetOverview_recentReadings_askForTheLastThreeHoursAndAreEmptyWithNone()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "family", [Scope.GlucoseRead]);
        var fakes = new Fakes();

        var before = DateTime.UtcNow;
        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();
        var after = DateTime.UtcNow;

        item.RecentReadings.Should().BeEmpty();
        fakes.Canonical.Verify(s => s.GetRecentAsync(
            It.Is<DateTime>(since => since >= before.AddHours(-3) && since <= after.AddHours(-3)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetOverview_latestAndTrace_leaveOutInvalidReadings()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "family", [Scope.GlucoseRead]);
        var fakes = new Fakes();
        fakes.Default = new TenantData
        {
            Recent =
            [
                new SensorGlucose { Mgdl = 40, Timestamp = DateTime.UtcNow.AddMinutes(-5), Quality = SensorGlucoseQuality.Invalid },
                new SensorGlucose { Mgdl = 118, Timestamp = DateTime.UtcNow.AddMinutes(-20) },
            ],
        };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Latest!.Mgdl.Should().Be(118);
        item.RecentReadings.Select(p => p.Mgdl).Should().Equal(118);
        fakes.Canonical.Verify(s => s.GetLatestTrustedAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetOverview_aClampedMember_stillGetsTheThreeHourTrace()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "clamped", [Scope.GlucoseRead], limitTo24Hours: true);
        var fakes = new Fakes();
        fakes.Default = new TenantData
        {
            Recent = [new SensorGlucose { Mgdl = 110, Timestamp = DateTime.UtcNow.AddMinutes(-20) }],
        };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.RecentReadings.Should().ContainSingle().Which.Mgdl.Should().Be(110);
    }

    // ---- therapy, devices and trackers: gated by their own scope ----

    [Fact]
    public async Task GetOverview_therapy_isNullWithoutTreatmentsReadAndNeverFetched()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "without", [Scope.GlucoseRead, Scope.DevicesRead, Scope.AlertsRead]);
        var fakes = new Fakes();
        fakes.Default = new TenantData { OnBoard = OnBoard(iob: 2.348, cob: 12.4) };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Therapy.Should().BeNull();
        fakes.IobCob.Verify(
            r => r.ReadTotalAsync(It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetOverview_therapy_isPresentWithTreatmentsReadAndKnownOnlyWhenSomethingStandsBehindIt()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "with", [Scope.GlucoseRead, Scope.TreatmentsRead]);
        var fakes = new Fakes();
        fakes.Default = new TenantData { OnBoard = OnBoard(iob: 2.348, cob: 12.4) };

        var service = NewService(options, fakes: fakes);
        var item = (await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty))
            .Tenants.Single();
        item.Therapy.Should().Be(new TenantOverviewTherapy(2.35, true, 12, true));

        fakes.Default = new TenantData { OnBoard = OnBoard(iob: 0, cob: 0, insulin: false, carbs: false) };
        item = (await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty))
            .Tenants.Single();
        item.Therapy.Should().Be(new TenantOverviewTherapy(0, false, 0, false));
    }

    [Fact]
    public async Task GetOverview_devices_areNullWithoutDevicesReadAndNeverFetched()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "without", [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.AlertsRead]);
        var fakes = new Fakes();
        fakes.Default = new TenantData { Pump = new PumpSnapshot { Reservoir = 50, Timestamp = DateTime.UtcNow } };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Devices.Should().BeNull();
        fakes.Pumps.Verify(r => r.GetLatestAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetOverview_devices_arePresentWithDevicesReadAndEmptyWithoutASnapshot()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "with", [Scope.GlucoseRead, Scope.DevicesRead]);
        var uploadedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 240).UtcDateTime;
        var pumpReadAt = uploadedAt.AddHours(-20);
        var fakes = new Fakes();
        fakes.Default = new TenantData
        {
            Pump = new PumpSnapshot
            {
                Reservoir = 87.5,
                BatteryPercent = 60,
                Timestamp = uploadedAt,
                Clock = pumpReadAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            },
        };

        var service = NewService(options, fakes: fakes);
        var item = (await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty))
            .Tenants.Single();
        item.Devices.Should().Be(new TenantOverviewDevices(87.5, pumpReadAt, 60, pumpReadAt));

        fakes.Default = new TenantData();
        item = (await service.GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty))
            .Tenants.Single();
        item.Devices.Should().Be(new TenantOverviewDevices(null, null, null, null));
    }

    [Fact]
    public async Task GetOverview_trackers_areNullWithoutAlertsReadAndNeverFetched()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "without", [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead]);
        var fakes = new Fakes();
        fakes.Default = new TenantData { Trackers = [EventTracker("site", hoursUntil: 1, NotificationUrgency.Urgent)] };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Trackers.Should().BeNull();
        item.Attention.Should().NotContain(r => r.Kind == TenantOverviewAttentionKind.TrackerDue);
        fakes.Trackers.Verify(r => r.GetActiveInstancesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetOverview_trackers_arePresentWithAlertsRead()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "with", [Scope.GlucoseRead, Scope.AlertsRead]);
        var fakes = new Fakes();
        fakes.Default = new TenantData { Trackers = [EventTracker("site", hoursUntil: 1, NotificationUrgency.Warn)] };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Trackers.Should().ContainSingle().Which.Name.Should().Be("site");
    }

    [Fact]
    public async Task GetOverview_aTrackerBeforeItsFirstStep_hasNoUrgencyAndBuildsNoTrackerDue()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "with", [Scope.GlucoseRead, Scope.AlertsRead]);
        var fakes = new Fakes();
        fakes.Default = new TenantData
        {
            Trackers = [EventTracker("early", hoursUntil: 30, NotificationUrgency.Urgent)],
        };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Trackers.Should().ContainSingle().Which.Urgency.Should().BeNull();
        item.Attention.Should().NotContain(r => r.Kind == TenantOverviewAttentionKind.TrackerDue);
    }

    [Fact]
    public async Task GetOverview_trackers_followTheScheduleRuleForTheirVisibility()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "with", [Scope.GlucoseRead, Scope.AlertsRead]);
        var fakes = new Fakes();
        fakes.Default = new TenantData
        {
            Trackers =
            [
                EventTracker("not-yet", hoursUntil: 30, NotificationUrgency.Warn, DashboardVisibility.Warn),
                EventTracker("reached", hoursUntil: 20, NotificationUrgency.Warn, DashboardVisibility.Warn),
                EventTracker("hidden", hoursUntil: 20, NotificationUrgency.Warn, DashboardVisibility.Off),
            ],
        };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Trackers!.Select(t => t.Name).Should().Equal("reached");
    }

    // ---- attention ----

    [Theory]
    [InlineData(50, NotificationUrgency.Urgent)]
    [InlineData(70, NotificationUrgency.Hazard)]
    [InlineData(270, NotificationUrgency.Hazard)]
    public async Task GetOverview_aReadingOutOfRange_buildsGlucoseOutOfRangeAtItsLevel(
        double mgdl, NotificationUrgency level)
    {
        var item = await OverviewOf(
            new SensorGlucose { Mgdl = mgdl, Timestamp = DateTime.UtcNow.AddMinutes(-1) });

        item.Attention.Should().ContainSingle().Which.Should().Be(
            new TenantOverviewAttention(TenantOverviewAttentionKind.GlucoseOutOfRange, level));
    }

    [Theory]
    [InlineData(120)]
    [InlineData(200)]
    public async Task GetOverview_inRangeOrPlainHigh_buildsNoGlucoseReason(double mgdl)
    {
        var item = await OverviewOf(
            new SensorGlucose { Mgdl = mgdl, Timestamp = DateTime.UtcNow.AddMinutes(-1) });

        item.Attention.Should().BeEmpty();
    }

    [Theory]
    [InlineData(11, GlucoseStatus.UrgentLow, TenantOverviewAttentionKind.GlucoseOutOfRange, NotificationUrgency.Urgent)]
    [InlineData(13, GlucoseStatus.Stale, TenantOverviewAttentionKind.NoRecentReading, NotificationUrgency.Warn)]
    public async Task GetOverview_anUrgentLowPastTwelveMinutes_isNoRecentReading(
        int minutesAgo, GlucoseStatus status, TenantOverviewAttentionKind kind, NotificationUrgency level)
    {
        var item = await OverviewOf(
            new SensorGlucose { Mgdl = 40, Timestamp = DateTime.UtcNow.AddMinutes(-minutesAgo) });

        item.Status.Should().Be(status);
        var reason = item.Attention.Should().ContainSingle().Subject;
        reason.Kind.Should().Be(kind);
        reason.Level.Should().Be(level);
    }

    [Fact]
    public async Task GetOverview_servesTheChangeOfTheReadingsStream_notTheDeltaItCarries()
    {
        var latest = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Mgdl = 120,
            Delta = 40,
            Timestamp = DateTime.UtcNow.AddMinutes(-1),
        };
        var before = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Mgdl = 113,
            Timestamp = latest.Timestamp.AddMinutes(-5),
        };

        (await OverviewOf(latest, before)).Latest!.Delta.Should().Be(7);
        (await OverviewOf(latest)).Latest!.Delta.Should().BeNull();
    }

    [Fact]
    public async Task GetOverview_aStaleReading_buildsNoRecentReadingWithTheMinutesSince()
    {
        var item = await OverviewOf(
            new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-40) });

        item.Status.Should().Be(GlucoseStatus.Stale);
        var reason = item.Attention.Should().ContainSingle().Subject;
        reason.Kind.Should().Be(TenantOverviewAttentionKind.NoRecentReading);
        reason.Level.Should().Be(NotificationUrgency.Warn);
        reason.MinutesSinceReading.Should().BeInRange(40, 41);
    }

    [Theory]
    [InlineData(10, GlucoseStatus.Unknown)]
    [InlineData(40, GlucoseStatus.Stale)]
    [InlineData(360, GlucoseStatus.Stale)]
    [InlineData(null, GlucoseStatus.Unknown)]
    public async Task GetOverview_aNewestReadingWithoutAValue_isNoLow_andTheSilenceCountsFromTheLastValue(
        int? valueMinutesAgo, GlucoseStatus status)
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "family", [Scope.GlucoseRead], lastReadingAt: DateTime.UtcNow.AddMinutes(-1));
        var valueless = new SensorGlucose { Mgdl = 0, Timestamp = DateTime.UtcNow.AddMinutes(-1) };
        var value = valueMinutesAgo is { } ago
            ? new SensorGlucose { Mgdl = 118, Timestamp = DateTime.UtcNow.AddMinutes(-ago) }
            : null;
        var inTrace = valueMinutesAgo < 180;
        var fakes = new Fakes
        {
            Default = new TenantData { Recent = inTrace ? [valueless, value!] : [valueless], LatestUsable = value },
        };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Latest.Should().BeNull();
        item.Status.Should().Be(status);
        item.LastReadingAt.Should().Be(value?.Timestamp);
        item.RecentReadings.Select(p => p.Mgdl).Should().Equal(inTrace ? [118] : []);
        item.Attention.Select(r => (r.Kind, r.MinutesSinceReading)).Should().Equal(
            valueMinutesAgo == 10 ? [] : [(TenantOverviewAttentionKind.NoRecentReading, valueMinutesAgo)]);
    }

    [Fact]
    public async Task GetOverview_carriesTheServersTime()
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "family", [Scope.GlucoseRead]);

        var response = await NewService(options).GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        response.ServerMills.Should().BeInRange(before, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task GetOverview_noReadingEver_buildsNoRecentReadingWithoutMinutes()
    {
        var item = await OverviewOf(latest: null);

        item.Attention.Should().ContainSingle().Which.Should().Be(
            new TenantOverviewAttention(TenantOverviewAttentionKind.NoRecentReading, NotificationUrgency.Warn));
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, NotificationUrgency.Urgent)]
    [InlineData(null, NotificationUrgency.Warn)]
    public void BuildAttention_anActiveAlert_takesItsLevelFromTheHighestSeverity(
        AlertRuleSeverity? severity, NotificationUrgency level)
    {
        var reasons = TenantOverviewService.BuildAttention(
            GlucoseStatus.InRange, lastReadingAt: DateTime.UtcNow.AddMinutes(-1),
            activeAlertCount: 2, severity, trackers: null, DateTime.UtcNow);

        reasons.Should().ContainSingle().Which.Should().Be(
            new TenantOverviewAttention(TenantOverviewAttentionKind.ActiveAlert, level));
    }

    [Fact]
    public async Task GetOverview_anActiveAlertIsAReasonOnlyWithAlertsRead()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var withScope = SeedMembership(options, subjectId, "with", [Scope.GlucoseRead, Scope.AlertsRead]);
        var withoutScope = SeedMembership(options, subjectId, "without", [Scope.GlucoseRead]);
        SeedActiveExcursion(options, withScope, AlertRuleSeverity.Critical, conditionParams: """{"schema_version":2,"operator":">","value":400}""");
        SeedActiveExcursion(options, withoutScope, AlertRuleSeverity.Critical, conditionParams: """{"schema_version":2,"operator":">","value":400}""");

        var latest = new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-1) };
        var response = await NewService(options, latest)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        var reason = response.Tenants.Single(t => t.TenantId == withScope).Attention.Should().ContainSingle().Subject;
        reason.Kind.Should().Be(TenantOverviewAttentionKind.ActiveAlert);
        reason.Level.Should().Be(NotificationUrgency.Urgent);
        reason.AlertNames.Should().Equal("Low");
        response.Tenants.Single(t => t.TenantId == withoutScope).Attention.Should().BeEmpty();
    }

    [Fact]
    public async Task GetOverview_anActiveAlertNamesEachActiveRuleOnce_mostSevereFirst()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "named", [Scope.GlucoseRead, Scope.AlertsRead]);
        SeedActiveExcursion(options, tenantId, AlertRuleSeverity.Warning, name: "Signal Loss");
        SeedActiveExcursion(options, tenantId, AlertRuleSeverity.Critical, name: "Urgent Low");
        SeedActiveExcursion(options, tenantId, AlertRuleSeverity.Warning, name: "Signal Loss");

        var latest = new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-1) };
        var item = (await NewService(options, latest)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty))
            .Tenants.Single();

        item.ActiveAlertCount.Should().Be(3);
        item.Attention.Single(r => r.Kind == TenantOverviewAttentionKind.ActiveAlert)
            .AlertNames.Should().Equal("Urgent Low", "Signal Loss");
    }

    [Fact]
    public async Task GetOverview_eachTrackerAtWarnOrAbove_buildsATrackerDueWithItsOwnUrgency()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "family", [Scope.GlucoseRead, Scope.AlertsRead]);
        var fakes = new Fakes();
        fakes.Default = new TenantData
        {
            Latest = new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-1) },
            Trackers =
            [
                EventTracker("calm", hoursUntil: 10, NotificationUrgency.Info),
                EventTracker("site", hoursUntil: 1, NotificationUrgency.Warn),
                EventTracker("sensor", hoursUntil: 1, NotificationUrgency.Hazard),
            ],
        };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Trackers.Should().HaveCount(3);
        item.Attention.Should().HaveCount(2);
        item.Attention.Select(r => (r.Kind, r.Level, r.TrackerName)).Should().Equal(
            (TenantOverviewAttentionKind.TrackerDue, NotificationUrgency.Hazard, "sensor"),
            (TenantOverviewAttentionKind.TrackerDue, NotificationUrgency.Warn, "site"));
        item.Attention.Should().OnlyContain(r => r.HoursUntilEvent >= 0.9 && r.HoursUntilEvent <= 1.0);
    }

    [Fact]
    public async Task GetOverview_reasonsAreOrderedMostSevereFirst()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", [Scope.GlucoseRead, Scope.AlertsRead]);
        SeedActiveExcursion(options, tenantId, AlertRuleSeverity.Warning, conditionParams: """{"schema_version":2,"operator":">","value":400}""");
        var fakes = new Fakes();
        fakes.Default = new TenantData
        {
            Latest = new SensorGlucose { Mgdl = 50, Timestamp = DateTime.UtcNow.AddMinutes(-1) },
        };

        var item = (await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();

        item.Attention.Select(r => r.Kind).Should().Equal(
            TenantOverviewAttentionKind.GlucoseOutOfRange, TenantOverviewAttentionKind.ActiveAlert);
    }

    // ---- display order ----

    [Fact]
    public void CompareForDisplay_putsPeopleWithAReasonFirstBySeverityThenEveryoneByName()
    {
        var items = new List<TenantOverviewItem>
        {
            ItemOf("quiet-b", "Bea"),
            ItemOf("urgent-z", "Zoe", NotificationUrgency.Urgent),
            ItemOf("quiet-a", "ann"),
            ItemOf("warn-b", "Bob", NotificationUrgency.Info, NotificationUrgency.Warn),
            ItemOf("warn-a", "Abe", NotificationUrgency.Warn),
            ItemOf("urgent-a", "Amy", NotificationUrgency.Hazard, NotificationUrgency.Urgent),
            ItemOf("b", "Cal"),
            ItemOf("a", "cal"),
        };

        items.Sort(TenantOverviewService.CompareForDisplay);

        items.Select(i => i.Slug).Should().Equal(
            "urgent-a", "urgent-z", "warn-a", "warn-b", "quiet-a", "quiet-b", "a", "b");
    }

    [Fact]
    public async Task GetOverview_returnsItemsInDisplayOrder()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var calm = SeedMembership(options, subjectId, "calm", [Scope.GlucoseRead]);
        var low = SeedMembership(options, subjectId, "low", [Scope.GlucoseRead]);
        var stale = SeedMembership(options, subjectId, "stale", [Scope.GlucoseRead]);
        var fakes = new Fakes();
        fakes.Data[calm] = new TenantData { Latest = new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-1) } };
        fakes.Data[low] = new TenantData { Latest = new SensorGlucose { Mgdl = 50, Timestamp = DateTime.UtcNow.AddMinutes(-1) } };
        fakes.Data[stale] = new TenantData { Latest = new SensorGlucose { Mgdl = 120, Timestamp = DateTime.UtcNow.AddMinutes(-90) } };

        var response = await NewService(options, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        response.Tenants.Select(t => t.Slug).Should().Equal("low", "stale", "calm");
    }

    private async Task<TenantOverviewItem> OverviewOf(SensorGlucose latest, SensorGlucose before)
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "family", [Scope.GlucoseRead]);
        var fakes = new Fakes { Default = new TenantData { Latest = latest, Stream = [before, latest] } };
        return (await NewService(options, latest, fakes: fakes)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();
    }

    private async Task<TenantOverviewItem> OverviewOf(SensorGlucose? latest)
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "family", [Scope.GlucoseRead]);
        return (await NewService(options, latest)
            .GetOverviewAsync(subjectId, OverviewRuleSet.All, PeopleQuery.Empty)).Tenants.Single();
    }

    private static TenantOverviewItem ItemOf(
        string slug, string displayName, params NotificationUrgency[] levels) =>
        new(Guid.NewGuid(), slug, displayName, null, null, GlucoseStatus.InRange, Defaults, null, null,
            [], null, null, null,
            levels.Select(l => new TenantOverviewAttention(TenantOverviewAttentionKind.TrackerDue, l)).ToList(),
            FirstGroupId: null);

    private static IobCobReading OnBoard(double iob, double cob, bool insulin = true, bool carbs = true) =>
        new(new IobResult { Iob = iob }, new CobResult { Cob = cob },
            new IobCobInputs([], [], carbs ? [new CarbIntake()] : [], PumpSuspensions.None))
        {
            InsulinInWindow = insulin,
        };

    private static TrackerInstance EventTracker(
        string name, double hoursUntil, NotificationUrgency urgency,
        DashboardVisibility visibility = DashboardVisibility.Always) =>
        new()
        {
            Id = Guid.NewGuid(),
            Definition = TrackerDefinition.Restore(
                Guid.NewGuid(),
                name,
                mode: TrackerMode.Event,
                dashboardVisibility: visibility,
                notificationThresholds: [new TrackerNotificationThreshold(Guid.NewGuid(), urgency, -24, null, 0)]),
            ScheduledAt = DateTime.UtcNow.AddHours(hoursUntil),
        };

    /// <summary>What one tenant's scope reads. A null member falls back to the call's default.</summary>
    private sealed class TenantData
    {
        public SensorGlucose? Latest { get; init; }
        public SensorGlucose? LatestUsable { get; init; }
        public IReadOnlyList<SensorGlucose>? Recent { get; init; }
        public IReadOnlyList<SensorGlucose>? Stream { get; init; }
        public IobCobReading? OnBoard { get; init; }
        public PumpSnapshot? Pump { get; init; }
        public TrackerInstance[]? Trackers { get; init; }
        public (double Low, double High)? Target { get; init; }
    }

    /// <summary>
    /// The calls the scopes' fakes made, for <c>Verify</c>. It answers nothing, so it has no <c>Setup</c>: an answer set
    /// on it would never reach a scope.
    /// </summary>
    private sealed class CallLog<T>
        where T : class
    {
        private readonly Mock<T> _calls = new();

        public T Object => _calls.Object;

        public void Verify<TResult>(Expression<Func<T, TResult>> call, Times times) => _calls.Verify(call, times);

        public void Verify<TResult>(Expression<Func<T, TResult>> call, Func<Times> times) => _calls.Verify(call, times);
    }

    private sealed class Fakes
    {
        public CallLog<ICanonicalGlucoseService> Canonical { get; } = new();
        public CallLog<IIobCobReader> IobCob { get; } = new();
        public CallLog<IPumpSnapshotRepository> Pumps { get; } = new();
        public CallLog<ITrackerRepository> Trackers { get; } = new();
        public Dictionary<Guid, TenantData> Data { get; } = [];
        public TenantData Default { get; set; } = new();

        /// <summary>Stands in for the recent glucose read of every scope when set, given the scope's tenant.</summary>
        public Func<Guid, Task<IReadOnlyList<SensorGlucose>>>? ReadRecent { get; set; }

        public TenantData For(Guid tenantId) => Data.GetValueOrDefault(tenantId) ?? Default;

        /// <summary>
        /// Each scope gets fakes that answer for the tenant its accessor holds, as production reads the scope's tenant.
        /// Every call is also made on the call logs above, for the tests that verify calls; what a scope answers is set
        /// through <see cref="Data"/>, <see cref="Default"/> and <see cref="ReadRecent"/>.
        /// </summary>
        public void Register(IServiceCollection services, SensorGlucose? latest, Guid? failingTenantId)
        {
            services.AddScoped(sp =>
            {
                var accessor = sp.GetRequiredService<ITenantAccessor>();
                var targets = new Mock<ITargetRangeResolver>();
                targets.Setup(t => t.FindBGTargetRangeAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => For(accessor.TenantId).Target);
                return targets.Object;
            });
            services.AddScoped(sp =>
            {
                var accessor = sp.GetRequiredService<ITenantAccessor>();
                var canonical = new Mock<ICanonicalGlucoseService>();
                canonical.Setup(s => s.GetLatestTrustedAsync(It.IsAny<CancellationToken>()))
                    .Returns((CancellationToken ct) =>
                    {
                        Canonical.Object.GetLatestTrustedAsync(ct);
                        return accessor.TenantId == failingTenantId
                            ? Task.FromException<SensorGlucose?>(new InvalidOperationException("boom"))
                            : Task.FromResult(For(accessor.TenantId).Latest ?? latest);
                    });
                canonical.Setup(s => s.GetLatestUsableAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .Returns((DateTime _, DateTime notAfter, CancellationToken _) =>
                    {
                        var data = For(accessor.TenantId);
                        var newest = data.Recent is [var first, ..] ? first : data.Latest ?? latest;
                        return Task.FromResult(newest?.Timestamp == notAfter ? data.LatestUsable : null);
                    });
                canonical.Setup(s => s.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .Returns((DateTime since, CancellationToken ct) =>
                    {
                        Canonical.Object.GetRecentAsync(since, ct);
                        return ReadRecent?.Invoke(accessor.TenantId)
                            ?? Task.FromResult<IReadOnlyList<SensorGlucose>>(For(accessor.TenantId).Recent ?? []);
                    });
                canonical.Setup(s => s.GetStreamSeriesAsync(
                        It.IsAny<SensorGlucose>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => (For(accessor.TenantId).Stream ?? []).Select(r => (r, (Guid?)null)).ToList());
                return canonical.Object;
            });
            services.AddScoped(sp =>
            {
                var accessor = sp.GetRequiredService<ITenantAccessor>();
                var iobCob = new Mock<IIobCobReader>();
                iobCob.Setup(r => r.ReadTotalAsync(It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .Returns((long at, bool live, CancellationToken ct) =>
                    {
                        IobCob.Object.ReadTotalAsync(at, live, ct);
                        return Task.FromResult(For(accessor.TenantId).OnBoard ?? OnBoard(0, 0, insulin: false, carbs: false));
                    });
                return iobCob.Object;
            });
            services.AddScoped(sp =>
            {
                var accessor = sp.GetRequiredService<ITenantAccessor>();
                var pumps = new Mock<IPumpSnapshotRepository>();
                pumps.Setup(r => r.GetLatestAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
                    .Returns((DateTime? asOf, CancellationToken ct) =>
                    {
                        Pumps.Object.GetLatestAsync(asOf, ct);
                        return Task.FromResult(For(accessor.TenantId).Pump);
                    });
                return pumps.Object;
            });
            services.AddScoped(sp =>
            {
                var accessor = sp.GetRequiredService<ITenantAccessor>();
                var trackers = new Mock<ITrackerRepository>();
                trackers.Setup(r => r.GetActiveInstancesAsync(It.IsAny<CancellationToken>()))
                    .Returns((CancellationToken ct) =>
                    {
                        Trackers.Object.GetActiveInstancesAsync(ct);
                        return Task.FromResult<IReadOnlyList<TrackerInstance>>(For(accessor.TenantId).Trackers ?? []);
                    });
                return trackers.Object;
            });
        }
    }

    // ---- helpers ----

    private static void SeedActiveExcursion(
        DbContextOptions<NocturneDbContext> options,
        Guid tenantId,
        AlertRuleSeverity severity,
        string? conditionParams = null,
        string name = "Low")
    {
        using var db = new NocturneDbContext(options) { TenantId = tenantId };
        var rule = new AlertRuleEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = name,
            Severity = severity,
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = conditionParams ?? """{"schema_version":2,"operator":"<","value":70}""",
        };
        db.AlertRules.Add(rule);
        db.AlertExcursions.Add(new AlertExcursionEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            AlertRuleId = rule.Id,
            StartedAt = DateTime.UtcNow.AddMinutes(-10),
        });
        db.SaveChanges();
    }

    private static TenantOverviewService NewService(
        DbContextOptions<NocturneDbContext> options,
        SensorGlucose? latest = null,
        Guid? failingTenantId = null,
        Fakes? fakes = null,
        TimeProvider? clock = null,
        IViewerFlagRules? flagRules = null,
        Func<Guid, IGoalRepository>? goalsOf = null,
        ITherapySettingsResolver? zones = null,
        ServiceCollection? registered = null)
    {
        var services = registered ?? new ServiceCollection();
        (fakes ?? new Fakes()).Register(services, latest, failingTenantId);
        if (goalsOf is not null)
        {
            services.AddScoped(sp => goalsOf(sp.GetRequiredService<ITenantAccessor>().TenantId));
            AddTenantCache(services);
        }
        if (zones is not null)
        {
            services.AddSingleton(new TenantClockResolver(
                zones, new Nocturne.Infrastructure.Data.Services.CategoryReadContext(), Mock.Of<IShareClockReader>(),
                NullLogger<TenantClockResolver>.Instance));
        }
        services.AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor());
        services.AddScoped<ICategoryReadContext>(_ => new Nocturne.Infrastructure.Data.Services.CategoryReadContext());
        services.AddScoped<ScopeConnection>();
        services.AddScoped<INocturneDbContextFactory>(sp => new ScopeContextFactory(
            options, () => sp.GetRequiredService<ITenantAccessor>().TenantId));
        services.AddScoped<IAlertRepository>(sp => new AlertRepository(sp.GetRequiredService<INocturneDbContextFactory>()));
        services.AddScoped<IPatientRecordRepository>(sp => new PatientRecordRepository(
            sp.GetRequiredService<INocturneDbContextFactory>(), NullLogger<PatientRecordRepository>.Instance));
        var provider = services.BuildServiceProvider();

        return new TenantOverviewService(
            new TenantMembershipRepository(TestDbContextFactory.ForOptions(options), AccountLinkRoutes.Off),
            TenantOverviewTestKit.InNoGroup().Object,
            provider.CreateScope().ServiceProvider,
            new GlucoseStatusClassifier(
                new ConfigurationBuilder().Build(), NullLogger<GlucoseStatusClassifier>.Instance),
            flagRules ?? Mock.Of<IViewerFlagRules>(),
            clock ?? TimeProvider.System,
            NullLogger<TenantOverviewService>.Instance);
    }
}
