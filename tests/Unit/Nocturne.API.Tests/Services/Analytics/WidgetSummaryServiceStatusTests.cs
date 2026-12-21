using Nocturne.Core.Contracts.Repositories;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Nocturne.Infrastructure.Data.Abstractions;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Nocturne.Core.Contracts.Entries;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class WidgetSummaryServiceStatusTests
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly DbContextOptions<NocturneDbContext> _options =
        new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

    private TrackerInstance[] _running = [];
    private readonly Mock<ICanonicalGlucoseService> _canonical = new();

    [Fact]
    public async Task Trackers_areThoseTheScheduleShowsAtTheirVisibilityNow()
    {
        TrackerInstance Run(string name, DashboardVisibility visibility, int stepAfterHours) => new()
        {
            Id = Guid.NewGuid(),
            StartedAt = DateTime.UtcNow.AddHours(-10),
            Definition = TrackerDefinition.Restore(
                Guid.NewGuid(), name, lifespanHours: 240, dashboardVisibility: visibility,
                notificationThresholds: [new TrackerNotificationThreshold(Guid.NewGuid(), NotificationUrgency.Warn, stepAfterHours, null, 0)]),
        };
        _running =
        [
            Run("reached", DashboardVisibility.Warn, 5),
            Run("not-yet", DashboardVisibility.Warn, 20),
            Run("off", DashboardVisibility.Off, 5),
            Run("always", DashboardVisibility.Always, 20),
        ];

        var summary = await NewService().GetSummaryAsync();

        summary.Trackers.Select(t => t.Name).Should().BeEquivalentTo("reached", "always");
    }

    [Fact]
    public async Task Current_isClassifiedAgainstTheTenantsThresholdRules()
    {
        SeedThresholdRule(">", 140, AlertRuleSeverity.Warning);

        var summary = await NewService(Reading(170, minutesAgo: 2)).GetSummaryAsync();

        summary.Current!.Status.Should().Be(GlucoseStatus.High,
            "the tenant's above-140 rule, not the configured 180 default, bounds the range");
    }

    [Fact]
    public async Task Current_onAPublicShare_isClassifiedAgainstTheDefaultsWhateverRulesExist()
    {
        SeedThresholdRule(">", 140, AlertRuleSeverity.Warning);

        var summary = await NewService(failingContext: false, isShare: true, Reading(170, minutesAgo: 2))
            .GetSummaryAsync();

        summary.Current!.Status.Should().Be(GlucoseStatus.InRange);
    }

    [Fact]
    public async Task Current_withNoRules_isClassifiedAgainstTheConfiguredDefaults()
    {
        var summary = await NewService(Reading(170, minutesAgo: 2)).GetSummaryAsync();

        summary.Current!.Status.Should().Be(GlucoseStatus.InRange);
    }

    [Fact]
    public async Task Current_olderThanTheStaleWindow_isStale()
    {
        var summary = await NewService(Reading(40, minutesAgo: 30)).GetSummaryAsync();

        summary.Current!.Status.Should().Be(GlucoseStatus.Stale);
    }

    [Fact]
    public async Task Thresholds_areTheBoundsTheCurrentReadingWasClassifiedAgainst()
    {
        SeedThresholdRule(">", 140, AlertRuleSeverity.Warning);

        var summary = await NewService(Reading(120, minutesAgo: 2)).GetSummaryAsync();

        summary.Thresholds.Should().NotBeNull();
        summary.Thresholds!.High.Should().Be(140, "the tenant's rule bounds the range, as it does the status");
        summary.Thresholds.Low.Should().BeLessThan(summary.Thresholds.High);
        summary.Thresholds.UrgentLow.Should().BeLessThanOrEqualTo(summary.Thresholds.Low);
        summary.Thresholds.UrgentHigh.Should().BeGreaterThanOrEqualTo(summary.Thresholds.High);
    }

    [Fact]
    public async Task Thresholds_withNoReading_areNotServed()
    {
        var summary = await NewService().GetSummaryAsync();

        summary.Thresholds.Should().BeNull();
    }

    [Fact]
    public async Task StaleAfterMills_isTheWindowTheStatusIsClassifiedWith()
    {
        var summary = await NewService().GetSummaryAsync();

        summary.StaleAfterMills.Should().Be((long)TimeSpan.FromMinutes(25).TotalMilliseconds);
    }

    [Fact]
    public async Task History_carriesNoStatus()
    {
        var summary = await NewService(Reading(120, minutesAgo: 1), Reading(110, minutesAgo: 6))
            .GetSummaryAsync(hours: 1);

        summary.History.Should().ContainSingle().Which.Status.Should().BeNull();
    }

    [Fact]
    public async Task Current_whenThresholdsCannotBeRead_isServedWithoutAStatus()
    {
        var summary = await NewService(
                failingContext: true, isShare: false, Reading(120, minutesAgo: 1))
            .GetSummaryAsync();

        summary.Current.Should().NotBeNull();
        summary.Current!.Status.Should().BeNull();
    }

    [Theory]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task Current_isTheNewestSgv_whenANewerNonSensorEntryExists(string type)
    {
        var newestSgv = Reading(130, minutesAgo: 3);
        newestSgv.Delta = 12;
        newestSgv.Direction = "SingleUp";
        var meter = new Entry
        {
            Id = Guid.NewGuid().ToString(),
            Type = type,
            Mgdl = 250,
            Mbg = 250,
            Mills = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds(),
        };

        var summary = await NewService(meter, newestSgv, Reading(118, minutesAgo: 8))
            .GetSummaryAsync(hours: 1);

        summary.Current!.Mills.Should().Be(newestSgv.Mills);
        summary.Current.Sgv.Should().Be(130);
        summary.Current.Delta.Should().Be(12, "the delta is the sensor reading's own, against the previous sgv");
        summary.Current.Direction.Should().Be(Direction.SingleUp);
        summary.History.Should().ContainSingle().Which.Sgv.Should().Be(118);
    }

    [Fact]
    public async Task Current_isNotAReadingDatedHoursAhead()
    {
        var summary = await NewService(Reading(300, minutesAgo: -180), Reading(130, minutesAgo: 5))
            .GetSummaryAsync(hours: 1);

        summary.Current!.Sgv.Should().Be(130);
        summary.History.Should().BeEmpty();
    }

    [Fact]
    public async Task Current_isAReadingDatedFourMinutesAhead()
    {
        var summary = await NewService(Reading(150, minutesAgo: -4), Reading(130, minutesAgo: 5)).GetSummaryAsync();

        summary.Current!.Sgv.Should().Be(150);
    }

    [Theory]
    [InlineData(5, -40.0)]
    [InlineData(10, -20.0)]
    public async Task Current_withoutADelta_comparesTheReadingBeforeItOnItsStream(int gapMinutes, double expected)
    {
        var current = Reading(120, minutesAgo: 1);
        current.Direction = "DoubleDown";
        SeedStream(current, previousSgv: 160, TimeSpan.FromMinutes(gapMinutes));

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().Be(expected);
        summary.Current.Direction.Should().Be(Direction.DoubleDown);
    }

    [Fact]
    public async Task Current_withNoReadingBeforeItWithinTheTrendGap_hasNoDelta()
    {
        var current = Reading(120, minutesAgo: 1);
        var latest = SeedStream(current, previousSgv: null, TimeSpan.Zero);

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().BeNull();
        _canonical.Verify(c => c.GetStreamPredecessorAsync(
            latest, latest.Timestamp - TimeSpan.FromMinutes(15), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task Current_hasNoDelta_whenTheReadingBeforeItIsTooCloseToCompare()
    {
        var current = Reading(120, minutesAgo: 1);
        SeedStream(current, previousSgv: 160, TimeSpan.FromSeconds(10));

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().BeNull();
    }

    private SensorGlucose SeedStream(Entry current, double? previousSgv, TimeSpan gap)
    {
        var latest = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(current.Mills).UtcDateTime,
            Mgdl = current.Sgv!.Value,
        };
        _canonical.Setup(c => c.GetLatestTrustedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(latest);
        if (previousSgv is { } mgdl)
        {
            _canonical.Setup(c => c.GetStreamPredecessorAsync(
                    latest, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SensorGlucose { Id = Guid.NewGuid(), Timestamp = latest.Timestamp - gap, Mgdl = mgdl });
        }

        return latest;
    }

    private static Entry Reading(double sgv, int minutesAgo) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Type = "sgv",
        Sgv = sgv,
        Mills = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToUnixTimeMilliseconds(),
    };

    private void SeedThresholdRule(string @operator, int value, AlertRuleSeverity severity)
    {
        using var db = new NocturneDbContext(_options) { TenantId = _tenantId };
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Severity = severity,
            IsEnabled = true,
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = $$"""{"schema_version":2,"operator":"{{@operator}}","value":{{value}}}""",
        });
        db.SaveChanges();
    }

    private WidgetSummaryService NewService(params Entry[] newestFirst) =>
        NewService(failingContext: false, isShare: false, newestFirst);

    private WidgetSummaryService NewService(bool failingContext, bool isShare, params Entry[] newestFirst)
    {
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EntryQuery q, CancellationToken _) => newestFirst
                .Where(e => (q.Type is null || e.Type == q.Type) && e.Mills <= (q.ToMills ?? long.MaxValue))
                .Take(q.Count));

        var trackers = new Mock<ITrackerRepository>();
        trackers.Setup(t => t.GetActiveInstancesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(_running);

        var contextFactory = new Mock<IDbContextFactory<NocturneDbContext>>();
        contextFactory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .Returns(() => failingContext
                ? Task.FromException<NocturneDbContext>(new InvalidOperationException("boom"))
                : Task.FromResult(new NocturneDbContext(_options) { TenantId = _tenantId }));
        var categoryReadContext = new Mock<ICategoryReadContext>();
        categoryReadContext.SetupGet(c => c.IsShare).Returns(isShare);

        return new WidgetSummaryService(
            entries.Object,
            _canonical.Object,
            TestIobCobReader.Empty(),
            InsulinDeliveryReaders.Over(),
            Mock.Of<IApsSnapshotRepository>(),
            trackers.Object,
            Mock.Of<INotificationV1Service>(),
            new GlucoseStatusClassifier(
                new ConfigurationBuilder().Build(), NullLogger<GlucoseStatusClassifier>.Instance),
            new AlertRepository(contextFactory.Object.AsNocturneFactory()),
            categoryReadContext.Object,
            TimeProvider.System, NullLogger<WidgetSummaryService>.Instance);
    }
}
