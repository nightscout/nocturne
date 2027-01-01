using Nocturne.API.Tests.TestDoubles;
using Nocturne.Infrastructure.Data.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Clinical.Treatments;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

[Trait("Category", "Unit")]
public partial class RetrospectiveControllerTests
{
    private readonly Mock<IIobCalculator> _iobCalculatorMock = new();
    private readonly Mock<ICobCalculator> _cobCalculatorMock = new();
    private readonly Mock<IEntryService> _entryServiceMock = new();
    private readonly Mock<IBolusRepository> _bolusRepoMock = new();
    private readonly Mock<ICarbIntakeRepository> _carbIntakeRepoMock = new();
    private readonly Mock<ITempBasalRepository> _tempBasalRepoMock = new();
    private readonly Mock<IStateSpanRepository> _stateSpans = MockStateSpans.Empty();
    private readonly Mock<ITherapyTimelineResolver> _therapyTimelineResolverMock = new();
    private readonly Mock<IBasalSegmentService> _basalSegments = MockBasalSegments.Flat(0.8);
    private readonly CategoryReadContext _reads = new();
    private readonly Mock<ILogger<RetrospectiveController>> _loggerMock = new();

    public RetrospectiveControllerTests()
    {
        _therapyTimelineResolverMock
            .Setup(r => r.BuildAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long from, long to, string? _, CancellationToken _) =>
                new TherapyTimeline([new TherapySegment(from, to, Therapy())]));
    }

    private static TherapySnapshot Therapy() => new(
        3.0, 30.0, null, null, 0,
        [new ScheduleEntry { TimeAsSeconds = 0, Value = 95.0 }], null);

    private void SetupOverride(DateTime start, DateTime end, double factor) =>
        _stateSpans
            .Setup(r => r.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>>
            {
                [StateSpanCategory.Override] =
                [
                    new StateSpan
                    {
                        Category = StateSpanCategory.Override,
                        StartTimestamp = start,
                        EndTimestamp = end,
                        Metadata = new Dictionary<string, object> { ["insulinNeedsScaleFactor"] = factor },
                    },
                ],
            });

    private void VerifyOverridesReadOnce(CancellationToken token) =>
        _stateSpans.Verify(
            r => r.GetByCategories(
                It.Is<IEnumerable<StateSpanCategory>>(c => c.SequenceEqual(new[] { StateSpanCategory.Override })),
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), token),
            Times.Once);

    private RetrospectiveController CreateController(TimeProvider? timeProvider = null)
    {
        var reader = new IobCobReader(_iobCalculatorMock.Object, _cobCalculatorMock.Object, _bolusRepoMock.Object,
            _tempBasalRepoMock.Object, _carbIntakeRepoMock.Object, _therapyTimelineResolverMock.Object, _basalSegments.Object, ExtendedBolusSchedules.Of(_basalSegments.Object),
            _stateSpans.Object, Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(),
            TestTenantCache.Create(partition: null), new ScheduleConvention(), new CategoryReadContext(), TimeProvider.System, NullLogger<IobCobReader>.Instance);
        return CreateController(reader, timeProvider);
    }

    private RetrospectiveController CreateController(
        IIobCobSeriesReader seriesReader, TimeProvider? timeProvider = null, IIobCobReader? pointReader = null)
    {
        var controller = new RetrospectiveController(
            _entryServiceMock.Object,
            _tempBasalRepoMock.Object,
            _bolusRepoMock.Object,
            Mock.Of<IPumpSnapshotRepository>(),
            _basalSegments.Object, ExtendedBolusSchedules.Of(_basalSegments.Object),
            _stateSpans.Object,
            pointReader ?? new IobCobReader(_iobCalculatorMock.Object, _cobCalculatorMock.Object, _bolusRepoMock.Object,
                _tempBasalRepoMock.Object, _carbIntakeRepoMock.Object, _therapyTimelineResolverMock.Object, _basalSegments.Object, ExtendedBolusSchedules.Of(_basalSegments.Object),
                _stateSpans.Object, Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(),
                TestTenantCache.Create(partition: null), new ScheduleConvention(), new CategoryReadContext(), TimeProvider.System, NullLogger<IobCobReader>.Instance),
            seriesReader,
            _reads,
            timeProvider ?? TimeProvider.System,
            _loggerMock.Object);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = new HashSet<string> { Scope.FullAccess };
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        return controller;
    }

    [Fact]
    public async Task GetBasalTimeline_TempStartedTwoHoursBeforeTheDay_AppearsForItsInDayPart()
    {
        var dayStart = new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        var straddling = new TempBasal
        {
            StartTimestamp = dayStart.AddHours(-2),
            EndTimestamp = dayStart.AddHours(1),
            Origin = TempBasalOrigin.Algorithm,
            Rate = 0.1,
        };
        _tempBasalRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                new[] { straddling }.Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to).ToList());

        var result = await CreateController().GetBasalTimeline("2024-01-15", intervalMinutes: 30);

        var data = ((BasalTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!;
        data.Where(p => p.Time < new DateTimeOffset(dayStart.AddHours(1)).ToUnixTimeMilliseconds())
            .Should().OnlyContain(p => p.IsTemp && p.Rate == 0.1);
        data.Where(p => p.Time >= new DateTimeOffset(dayStart.AddHours(1)).ToUnixTimeMilliseconds())
            .Should().OnlyContain(p => !p.IsTemp && p.Rate == 0.8);
    }

    [Fact]
    public async Task GetBasalTimeline_TempOfUnknownRate_ShowsNoRateRatherThanTheSchedule()
    {
        var dayStart = new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        _tempBasalRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new TempBasal
                {
                    StartTimestamp = dayStart.AddHours(2),
                    EndTimestamp = dayStart.AddHours(4),
                    Origin = TempBasalOrigin.Manual,
                },
                new TempBasal
                {
                    StartTimestamp = dayStart.AddHours(6),
                    EndTimestamp = dayStart.AddHours(8),
                    Rate = 1.5,
                    Origin = TempBasalOrigin.Suspended,
                },
            ]);

        var result = await CreateController().GetBasalTimeline("2024-01-15", intervalMinutes: 60);

        var data = ((BasalTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!;
        data.Single(p => p.Hour == 3).Rate.Should().BeNull();
        data.Single(p => p.Hour == 5).Rate.Should().Be(0.8);
        data.Single(p => p.Hour == 7).Rate.Should().Be(0, "a suspend delivers nothing, whatever rate it carries");
    }

    [Fact]
    public async Task GetBasalTimeline_TempSupersededBeforeTheDay_DoesNotClaimItsStoredSpan()
    {
        var dayStart = new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        TempBasal Temp(double fromHours, double toHours, double rate) => new()
        {
            Device = "loop",
            StartTimestamp = dayStart.AddHours(fromHours),
            EndTimestamp = dayStart.AddHours(toHours),
            Origin = TempBasalOrigin.Algorithm,
            Rate = rate,
        };
        var stored = new[] { Temp(-4, 4, 0.0), Temp(-3.5, -3, 0.5), Temp(1, 2, 2.0) };
        _tempBasalRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _, CancellationToken _) =>
                stored.Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to).ToList());

        var result = await CreateController().GetBasalTimeline("2024-01-15", intervalMinutes: 60);

        var data = ((BasalTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!;
        data.Single(p => p.Hour == 0).Should().Match<BasalDataPoint>(p => !p.IsTemp && p.Rate == 0.8);
        data.Single(p => p.Hour == 1).Should().Match<BasalDataPoint>(p => p.IsTemp && p.Rate == 2.0);
    }

    [Fact]
    public async Task GetBasalTimeline_ScalesTheScheduledRateByAnActiveOverride()
    {
        var dayStart = new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        SetupOverride(dayStart.AddHours(6), dayStart.AddHours(8), 0.5);
        _tempBasalRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<TempBasal>());
        using var cts = new CancellationTokenSource();

        var result = await CreateController().GetBasalTimeline("2024-01-15", intervalMinutes: 60, cts.Token);

        var data = ((BasalTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!;
        data.Where(p => p.Hour is 6 or 7).Should().OnlyContain(p => p.Rate == 0.4 && !p.IsTemp);
        data.Where(p => p.Hour is not (6 or 7)).Should().OnlyContain(p => p.Rate == 0.8);
        VerifyOverridesReadOnce(cts.Token);
    }

    private void SetupTimelineDependencies()
    {
        _entryServiceMock
            .Setup(s => s.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Entry>());

        _bolusRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<BolusKind?>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Bolus>());

        _tempBasalRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<TempBasal>());

        _carbIntakeRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CarbIntake>());
    }

    [Fact]
    public async Task GetRetrospectiveTimeline_ShowsTheOverrideScaledRateAsDeliveredBasal()
    {
        SetupTimelineDependencies();
        var dayStart = new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        SetupOverride(dayStart.AddHours(6), dayStart.AddHours(8), 0.5);
        using var cts = new CancellationTokenSource();

        var result = await CreateController().GetRetrospectiveTimeline("2024-01-15", 60, cts.Token);

        var data = ((RetrospectiveTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!;
        data.Where(p => p.Hour is 6 or 7).Should().OnlyContain(p => p.BasalRate == 0.4 && !p.IsTemp);
        data.Where(p => p.Hour is not (6 or 7)).Should().OnlyContain(p => p.BasalRate == 0.8);
        VerifyOverridesReadOnce(cts.Token);
    }

    [Fact]
    public async Task GetRetrospectiveTimeline_ReadsEveryEntryOfTheDayByTime()
    {
        SetupTimelineDependencies();
        EntryQuery? captured = null;
        _entryServiceMock
            .Setup(s => s.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<EntryQuery, CancellationToken>((query, _) => captured = query)
            .ReturnsAsync(new List<Entry>());
        var controller = CreateController();

        await controller.GetRetrospectiveTimeline("2024-01-15");

        captured.Should().NotBeNull();
        captured!.Type.Should().BeNull();
        captured.Count.Should().Be(5000);
        var find = FindQuery.Parse(captured.Find);
        find.FromMills.Should().Be(new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
        find.ToMills.Should().Be(new DateTimeOffset(2024, 1, 16, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() - 1);
    }

    [Fact]
    public async Task GetRetrospectiveData_QueriesSgvAroundTheTime()
    {
        // Arrange
        var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        _entryServiceMock
            .Setup(s => s.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Entry>());

        _bolusRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<BolusKind?>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Bolus>());

        _tempBasalRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<TempBasal>());

        _carbIntakeRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CarbIntake>());

        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(),
                It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(),
                It.IsAny<long?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 0 });

        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(),
                It.IsAny<List<Bolus>?>(),
                It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(),
                It.IsAny<bool>(),
                It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult());

        var controller = CreateController();

        // Act
        var result = await controller.GetRetrospectiveData(time);

        // Assert
        result.Result.Should().BeOfType<OkObjectResult>();

        var fromMills = time - (30 * 60 * 1000);
        var toMills = time + (5 * 60 * 1000);
        var expectedFind = $"{{\"mills\":{{\"$gte\":{fromMills},\"$lte\":{toMills}}}}}";

        _entryServiceMock.Verify(
            s => s.QueryEntriesAsync(
                It.Is<EntryQuery>(q => q.Type == "sgv" && q.Count == 50 && q.Skip == 0 && q.Find == expectedFind && !q.ReverseResults),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetRetrospectiveData_InsideAPumpSuspensionStillRunning_ShowsNoBasal()
    {
        SetupTimelineDependencies();
        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<long?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 0 });
        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult());
        var at = new DateTimeOffset(2024, 1, 15, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(at - 60 * 60 * 1000, null));

        var result = await CreateController().GetRetrospectiveData(at);

        var basal = ((RetrospectiveDataResponse)((OkObjectResult)result.Result!).Value!).Basal!;
        basal.Rate.Should().Be(0);
        basal.IsTemp.Should().BeTrue();
    }

    [Fact]
    public async Task GetRetrospectiveData_IsNeverReadAsThePresent()
    {
        SetupTimelineDependencies();
        var at = new DateTimeOffset(2024, 1, 15, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var reader = new Mock<IIobCobReader>();
        reader
            .Setup(r => r.ReadTotalAsync(It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long time, bool live, CancellationToken _) => new IobCobReading(
                new IobResult { Iob = live ? 9 : 1.5 }, new CobResult { Cob = live ? 90 : 20 },
                new IobCobInputs([], [], [], PumpSuspensions.None))
            { At = time });

        var result = await CreateController(Mock.Of<IIobCobSeriesReader>(), pointReader: reader.Object).GetRetrospectiveData(at);

        var data = (RetrospectiveDataResponse)((OkObjectResult)result.Result!).Value!;
        data.Iob!.Total.Should().Be(1.5);
        data.Cob!.Total.Should().Be(20);
    }

    /// <summary>The scheduled basal is 0.8 U/h, and a temp basal runs from 10:00 to 11:00. The edge is at 06:00.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForAClampedReader_TheScheduleIsNoBasalUntilTwelveHoursAfterTheEdge(bool clamped)
    {
        SetupTimelineDependencies();
        _iobCalculatorMock
            .Setup(s => s.FromTempBasals(
                It.IsAny<List<TempBasal>>(), It.IsAny<TherapySnapshot>(), It.IsAny<Func<TempBasal, long, double?>>(),
                It.IsAny<long>(), It.IsAny<long>()))
            .Returns(new IobResult { Iob = 0 });
        if (clamped)
            _reads.ClampMemberHistory();
        var dayStart = new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.Zero);
        var temp = new TempBasal
        {
            StartTimestamp = dayStart.UtcDateTime.AddHours(10),
            EndTimestamp = dayStart.UtcDateTime.AddHours(11),
            Rate = 0.1,
            Origin = TempBasalOrigin.Algorithm,
        };
        _tempBasalRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [temp]);
        var points = new Mock<IIobCobReader>();
        points
            .Setup(r => r.ReadTotalAsync(It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long at, bool _, CancellationToken _) => new IobCobReading(
                new IobResult { Iob = 0 }, null, new IobCobInputs([], [temp], [], PumpSuspensions.None))
            { At = at });
        var time = new FakeTimeProvider(dayStart.AddHours(30));
        var controller = CreateController(time);

        var byDay = ((BasalTimelineResponse)((OkObjectResult)(await controller.GetBasalTimeline("2024-01-15", 60)).Result!).Value!)
            .Data!.Select(p => (p.Rate, p.IsTemp)).ToList();
        var timeline = ((RetrospectiveTimelineResponse)((OkObjectResult)(await controller.GetRetrospectiveTimeline("2024-01-15", 60)).Result!).Value!)
            .Data!.Select(p => (p.BasalRate, p.IsTemp)).ToList();
        var atPoints = new List<(double? Rate, bool IsTemp)>();
        var pointController = CreateController(Mock.Of<IIobCobSeriesReader>(), time, points.Object);
        for (var hour = 0; hour < 24; hour++)
        {
            var at = await pointController.GetRetrospectiveData(dayStart.AddHours(hour).ToUnixTimeMilliseconds());
            var basal = ((RetrospectiveDataResponse)((OkObjectResult)at.Result!).Value!).Basal;
            atPoints.Add((basal?.Rate, basal?.IsTemp ?? false));
        }

        var expected = Enumerable.Range(0, 24)
            .Select(hour => hour == 10 ? ((double?)0.1, true) : (clamped && hour < 18 ? null : 0.8, false));
        byDay.Should().Equal(expected);
        timeline.Should().Equal(expected);
        atPoints.Should().Equal(expected);
    }

    [Fact]
    public async Task GetBasalTimeline_ForToday_ShowsAPumpSuspensionStillRunningOnlyUntilNow()
    {
        SetupTimelineDependencies();
        var dayStart = new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.Zero);
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(dayStart.AddHours(8).ToUnixTimeMilliseconds(), null));

        var result = await CreateController(new FakeTimeProvider(dayStart.AddHours(10)))
            .GetBasalTimeline("2024-01-15", intervalMinutes: 60);

        var data = ((BasalTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!;
        data.Single(p => p.Hour == 9).Should().Match<BasalDataPoint>(p => p.IsTemp && p.Rate == 0);
        data.Single(p => p.Hour == 12).Should().Match<BasalDataPoint>(p => !p.IsTemp && p.Rate == 0.8);
    }

    [Fact]
    public async Task GetRetrospectiveTimeline_ForToday_ShowsAPumpSuspensionStillRunningOnlyUntilNow()
    {
        SetupTimelineDependencies();
        _iobCalculatorMock
            .Setup(s => s.FromTempBasals(
                It.IsAny<List<TempBasal>>(), It.IsAny<TherapySnapshot>(), It.IsAny<Func<TempBasal, long, double?>>(),
                It.IsAny<long>(), It.IsAny<long>()))
            .Returns(new IobResult { Iob = 0 });
        var dayStart = new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.Zero);
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(dayStart.AddHours(8).ToUnixTimeMilliseconds(), null));

        var result = await CreateController(new FakeTimeProvider(dayStart.AddHours(10)))
            .GetRetrospectiveTimeline("2024-01-15", 60);

        var data = ((RetrospectiveTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!;
        data.Single(p => p.Hour == 9).Should().Match<RetrospectiveDataPoint>(p => p.IsTemp && p.BasalRate == 0);
        data.Single(p => p.Hour == 12).Should().Match<RetrospectiveDataPoint>(p => !p.IsTemp && p.BasalRate == 0.8);
    }

    [Fact]
    public async Task GetRetrospectiveData_ShowsTheOverrideScaledRateAsBasal()
    {
        SetupTimelineDependencies();
        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<long?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 0 });
        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult());
        var at = new DateTime(2024, 1, 15, 7, 0, 0, DateTimeKind.Utc);
        SetupOverride(at.AddHours(-1), at.AddHours(1), 0.5);
        using var cts = new CancellationTokenSource();

        var result = await CreateController().GetRetrospectiveData(new DateTimeOffset(at).ToUnixTimeMilliseconds(), cts.Token);

        var basal = ((RetrospectiveDataResponse)((OkObjectResult)result.Result!).Value!).Basal!;
        basal.Rate.Should().Be(0.4);
        basal.IsTemp.Should().BeFalse();
        VerifyOverridesReadOnce(cts.Token);
    }

    private void SetupNoBasalSchedule() =>
        _basalSegments
            .Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(AsyncEnumerable.Empty<BasalSegment>());

    [Fact]
    public async Task GetBasalTimeline_WithNoBasalSchedule_ShowsNoRateOutsideATemp()
    {
        SetupTimelineDependencies();
        SetupNoBasalSchedule();
        var dayStart = new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        _tempBasalRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TempBasal
            {
                StartTimestamp = dayStart.AddHours(3),
                EndTimestamp = dayStart.AddHours(4),
                Rate = 1.5,
                Origin = TempBasalOrigin.Manual,
            }]);

        var result = await CreateController().GetBasalTimeline("2024-01-15", intervalMinutes: 60);

        var data = ((BasalTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!;
        data.Single(p => p.Hour == 3).Should().Match<BasalDataPoint>(p => p.IsTemp && p.Rate == 1.5);
        data.Where(p => p.Hour != 3).Should().NotBeEmpty().And.OnlyContain(p => p.Rate == null && !p.IsTemp);
    }

    [Fact]
    public async Task GetRetrospectiveTimeline_WithNoBasalSchedule_ShowsNoBasalRate()
    {
        SetupTimelineDependencies();
        SetupNoBasalSchedule();

        var result = await CreateController().GetRetrospectiveTimeline("2024-01-15", 60);

        var data = ((RetrospectiveTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!;
        data.Should().NotBeEmpty().And.OnlyContain(p => p.BasalRate == null && !p.IsTemp);
    }

    [Fact]
    public async Task GetRetrospectiveData_WithNoBasalSchedule_HasNoBasal()
    {
        SetupTimelineDependencies();
        SetupNoBasalSchedule();
        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<long?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 0 });
        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult());

        var result = await CreateController().GetRetrospectiveData(
            new DateTimeOffset(2024, 1, 15, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());

        ((RetrospectiveDataResponse)((OkObjectResult)result.Result!).Value!).Basal.Should().BeNull();
    }

    [Fact]
    public async Task GetRetrospectiveTimeline_AsksTheReaderForTheDaysTicksWithCarbs()
    {
        SetupTimelineDependencies();
        var reader = new Mock<IIobCobSeriesReader>();
        reader
            .Setup(r => r.ReadSeriesAsync(It.IsAny<IobCobSeriesWindow>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobSeriesReading([], [], [], [], PumpSuspensions.None, new TherapyTimeline([new TherapySegment(0, 1, Therapy())]), new ScheduledBasal([], [])));
        using var cts = new CancellationTokenSource();
        var now = new DateTimeOffset(2024, 1, 15, 13, 7, 0, TimeSpan.Zero);

        await CreateController(reader.Object, new FakeTimeProvider(now)).GetRetrospectiveTimeline("2024-01-15", 5, cts.Token);

        var dayStart = new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        reader.Verify(r => r.ReadSeriesAsync(
            new IobCobSeriesWindow(dayStart, dayStart + (23 * 60 + 55) * 60 * 1000L, 5 * 60 * 1000L)
            {
                ReadEnd = dayStart + 24 * 60 * 60 * 1000L - 1,
            },
            now.ToUnixTimeMilliseconds(), true, cts.Token), Times.Once);
    }

    [Fact]
    public async Task GetRetrospectiveTimeline_AnUnknownTick_IsNullAndNeverZero()
    {
        SetupTimelineDependencies();
        var dayStart = new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var reader = new Mock<IIobCobSeriesReader>();
        reader
            .Setup(r => r.ReadSeriesAsync(It.IsAny<IobCobSeriesWindow>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobSeriesReading(
                [new IobCobTick(dayStart, null, IobCobSource.Calculated, null, IobCobSource.Calculated)],
                [], [], [], PumpSuspensions.None, new TherapyTimeline([new TherapySegment(0, 1, Therapy())]), new ScheduledBasal([], [])));

        var result = await CreateController(reader.Object).GetRetrospectiveTimeline("2024-01-15", 5, CancellationToken.None);

        var point = ((RetrospectiveTimelineResponse)((OkObjectResult)result.Result!).Value!).Data!.Single();
        point.Iob.Should().BeNull();
        point.BolusIob.Should().BeNull();
        point.BasalIob.Should().BeNull();
        point.Cob.Should().BeNull();
    }

    [Fact]
    public async Task GetRetrospectiveData_AnUnknownIob_IsNullAndNeverZero()
    {
        SetupTimelineDependencies();
        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(),
                It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult());
        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CobResult?)null)
            .Callback((List<CarbIntake> _, List<Bolus>? _, List<TempBasal>? _, PumpSuspensions _, long _, bool _, Action<IReadOnlyList<MissingTherapySetting>>? onUnknown, CancellationToken _) =>
                onUnknown!([MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate]));

        var result = await CreateController().GetRetrospectiveData(
            new DateTimeOffset(2024, 1, 15, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());

        var response = (RetrospectiveDataResponse)((OkObjectResult)result.Result!).Value!;
        response.Iob!.Total.Should().BeNull();
        response.IobMissingSettings.Should().Equal(MissingTherapySetting.InsulinActionTime);
        response.Cob.Should().BeNull();
        response.CobMissingSettings.Should().Equal([MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate]);
    }

    [Fact]
    public async Task GetRetrospectiveData_AKnownCob_GivesNoReason()
    {
        SetupTimelineDependencies();
        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(),
                It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 1.2 });
        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult { Cob = 12 });

        var result = await CreateController().GetRetrospectiveData(
            new DateTimeOffset(2024, 1, 15, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());

        var response = (RetrospectiveDataResponse)((OkObjectResult)result.Result!).Value!;
        response.Cob!.Total.Should().Be(12);
        response.CobMissingSettings.Should().BeNull();
    }

    [Fact]
    public async Task GetRetrospectiveData_AKnownIob_GivesNoReasonForAnUnknownOne()
    {
        SetupTimelineDependencies();
        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(),
                It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 1.2, ExtendedBolusCountedWhole = true });
        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CobResult?)null);

        var result = await CreateController().GetRetrospectiveData(
            new DateTimeOffset(2024, 1, 15, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());

        var response = (RetrospectiveDataResponse)((OkObjectResult)result.Result!).Value!;
        response.Iob!.Total.Should().Be(1.2);
        response.IobMissingSettings.Should().BeNull();
        response.Iob.ExtendedBolusCountedWhole.Should().BeTrue();
    }

    [Fact]
    public async Task GetRetrospectiveData_AKnownBolusBesideAnUnknownTemp_HasNoPartOfTheUnknownTotal()
    {
        var time = new DateTimeOffset(2024, 1, 15, 7, 0, 0, TimeSpan.Zero);
        SetupTimelineDependencies();
        _bolusRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Bolus>
            {
                new()
                {
                    Timestamp = time.AddMinutes(-60).UtcDateTime,
                    Insulin = 2.0,
                    InsulinContext = new TreatmentInsulinContext { Dia = 5.0, Peak = 55 },
                },
            });
        _tempBasalRepoMock
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<TempBasal>
            {
                new() { StartTimestamp = time.AddMinutes(-30).UtcDateTime, EndTimestamp = time.UtcDateTime, Rate = 0 },
            });
        var noDia = new Mock<ITherapySettingsResolver>();
        noDia.Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((double?)null);
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity.Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(50.0);
        var calculator = new IobCalculator(noDia.Object, sensitivity.Object, _basalSegments.Object,
            Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(), _stateSpans.Object);
        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(),
                It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((List<Bolus> b, List<TempBasal>? t, PumpSuspensions s, long at, long? until, bool live, CancellationToken ct) =>
                calculator.CalculateTotalAsync(b, t, s, at, until, live, ct));
        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CobResult?)null);

        var result = await CreateController().GetRetrospectiveData(time.ToUnixTimeMilliseconds());

        var iob = ((RetrospectiveDataResponse)((OkObjectResult)result.Result!).Value!).Iob!;
        iob.Total.Should().BeNull();
        iob.Bolus.Should().BeNull();
        iob.Basal.Should().BeNull();
    }

    [Fact]
    public async Task GetRetrospectiveTimeline_ReadsTheDaysRecordsPastTheLastTick()
    {
        SetupTimelineDependencies();
        using var cts = new CancellationTokenSource();

        await CreateController().GetRetrospectiveTimeline("2024-01-15", 60, cts.Token);

        var dayEnd = new DateTime(2024, 1, 15, 23, 59, 59, 999, DateTimeKind.Utc);
        _tempBasalRepoMock.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), dayEnd, null, null, It.IsAny<int>(), 0, false, cts.Token), Times.Once);
        _bolusRepoMock.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), dayEnd, null, null, It.IsAny<int>(), 0, false,
            It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), cts.Token), Times.Once);
    }

    /// <summary>A change from or to a stand-in is not known, so none is given.</summary>
    [Theory]
    [InlineData(null, "Above", null)]
    [InlineData("Above", null, null)]
    [InlineData(null, null, 1)]
    public async Task GetRetrospectiveData_SaysWhenTheReadingWasPastTheSensorsRange(string? before, string? at, int? delta)
    {
        const long time = 1_800_000_000_000;
        SetupTimelineDependencies();
        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(),
                It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(),
                It.IsAny<long?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 0 });
        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(),
                It.IsAny<List<Bolus>?>(),
                It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(),
                It.IsAny<bool>(),
                It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult());
        _entryServiceMock
            .Setup(s => s.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Entry>
            {
                new() { Mills = time - 300_000, Mgdl = 400, OutsideSensorRange = before },
                new() { Mills = time, Mgdl = 401, OutsideSensorRange = at },
            });

        var result = await CreateController().GetRetrospectiveData(time);

        var glucose = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<RetrospectiveDataResponse>().Subject.Glucose!;
        glucose.Value.Should().Be(401);
        glucose.OutsideSensorRange.Should().Be(at is null ? null : SensorRangeSide.Above);
        glucose.Delta.Should().Be(delta);
    }

    /// <summary>300 and HIGH give no number between them: the stand-in is not where glucose was.</summary>
    [Theory]
    [InlineData(300_000, 300, null)]
    [InlineData(600_000, 401, SensorRangeSide.Above)]
    public async Task GetRetrospectiveData_TakesTheNearerReadingNextToAStandIn(long after, int value, SensorRangeSide? side)
    {
        const long start = 1_800_000_000_000;
        SetupTimelineDependencies();
        _entryServiceMock
            .Setup(s => s.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Entry>
            {
                new() { Mills = start, Mgdl = 300 },
                new() { Mills = start + 900_000, Mgdl = 401, OutsideSensorRange = "Above" },
            });
        _iobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(),
                It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(),
                It.IsAny<long?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 0 });
        _cobCalculatorMock
            .Setup(s => s.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(),
                It.IsAny<List<Bolus>?>(),
                It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(),
                It.IsAny<bool>(),
                It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult());
        var result = await CreateController().GetRetrospectiveData(start + after);

        var glucose = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<RetrospectiveDataResponse>().Subject.Glucose!;
        glucose.Value.Should().Be(value);
        glucose.OutsideSensorRange.Should().Be(side);
        glucose.Delta.Should().BeNull();
    }
}
