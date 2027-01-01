using System.Text.Json;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Projections;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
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

    private static readonly DateTimeOffset FixedNow = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly List<EntryQuery> _glucoseReads = [];
    private TimeProvider _time = TimeProvider.System;
    private TrackerInstance[] _running = [];
    private readonly Mock<ICanonicalGlucoseService> _canonical = new();
    private readonly Mock<IPrimaryCgm> _primaryCgm = new();
    private readonly Mock<ITargetRangeResolver> _targets = new();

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
    public async Task Current_belowACriticalRuleInsideTheDefaultRange_isUrgentLow()
    {
        SeedThresholdRule("<", 95, AlertRuleSeverity.Critical);

        var summary = await NewService(Reading(90, minutesAgo: 2)).GetSummaryAsync();

        summary.Current!.Status.Should().Be(GlucoseStatus.UrgentLow);
        summary.Thresholds!.Low.Should().Be(95);
    }

    [Theory]
    [InlineData("<=", 95, GlucoseStatus.Low)]
    [InlineData(">=", 140, GlucoseStatus.High)]
    public async Task Current_exactlyOnALimitItsRuleIncludes_hasTheStatusOfTheAlert(string @operator, int limit, GlucoseStatus expected)
    {
        SeedThresholdRule(@operator, limit, AlertRuleSeverity.Warning);

        var summary = await NewService(Reading(limit, minutesAgo: 2)).GetSummaryAsync();

        summary.Current!.Status.Should().Be(expected);
        new[] { summary.Thresholds!.Low, summary.Thresholds.High }.Should().Contain(limit);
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

    [Theory]
    [InlineData(0, GlucoseStatus.UrgentLow)]
    [InlineData(11, GlucoseStatus.UrgentLow)]
    [InlineData(13, GlucoseStatus.Stale)]
    [InlineData(25, GlucoseStatus.Stale)]
    public async Task Current_isStalePastTwelveMinutes(int minutesAgo, GlucoseStatus expected)
    {
        var summary = await NewService(Reading(40, minutesAgo)).GetSummaryAsync();

        summary.Current!.Status.Should().Be(expected);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(118.4)]
    [InlineData(99.10010000000001)]
    public async Task Current_carriesTheNumberAndTimeTheLiveEntryCarries(double mgdl)
    {
        var live = EntryProjection.FromSensorGlucose(new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Mgdl = mgdl,
            Timestamp = DateTime.UtcNow.AddMinutes(-1),
        });

        var current = (await NewService(live).GetSummaryAsync()).Current!;

        JsonSerializer.Serialize(current.Sgv).Should().Be(
            JsonSerializer.SerializeToElement(live).GetProperty("sgv").GetRawText(),
            "the web app matches the summary to the live reading by both");
        current.Mills.Should().Be(live.Mills);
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

        summary.StaleAfterMills.Should().Be((long)TimeSpan.FromMinutes(12).TotalMilliseconds);
    }

    [Fact]
    public async Task History_carriesNoStatus()
    {
        var summary = await NewService(Reading(120, minutesAgo: 1), Reading(110, minutesAgo: 6))
            .GetSummaryAsync(hours: 1);

        summary.History.Should().ContainSingle().Which.Status.Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ANewestReadingWithoutAValue_isNoCurrentReading(int hours)
    {
        var summary = await NewService(Reading(0, minutesAgo: 1), Reading(110, minutesAgo: 6)).GetSummaryAsync(hours);

        summary.Current.Should().BeNull("an older reading is not the current one, and 0 would show as a low");
        summary.History.Select(r => r.Sgv).Should().Equal(hours == 0 ? [] : [110]);
        summary.StaleAfterMills.Should().BePositive();
    }

    [Fact]
    public async Task History_leavesOutReadingsWithoutAValue()
    {
        var summary = await NewService(Reading(120, minutesAgo: 1), Reading(0, minutesAgo: 6), Reading(110, minutesAgo: 11))
            .GetSummaryAsync(hours: 1);

        summary.Current!.Sgv.Should().Be(120);
        summary.History.Select(r => r.Sgv).Should().Equal(110);
    }

    [Fact]
    public async Task History_ofAOneMinuteSensor_coversEveryHourAskedFor()
    {
        var summary = await NewService(StreamAtFixedNow(TimeSpan.FromMinutes(1), count: 300)).GetSummaryAsync(hours: 3);

        summary.Current!.Mills.Should().Be(FixedNow.ToUnixTimeMilliseconds());
        MinutesAgo(summary.History).Should().Equal(Enumerable.Range(1, 180).Reverse().Select(m => (double)m));
        _glucoseReads.Should().ContainSingle();
    }

    [Fact]
    public async Task History_ofAFiveMinuteSensor_isEachReadingOfTheHoursOldestFirstWithoutTheCurrentOne()
    {
        var summary = await NewService(StreamAtFixedNow(TimeSpan.FromMinutes(5), count: 100)).GetSummaryAsync(hours: 3);

        summary.Current!.Mills.Should().Be(FixedNow.ToUnixTimeMilliseconds());
        MinutesAgo(summary.History).Should().Equal(Enumerable.Range(1, 36).Reverse().Select(i => i * 5.0));
        _glucoseReads.Should().ContainSingle();
    }

    [Fact]
    public async Task History_denserThanTheLimit_keepsTheNewestReadings()
    {
        var summary = await NewService(StreamAtFixedNow(TimeSpan.FromSeconds(20), count: 1_000)).GetSummaryAsync(hours: 3);

        summary.Current!.Mills.Should().Be(FixedNow.ToUnixTimeMilliseconds());
        summary.History.Should().HaveCount(359, "3 hours read at most 360 readings, the current one among them");
        MinutesAgo(summary.History)[^1].Should().BeApproximately(1 / 3.0, 1e-6);
    }

    [Fact]
    public async Task History_ofNoHours_isEmptyAndOnlyTheCurrentReadingIsRead()
    {
        var summary = await NewService(StreamAtFixedNow(TimeSpan.FromMinutes(1), count: 10)).GetSummaryAsync(hours: 0);

        summary.Current!.Mills.Should().Be(FixedNow.ToUnixTimeMilliseconds());
        summary.History.Should().BeEmpty();
        _glucoseReads.Should().ContainSingle().Which.Count.Should().Be(1);
    }

    [Fact]
    public async Task Current_olderThanTheHoursAskedFor_isServedWithNoHistory()
    {
        var readings = StreamAtFixedNow(TimeSpan.FromMinutes(5), count: 100).Skip(60).ToArray();

        var summary = await NewService(readings).GetSummaryAsync(hours: 3);

        summary.Current!.Mills.Should().Be(FixedNow.AddHours(-5).ToUnixTimeMilliseconds());
        summary.History.Should().BeEmpty();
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
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheCurrentReadingAlone_isTheOneOfTheSummary(bool primarySends)
    {
        if (primarySends)
        {
            _canonical.Setup(c => c.GetPrimaryAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SensorGlucose { Mgdl = 112, Timestamp = DateTime.UtcNow.AddMinutes(-4) });
        }
        var service = NewService(Reading(160, minutesAgo: 1));

        var alone = (await service.GetCurrentReadingAsync())!;

        var ofTheSummary = (await service.GetSummaryAsync()).Current!;
        (alone.Sgv, alone.Mills).Should().Be((ofTheSummary.Sgv, ofTheSummary.Mills));
        alone.Sgv.Should().Be(primarySends ? 112 : 160);
    }

    [Fact]
    public async Task TheCurrentReadingAlone_isNullWithoutAReading() =>
        (await NewService().GetCurrentReadingAsync()).Should().BeNull();

    [Fact]
    public async Task TheCurrentReadingAlone_isNullWhenTheNewestHasNoValue() =>
        (await NewService(Reading(0, minutesAgo: 1), Reading(110, minutesAgo: 6)).GetCurrentReadingAsync()).Should().BeNull();

    [Fact]
    public async Task TheHistoryBeforeThePrimaryReading_leavesOutReadingsWithoutAValue()
    {
        _canonical.Setup(c => c.GetPrimaryAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Mgdl = 112, Timestamp = DateTime.UtcNow.AddMinutes(-4) });

        var summary = await NewService(Reading(0, minutesAgo: 9), Reading(105, minutesAgo: 14)).GetSummaryAsync(hours: 1);

        summary.Current!.Sgv.Should().Be(112);
        summary.History.Select(r => r.Sgv).Should().Equal(105);
    }

    [Theory]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task Current_isTheNewestSgv_whenANewerNonSensorEntryExists(string type)
    {
        var newestSgv = Reading(130, minutesAgo: 3);
        SeedStream(newestSgv, (5, 118));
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
        summary.Current.Delta.Should().Be(12, "the change is the sensor reading's, against the previous sgv");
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

    [Fact]
    public async Task Current_onAOneMinuteStream_takesTheChangeBetweenFiveMinuteBuckets()
    {
        var current = Reading(120, minutesAgo: 1);
        current.Direction = "DoubleDown";
        SeedStream(current, (1, 123), (2, 126), (3, 129), (4, 132), (5, 135), (6, 138), (7, 141));

        var summary = await NewService(current).GetSummaryAsync();

        // Mean of 120, 123, 126 against mean of 129, 132, 135, 138, 141.
        summary.Current!.Delta.Should().Be(-12);
        summary.Current.Direction.Should().Be(Direction.DoubleDown);
    }

    [Theory]
    [InlineData(5, -40.0)]
    [InlineData(10, -20.0)]
    public async Task Current_comparesTheReadingBeforeItOnItsStream(int gapMinutes, double expected)
    {
        var current = Reading(120, minutesAgo: 1);
        SeedStream(current, (gapMinutes, 160));

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().Be(expected);
    }

    [Fact]
    public async Task Current_withNoReadingBeforeItWithinTheTrendGap_hasNoDelta()
    {
        var current = Reading(120, minutesAgo: 1);
        var latest = SeedStream(current, (16, 160));

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().BeNull();
        _canonical.Verify(c => c.GetStreamSeriesAsync(
            latest, latest.Timestamp - TimeSpan.FromMinutes(15), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task Current_afterOnlyAnErrorCodeReading_hasNoDelta()
    {
        var current = Reading(120, minutesAgo: 1);
        SeedStream(current, (5, 10));

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().BeNull();
    }

    [Fact]
    public async Task Current_thatIsAnErrorCode_hasNoDelta()
    {
        var current = Reading(10, minutesAgo: 1);
        SeedStream(current, (1, 160), (6, 150));

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().BeNull();
    }

    [Fact]
    public async Task Current_ignoresTheDeltaItCarries()
    {
        var current = Reading(120, minutesAgo: 1);
        current.Delta = 12;
        SeedStream(current, (5, 135));

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().Be(-15);
    }

    [Fact]
    public async Task Current_doesNotFallBackOnTheDeltaItCarries()
    {
        var current = Reading(120, minutesAgo: 1);
        current.Delta = 12;
        SeedStream(current);

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().BeNull();
    }

    [Fact]
    public async Task Current_hasNoDelta_whenTheLatestStreamReadingIsAnotherOne()
    {
        var current = Reading(120, minutesAgo: 1);
        SeedStream(Reading(120, minutesAgo: 2), (5, 135));

        var summary = await NewService(current).GetSummaryAsync();

        summary.Current!.Delta.Should().BeNull();
    }

    [Fact]
    public async Task Current_isServedWithoutADelta_whenTheStreamCannotBeRead()
    {
        _canonical.Setup(c => c.GetLatestTrustedAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var summary = await NewService(Reading(120, minutesAgo: 1)).GetSummaryAsync();

        summary.Current!.Sgv.Should().Be(120);
        summary.Current.Delta.Should().BeNull();
    }

    private SensorGlucose SeedStream(Entry current, params (int MinutesBefore, double Mgdl)[] earlier)
    {
        var latest = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(current.Mills).UtcDateTime,
            Mgdl = current.Sgv!.Value,
        };
        var stream = earlier
            .Select(e => new SensorGlucose
            {
                Id = Guid.NewGuid(),
                Timestamp = latest.Timestamp.AddMinutes(-e.MinutesBefore),
                Mgdl = e.Mgdl,
            })
            .Append(latest)
            .ToList();
        _canonical.Setup(c => c.GetLatestTrustedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(latest);
        _canonical.Setup(c => c.GetStreamSeriesAsync(latest, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SensorGlucose _, DateTime since, CancellationToken _) => stream
                .Where(r => r.Timestamp >= since)
                .Select(r => (r, (Guid?)null))
                .ToList());

        return latest;
    }

    /// <summary>Stops the clock at <see cref="FixedNow"/> and gives readings back from it, newest first.</summary>
    private Entry[] StreamAtFixedNow(TimeSpan every, int count)
    {
        _time = new FakeTimeProvider(FixedNow);
        return
        [
            .. Enumerable.Range(0, count).Select(i => new Entry
            {
                Id = Guid.NewGuid().ToString(),
                Type = "sgv",
                Sgv = 120,
                Mills = (FixedNow - (every * i)).ToUnixTimeMilliseconds(),
            }),
        ];
    }

    private static double[] MinutesAgo(IEnumerable<V4GlucoseReading> readings) =>
        [.. readings.Select(r => (FixedNow.ToUnixTimeMilliseconds() - r.Mills) / 60_000.0)];

    private static Entry Reading(double sgv, int minutesAgo) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Type = "sgv",
        Sgv = sgv,
        Mills = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToUnixTimeMilliseconds(),
    };

    [Theory]
    [InlineData(true, false, 95, GlucoseStatus.Low)]
    [InlineData(false, false, 80, GlucoseStatus.InRange)]
    [InlineData(true, true, 80, GlucoseStatus.InRange)]
    public async Task ARuleBelowTheTarget_readsTheTargetForAMemberWhoReadsTheProfile(
        bool readsTherapyProfile, bool isShare, double low, GlucoseStatus status)
    {
        _time = new FakeTimeProvider(FixedNow);
        _targets.Setup(t => t.FindBGTargetRangeAsync(FixedNow.ToUnixTimeMilliseconds(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((95d, 140d));
        SeedThresholdRule("""{"schema_version":2,"operator":"<","value_from":{"fact":"target_low"}}""", AlertRuleSeverity.Warning);

        var summary = await NewService(failingContext: false, isShare, At(90, 1))
            .GetSummaryAsync(readsTherapyProfile: readsTherapyProfile);

        summary.Thresholds!.Low.Should().Be(low);
        summary.Current!.Status.Should().Be(status);
    }

    private void SeedThresholdRule(string @operator, int value, AlertRuleSeverity severity) =>
        SeedThresholdRule($$"""{"schema_version":2,"operator":"{{@operator}}","value":{{value}}}""", severity);

    private void SeedThresholdRule(string conditionParams, AlertRuleSeverity severity)
    {
        using var db = new NocturneDbContext(_options) { TenantId = _tenantId };
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            Severity = severity,
            IsEnabled = true,
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = conditionParams,
        });
        db.SaveChanges();
    }

    private WidgetSummaryService NewService(params Entry[] newestFirst) =>
        NewService(failingContext: false, isShare: false, newestFirst);

    private WidgetSummaryService NewService(bool failingContext, bool isShare, params Entry[] newestFirst)
    {
        var entries = new Mock<IEntryService>();
        entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .Callback((EntryQuery q, CancellationToken _) => _glucoseReads.Add(q))
            .ReturnsAsync((EntryQuery q, CancellationToken _) => newestFirst
                .Where(e => (q.Type is null || e.Type == q.Type)
                    && e.Mills >= (q.FromMills ?? long.MinValue) && e.Mills <= (q.ToMills ?? long.MaxValue))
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
            _primaryCgm.Object,
            TestIobCobReader.Empty(),
            InsulinDeliveryReaders.Over(),
            CurrentBasalReaders.Over(InsulinDeliveryReaders.Over(), isShare: isShare),
            trackers.Object,
            Mock.Of<IEngineAlarmRelay>(),
            new GlucoseStatusClassifier(
                new ConfigurationBuilder().Build(), NullLogger<GlucoseStatusClassifier>.Instance),
            new AlertRepository(contextFactory.Object.AsNocturneFactory()),
            _targets.Object,
            categoryReadContext.Object,
            _time, NullLogger<WidgetSummaryService>.Instance);
    }

    private SensorGlucose GivenPrimaryReading(double mgdl, int minutesAgo)
    {
        _time = new FakeTimeProvider(FixedNow);
        var reading = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Mgdl = mgdl,
            Timestamp = FixedNow.UtcDateTime.AddMinutes(-minutesAgo),
            Direction = GlucoseDirection.SingleDown,
            TrendRate = -2,
        };
        _canonical.Setup(c => c.GetPrimaryAsync(FixedNow.UtcDateTime, It.IsAny<CancellationToken>())).ReturnsAsync(reading);
        return reading;
    }

    private static Entry At(double sgv, int minutesAgo) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Type = "sgv",
        Sgv = sgv,
        Mills = FixedNow.AddMinutes(-minutesAgo).ToUnixTimeMilliseconds(),
    };

    /// <summary>The history ends before the current reading, though another CGM sent since.</summary>
    [Fact]
    public async Task Current_whileThePrimaryCgmSends_isItsReadingAndSaysUntilWhen()
    {
        var primary = GivenPrimaryReading(66, minutesAgo: 6);
        _canonical.Setup(c => c.GetStreamSeriesAsync(primary, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([(new SensorGlucose { Id = Guid.NewGuid(), Mgdl = 76, Timestamp = primary.Timestamp.AddMinutes(-5) }, null), (primary, null)]);

        var summary = await NewService(At(84, 1), At(66, 6), At(76, 11)).GetSummaryAsync(hours: 1);

        summary.Current.Should().BeEquivalentTo(new
        {
            Sgv = 66d,
            Mills = primary.Mills,
            Direction = Direction.SingleDown,
            TrendRate = -2d,
            Delta = -10d,
            Status = GlucoseStatus.Low,
        });
        summary.CurrentHoldsUntilMills.Should().Be(primary.Mills + 12 * 60_000);
        summary.History.Select(r => r.Sgv).Should().Equal(76);
        summary.PrimaryCgm.Should().BeNull();
        _primaryCgm.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(PrimaryCgmState.NotSending)]
    [InlineData(PrimaryCgmState.NotInUse)]
    public async Task Current_whileThePrimaryCgmDoesNotSend_isTheNewestAndSaysWhy(PrimaryCgmState state)
    {
        _time = new FakeTimeProvider(FixedNow);
        _primaryCgm.Setup(p => p.GetNoticeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrimaryCgmStatus { State = state, Name = "Dexcom G7" });

        var summary = await NewService(At(84, 1), At(66, 6)).GetSummaryAsync(hours: 1);

        summary.Current!.Sgv.Should().Be(84);
        summary.CurrentHoldsUntilMills.Should().BeNull();
        summary.PrimaryCgm.Should().BeEquivalentTo(new { State = state, Name = "Dexcom G7" });
        summary.History.Select(r => r.Sgv).Should().Equal(66);
    }

    [Fact]
    public async Task APublicShare_isNotToldOfThePrimaryCgm()
    {
        _primaryCgm.Setup(p => p.GetNoticeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrimaryCgmStatus { State = PrimaryCgmState.NotSending, Name = "Dexcom G7" });

        var summary = await NewService(failingContext: false, isShare: true, Reading(84, minutesAgo: 1)).GetSummaryAsync();

        summary.PrimaryCgm.Should().BeNull();
    }
}
