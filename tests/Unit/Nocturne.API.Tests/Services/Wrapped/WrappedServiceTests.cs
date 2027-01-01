using Nocturne.API.Tests.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Wrapped;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Services.Wrapped;

public class WrappedServiceTests
{
    private const string SydneyId = "Australia/Sydney";
    private static readonly TimeZoneInfo Sydney =
        TimeZoneHelper.TryGetTimeZoneInfoFromId(SydneyId, out var zone) ? zone : throw new InvalidOperationException(SydneyId);

    /// <summary>3 December 2026 in Sydney: the 2026 story is open, 1 December 2025 to 30 November 2026.</summary>
    private static readonly DateTimeOffset December = new(2026, 12, 2, 20, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlySet<string> Everything = new HashSet<string> { "*" };

    private static WrappedCaller Member(IReadOnlySet<string>? scopes = null) =>
        new(Guid.Parse("0190a7e1-0000-7000-8000-000000000002"), scopes ?? Everything, HasAccount: true, HistoryClamped: false);

    private sealed class Harness
    {
        public Mock<ICategoryReadContext> ReadContext { get; } = new();
        public Mock<ISensorGlucoseRepository> Glucose { get; } = new();
        public Mock<ITherapySettingsResolver> Therapy { get; } = new();
        public Mock<ITenantGlucoseUnits> Units { get; } = new();
        public FakeTimeProvider Time { get; }
        public List<string> CacheKeys { get; } = [];

        public Harness(DateTimeOffset? now = null)
        {
            Time = new FakeTimeProvider(now ?? December);
            Therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(SydneyId);
            Units.Setup(u => u.UsesMmolAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        }

        public WrappedService Service(ITenantCache? kept = null)
        {
            var cache = new Mock<ITenantCache>();
            cache.Setup(c => c.GetOrSetAsync(
                    It.IsAny<string>(), It.IsAny<Func<Task<WrappedStory>>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Returns((string key, Func<Task<WrappedStory>> factory, TimeSpan _, CancellationToken _) =>
                {
                    CacheKeys.Add(key);
                    return factory();
                });
            cache.Setup(c => c.GetOrSetAsync(
                    It.IsAny<string>(), It.IsAny<Func<Task<WrappedDataCheck>>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .Returns((string key, Func<Task<WrappedDataCheck>> factory, TimeSpan _, CancellationToken _) =>
                {
                    CacheKeys.Add(key);
                    return factory();
                });
            var appearance = new Mock<ITenantAppearanceReader>();
            appearance.Setup(a => a.GetTenantAppearanceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new UserDisplayPreferences());

            var insulin = new InsulinDeliveryReader(
                Mock.Of<IBolusRepository>(), Mock.Of<ICarbIntakeRepository>(), Mock.Of<ITempBasalRepository>(),
                Mock.Of<IBasalInjectionRepository>(), Mock.Of<IStateSpanRepository>(), Mock.Of<IPumpSnapshotRepository>(),
                Mock.Of<IBasalSegmentService>(), ExtendedBolusSchedules.None(),
                Mock.Of<IStatisticsService>(), new CategoryReadContext(), Time);
            var reader = new WrappedDataReader(
                Glucose.Object, insulin, Mock.Of<IDeviceEventRepository>(), Mock.Of<IStepCountService>(),
                Mock.Of<IHeartRateService>(), Mock.Of<ISleepSessionRepository>(), Mock.Of<ICompressionLowRepository>(),
                Mock.Of<ITimezoneTimelineService>(), Mock.Of<ITenantMembershipRepository>(), Mock.Of<ITenantAccessor>(),
                Mock.Of<ISourceOwnedDataReader>(), Mock.Of<INocturneDbContextFactory>(), NullLogger<WrappedDataReader>.Instance);

            return new WrappedService(
                new WrappedCalendar(Time),
                new TenantClockResolver(Therapy.Object, ReadContext.Object, Mock.Of<IShareClockReader>(), NullLogger<TenantClockResolver>.Instance),
                ReadContext.Object,
                Units.Object,
                appearance.Object,
                Mock.Of<ITenantAccessor>(),
                Mock.Of<ISubjectRepository>(),
                kept ?? cache.Object,
                reader);
        }

        /// <summary>The canonical readings the glucose repository holds, served a page at a time as the reader asks.</summary>
        public void Holds(IReadOnlyList<SensorGlucose> rows) =>
            Glucose.Setup(g => g.GetForAnalyticsAsync(
                    It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(),
                    It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(),
                    It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
                .Returns((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, DateTime? after,
                    Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) => Task.FromResult(rows
                    .Where(r => r.Timestamp >= from && r.Timestamp < to && (after is null || r.Timestamp > after))
                    .OrderBy(r => r.Timestamp)
                    .Take(limit)
                    .ToList()
                    .AsEnumerable()));
    }

    /// <summary>
    /// A reading every five minutes over <paramref name="days"/> local days in Sydney from <paramref name="from"/>, else
    /// from the first day of the 2026 story.
    /// </summary>
    private static List<SensorGlucose> FullDays(int days, DateOnly? from = null)
    {
        var start = TimeZoneHelper.ConvertTimeToUtc((from ?? WrappedPeriod.FirstDay(2026)).ToDateTime(TimeOnly.MinValue), Sydney);
        return [.. Enumerable.Range(0, days * 288).Select(i => new SensorGlucose { Timestamp = start.AddMinutes(5 * i), Mgdl = 120 + i % 7 })];
    }

    [Fact]
    public async Task AShareGetsNoStory()
    {
        var harness = new Harness();
        harness.ReadContext.Setup(c => c.IsShare).Returns(true);
        var service = harness.Service();

        (await service.GetStoryAsync(2026, Member(), default)).Reason.Should().Be(WrappedUnavailableReason.PublicShare);
        var availability = await service.GetAvailabilityAsync(Member(), default);
        availability.Available.Should().BeFalse();
        availability.Reason.Should().Be(WrappedUnavailableReason.PublicShare);
        harness.Glucose.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AHistoryClampedReaderGetsNoStory()
    {
        var harness = new Harness();
        var service = harness.Service();
        var clamped = Member() with { HistoryClamped = true };

        (await service.GetStoryAsync(2026, clamped, default)).Reason.Should().Be(WrappedUnavailableReason.HistoryLimited);
        (await service.GetAvailabilityAsync(clamped, default)).Reason.Should().Be(WrappedUnavailableReason.HistoryLimited);
        harness.Glucose.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ACallerWhoMayNotReadGlucoseGetsNoStory()
    {
        var service = new Harness().Service();
        var caller = Member(new HashSet<string> { Scope.ReportsRead, Scope.TreatmentsRead });

        (await service.GetStoryAsync(2026, caller, default)).Reason.Should().Be(WrappedUnavailableReason.NoGlucoseAccess);
    }

    [Fact]
    public async Task AYearOutsideTheWindowIsNotAvailable()
    {
        var harness = new Harness();
        var story = await harness.Service().GetStoryAsync(2025, Member(), default);

        story.Year.Should().Be(2025);
        story.Reason.Should().Be(WrappedUnavailableReason.NotInWindow);
        story.Slides.Should().BeEmpty();
        harness.Glucose.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task JuneIsClosedAndSaysWhenItOpens()
    {
        var harness = new Harness(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));

        var availability = await harness.Service().GetAvailabilityAsync(Member(), default);

        availability.Should().Be(new WrappedAvailability(
            false, 2026, new DateOnly(2025, 12, 1), new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 1),
            new DateOnly(2027, 1, 31), WrappedUnavailableReason.NotInWindow));
    }

    [Theory]
    [InlineData(WrappedGlucoseYear.MinimumDaysWithData, true)]
    [InlineData(WrappedGlucoseYear.MinimumDaysWithData - 1, false)]
    public async Task DecemberIsOpenWhenTheYearHasTheDaysAStoryNeeds(int days, bool available)
    {
        var harness = new Harness();
        harness.Holds(FullDays(days));

        var availability = await harness.Service().GetAvailabilityAsync(Member(), default);

        availability.Available.Should().Be(available);
        availability.Year.Should().Be(2026);
        availability.From.Should().Be(new DateOnly(2025, 12, 1));
        availability.To.Should().Be(new DateOnly(2026, 11, 30));
        availability.Reason.Should().Be(available ? null : WrappedUnavailableReason.NotEnoughData);
        harness.CacheKeys.Should().Equal("wrapped:data:Australia/Sydney:20251201-20261130:20261203");
    }

    [Theory]
    [InlineData(2025, 12, 1, true)]
    [InlineData(2026, 11, 1, true)]
    [InlineData(2026, 12, 1, false)]
    public async Task OnlyReadingsFromDecemberToNovemberCount(int year, int month, int day, bool available)
    {
        var harness = new Harness(new DateTimeOffset(2026, 12, 13, 20, 0, 0, TimeSpan.Zero));
        harness.Holds(FullDays(WrappedGlucoseYear.MinimumDaysWithData, new DateOnly(year, month, day)));

        (await harness.Service().GetAvailabilityAsync(Member(), default)).Available.Should().Be(available);
    }

    [Fact]
    public async Task AvailabilityStopsReadingOnceTheStoryHasItsDays()
    {
        var harness = new Harness();
        harness.Holds(FullDays(40));

        (await harness.Service().GetAvailabilityAsync(Member(), default)).Available.Should().BeTrue();

        harness.Glucose.Verify(g => g.GetForAnalyticsAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(),
            It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()), Times.Once());
    }

    [Fact]
    public void TheStoryKeyNamesEverythingTheStoryIsComputedFromBeyondTheRows()
    {
        var subject = Guid.Parse("0190a7e1-0000-7000-8000-000000000002");
        var access = WrappedAccess.Of(Everything, hasAccount: true);
        var calendarYear = new WrappedOpening(
            2026, true, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 31));
        string Key(
            int year = 2026, WrappedUnit unit = WrappedUnit.Mmol, bool? hour12 = true, string zone = SydneyId,
            Guid? who = null, WrappedAccess? reads = null, string? region = "AU", WrappedOpening? opening = null) =>
            WrappedService.StoryKey(
                opening ?? WrappedCalendar.On(new DateOnly(year, 12, 3)), unit, hour12, zone, new DateOnly(2026, 12, 3),
                who ?? subject, reads ?? access, region);

        Key().Should().Be(
            "wrapped:story:2026:20251201-20261130:Mmol:12:Australia/Sydney:20261203:0190a7e1000070008000000000000002:111111111:AU");
        string[] variants =
        [
            Key(year: 2025), Key(opening: calendarYear), Key(unit: WrappedUnit.Mgdl), Key(hour12: false), Key(hour12: null), Key(zone: "Asia/Tokyo"),
            Key(who: Guid.NewGuid()), Key(reads: WrappedAccess.Of(new HashSet<string> { Scope.GlucoseRead }, hasAccount: true)),
            Key(region: null),
        ];
        variants.Should().OnlyHaveUniqueItems().And.NotContain(Key());
    }

    [Theory]
    [InlineData(typeof(BasalSchedule), true)]
    [InlineData(typeof(ProfileActivation), true)]
    [InlineData(typeof(PatientRecord), true)]
    [InlineData(typeof(SensorGlucose), false)]
    public async Task AStoryIsKeptUntilTheScheduleItIsMadeFromChanges(Type written, bool madeAgain)
    {
        var harness = new Harness();
        var cache = TestTenantCache.Create();
        var reader = Member(new HashSet<string> { Scope.GlucoseRead });
        var service = harness.Service(cache);
        (await service.GetStoryAsync(2026, reader, default)).Reason.Should().Be(WrappedUnavailableReason.NotEnoughData);
        harness.Holds(FullDays(WrappedGlucoseYear.MinimumDaysWithData));
        (await service.GetStoryAsync(2026, reader, default)).Reason.Should().Be(WrappedUnavailableReason.NotEnoughData);

        await new LegacyReadCacheInvalidation(cache, NullLogger<LegacyReadCacheInvalidation>.Instance).WrittenAsync([written]);

        (await service.GetStoryAsync(2026, reader, default)).Reason
            .Should().Be(madeAgain ? null : WrappedUnavailableReason.NotEnoughData);
    }

    [Fact]
    public async Task ATenantWithoutATimezoneHasNoStory()
    {
        var harness = new Harness();
        harness.Therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);

        (await harness.Service().GetStoryAsync(2026, Member(), default)).Reason.Should().Be(WrappedUnavailableReason.NoTimeZone);
        (await harness.Service().GetAvailabilityAsync(Member(), default)).Reason.Should().Be(WrappedUnavailableReason.NoTimeZone);
    }

    [Fact]
    public async Task OutsideTheWindowATenantWithoutATimezoneHearsTheWindowIsClosed()
    {
        var harness = new Harness(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        harness.Therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync((string?)null);
        var service = harness.Service();

        (await service.GetAvailabilityAsync(Member(), default)).Reason.Should().Be(WrappedUnavailableReason.NotInWindow);
        (await service.GetStoryAsync(2026, Member(), default)).Reason.Should().Be(WrappedUnavailableReason.NotInWindow);
    }

    private static readonly WrappedWindow HalfYear = new(new DateOnly(2026, 1, 1), new DateOnly(2026, 6, 30));

    /// <summary>
    /// Half a year at 6.0 mmol/L every five minutes, and on 5 to 9 May a reading at noon that shows the date as
    /// day.month (5.5 on 5 May): five date matches for a person in mmol/L.
    /// </summary>
    private static List<SensorGlucose> DateMatchingHalfYear()
    {
        var readings = new List<SensorGlucose>();
        var start = TimeZoneHelper.ConvertTimeToUtc(HalfYear.From.ToDateTime(TimeOnly.MinValue), Sydney);
        var end = TimeZoneHelper.ConvertTimeToUtc(HalfYear.To.AddDays(1).ToDateTime(TimeOnly.MinValue), Sydney);
        for (var at = start; at < end; at = at.AddMinutes(5))
            readings.Add(new SensorGlucose { Timestamp = at, Mgdl = 6.0 * GlucoseConstants.MgdlPerMmol });
        foreach (var day in Enumerable.Range(5, 5))
        {
            var noon = new DateOnly(2026, 5, day).ToDateTime(new TimeOnly(12, 2, 30));
            readings.Add(new SensorGlucose
            {
                Timestamp = TimeZoneHelper.ConvertTimeToUtc(noon, Sydney),
                Mgdl = (day + 0.5) * GlucoseConstants.MgdlPerMmol,
            });
        }
        return readings;
    }

    private static WrappedStoryParts Parts(WrappedGlucoseFacts glucose, WrappedUnit unit) =>
        new(WrappedCalendar.On(new DateOnly(2026, 12, 3)), SydneyId, unit, false, 1, glucose,
            null, null, null, null, null, null, null, null, null, null);

    [Theory]
    [InlineData(WrappedUnit.Mmol, true)]
    [InlineData(WrappedUnit.Mgdl, false)]
    public void TheDateMatchSlideIsForMmolOnly(WrappedUnit unit, bool expected)
    {
        var glucose = WrappedGlucoseYear.Compute(
            DateMatchingHalfYear(), HalfYear, Sydney, unit == WrappedUnit.Mmol ? GlucoseUnit.Mmol : GlucoseUnit.MgDl, seed: 1);

        var kinds = WrappedStoryBuilder.Candidates(Parts(glucose, unit)).Select(c => c.Slide.Kind);

        if (expected)
            kinds.Should().Contain(WrappedSlideKind.DateMatch);
        else
            kinds.Should().NotContain(WrappedSlideKind.DateMatch);
    }

    [Fact]
    public void TheNumberSlidesCarryTheYearsCountsOfEachDisplayedValue()
    {
        var readings = DateMatchingHalfYear();
        var glucose = WrappedGlucoseYear.Compute(readings, HalfYear, Sydney, GlucoseUnit.Mmol, seed: 1);

        var favourite = WrappedStoryBuilder.Candidates(Parts(glucose, WrappedUnit.Mmol))
            .Single(c => c.Slide.Kind == WrappedSlideKind.Favourite).Slide.Favourite!;

        favourite.Value.Should().Be(6.0);
        favourite.HistogramFrom.Should().Be(2.2);
        favourite.HistogramStep.Should().Be(0.1);
        favourite.Counts.Should().HaveCount(145);
        favourite.Counts[60 - 22].Should().Be(favourite.Times, "the favourite's column holds its count");
        favourite.Counts.Sum().Should().Be(glucose.Readings.Count);
    }

    private static WrappedSources Sources(IReadOnlyList<SensorGlucose> glucose) =>
        new(glucose, null, [], [], null, 0, 0, new HashSet<long>(), [], [], [], [], null, [], null);

    [Fact]
    public void AComposedStoryRunsFromTheCoverToTheCodaWithOnePayloadASlide()
    {
        var opening = new WrappedOpening(2026, true, HalfYear.From, HalfYear.To, new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 31));
        var from = TimeZoneHelper.ConvertTimeToUtc(HalfYear.From.ToDateTime(TimeOnly.MinValue), Sydney);
        var to = TimeZoneHelper.ConvertTimeToUtc(HalfYear.To.AddDays(1).ToDateTime(TimeOnly.MinValue), Sydney);

        var story = WrappedService.Compose(new WrappedComputation(
            opening, HalfYear, Sydney, WrappedUnit.Mmol, true, null, 99, from, to, Sources(DateMatchingHalfYear())));

        story.Reason.Should().BeNull();
        story.Unit.Should().Be(WrappedUnit.Mmol);
        story.Hour12.Should().BeTrue();
        story.Days.Should().HaveCount(HalfYear.DayCount);
        story.Dots.GroupBy(d => d.Day).Should().OnlyContain(g => g.Count() <= 4);
        story.Slides[0].Kind.Should().Be(WrappedSlideKind.Cover);
        story.Slides[^1].Kind.Should().Be(WrappedSlideKind.Coda);
        story.Slides[^1].Coda!.Readings.Should().Be(story.Slides.Single(s => s.Kind == WrappedSlideKind.Readings).Readings!.Count);
        story.RuntimeSeconds.Should().BeLessThanOrEqualTo(WrappedCatalogue.RuntimeCapSeconds);

        var payloads = typeof(WrappedSlide).GetProperties()
            .Where(p => p.PropertyType.Namespace == typeof(WrappedSlide).Namespace && p.PropertyType.IsClass)
            .ToList();
        payloads.Should().HaveCount(Enum.GetValues<WrappedSlideKind>().Length);
        foreach (var slide in story.Slides)
            payloads.Count(p => p.GetValue(slide) is not null).Should().Be(1, $"{slide.Kind} carries exactly one payload");
    }

    [Fact]
    public void AWindowWithAFewDaysOfReadingsIsNotEnoughData()
    {
        var opening = new WrappedOpening(2026, true, HalfYear.From, HalfYear.To, new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 31));
        var from = TimeZoneHelper.ConvertTimeToUtc(HalfYear.From.ToDateTime(TimeOnly.MinValue), Sydney);
        var threeDays = DateMatchingHalfYear().Where(r => r.Timestamp < from.AddDays(3)).ToList();

        var story = WrappedService.Compose(new WrappedComputation(
            opening, HalfYear, Sydney, WrappedUnit.Mmol, null, null, 1, from, from.AddDays(181), Sources(threeDays)));

        story.Reason.Should().Be(WrappedUnavailableReason.NotEnoughData);
    }
}
