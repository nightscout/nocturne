using Nocturne.API.Tests.TestDoubles;
using Nocturne.Infrastructure.Data.Services;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using OrefModels = Nocturne.Core.Oref.Models;

namespace Nocturne.API.Tests.Services.Glucose;

/// <summary>
/// The basal the server forecast hands oref, read from stored records through the real <see cref="IobCobReader"/>.
/// The native library is not in CI, so these compare what oref is handed, not its answer.
/// </summary>
[Trait("Category", "Unit")]
public class PredictionDeliveredBasalTests
{
    private const long Minute = 60_000;
    private const double Scheduled = 1.0;
    private const double Tolerance = 1e-9;

    private static readonly DateTimeOffset Now = new(2026, 3, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly long NowMills = Now.ToUnixTimeMilliseconds();

    private readonly List<TempBasal> _stored = [];
    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<IStateSpanRepository> _stateSpans = MockStateSpans.Empty();
    private readonly Mock<ITherapySettingsResolver> _therapy = new();
    private readonly Mock<ISensitivityResolver> _sensitivity = new();
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<ICarbIntakeRepository> _carbs = new();
    private IobCalculator _iob = null!;
    private IobCobReader _reader = null!;
    private double? _scheduledNow;

    public PredictionDeliveredBasalTests()
    {
        _tempBasals
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, CancellationToken _) =>
                _stored
                    .Where(t => t.StartTimestamp >= from && t.StartTimestamp <= to)
                    .OrderBy(t => t.StartTimestamp)
                    .Take(limit)
                    .ToList()
                    .AsEnumerable());
        _therapy.Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(4.0);
        _sensitivity.Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(50.0);

        _boluses
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _carbs
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        UseSchedule(MockBasalSegments.Flat(Scheduled), Scheduled);
    }

    private void UseSchedule(Mock<IBasalSegmentService> segments, double? scheduledNow)
    {
        _scheduledNow = scheduledNow;
        var aps = Mock.Of<IApsSnapshotRepository>();
        var pump = Mock.Of<IPumpSnapshotRepository>();
        _iob = new IobCalculator(_therapy.Object, _sensitivity.Object, segments.Object, aps, pump, _stateSpans.Object);
        _reader = new IobCobReader(
            _iob, Mock.Of<ICobCalculator>(), _boluses.Object, _tempBasals.Object, _carbs.Object,
            Mock.Of<ITherapyTimelineResolver>(), segments.Object, ExtendedBolusSchedules.Of(segments.Object), _stateSpans.Object, aps, pump,
            TestTenantCache.Create(), new ScheduleConvention(), new CategoryReadContext(), TimeProvider.System, NullLogger<IobCobReader>.Instance);
    }

    /// <summary><paramref name="before"/> U/h until <paramref name="minutesAgo"/>, and <paramref name="after"/> since.</summary>
    private void ScheduleChanged(int minutesAgo, double before, double after) =>
        UseSchedule(
            MockBasalSegments.Of(
                new ScheduleEntry { TimeAsSeconds = 0, Value = before },
                new ScheduleEntry { TimeAsSeconds = (12 * 60 - minutesAgo) * 60, Value = after }),
            after);

    private void OverrideSince(int minutesAgo, double factor, params StateSpan[] others) =>
        MockStateSpans.Hold(_stateSpans,
        [
            .. others,
            new StateSpan
            {
                Category = StateSpanCategory.Override,
                StartTimestamp = Ago(minutesAgo).ToUtcDateTime(),
                Metadata = new Dictionary<string, object> { ["multiplier"] = factor },
            },
        ]);

    private static TempBasal Temp(double minutesAgo, double minutes, double? rate, string device = "loop") => new()
    {
        StartTimestamp = Now.UtcDateTime.AddMinutes(-minutesAgo),
        EndTimestamp = Now.UtcDateTime.AddMinutes(minutes - minutesAgo),
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
        Device = device,
    };

    /// <summary>Twelve temp basals of 30 minutes, one every 5 minutes over the last hour.</summary>
    private static IEnumerable<TempBasal> LoopHour(double rate, string device = "loop") =>
        Enumerable.Range(0, 12).Select(i => Temp(60 - 5 * i, 30, rate, device));

    private static long Ago(int minutes) => NowMills - minutes * Minute;

    private PredictionServiceTests.TestablePredictionService Service() =>
        new(
            Mock.Of<IEntryService>(e =>
                e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>())
                == Task.FromResult<IEnumerable<Entry>>(PredictionServiceTests.LevelReadings())),
            Mock.Of<Nocturne.Core.Contracts.Glucose.ICanonicalGlucoseService>(),
            Mock.Of<IPrimaryCgm>(),
            Mock.Of<ITreatmentService>(t =>
                t.GetDosesByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())
                == Task.FromResult<IReadOnlyList<Treatment>>(Array.Empty<Treatment>())),
            _reader,
            _iob,
            Mock.Of<IBasalRateResolver>(b =>
                b.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())
                == Task.FromResult(_scheduledNow)),
            _sensitivity.Object,
            Mock.Of<ICarbRatioResolver>(),
            PredictionServiceTests.TargetsSet(),
            _therapy.Object,
            Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(Now),
            NullLogger<PredictionService>.Instance)
        {
            Version = "test",
        };

    private async Task<List<OrefModels.OrefTreatment>> HandedAsync()
    {
        var service = Service();
        await Assert.ThrowsAsync<PredictionServiceTests.StopAtIob>(() => service.GetPredictionsAsync());
        service.Treatments!.Should().OnlyContain(t => t.EventType == TreatmentTypes.TempBasal);
        return service.Treatments!;
    }

    /// <summary>What the pieces deliver above the schedule, in units, added up as oref adds them: each against the rate scheduled now, for its whole length.</summary>
    private double Excess(IEnumerable<OrefModels.OrefTreatment> pieces) =>
        pieces.Sum(p => (p.Rate!.Value - (_scheduledNow ?? 0)) * p.Duration!.Value / 60);

    private static void ShouldCoverOnce(IReadOnlyList<OrefModels.OrefTreatment> pieces, long start, long end)
    {
        var at = (double)start;
        foreach (var piece in pieces)
        {
            ((double)piece.Mills!.Value).Should().BeApproximately(at, 0.5);
            at = piece.Mills.Value + piece.Duration!.Value * Minute;
        }

        at.Should().BeApproximately(end, 0.5);
    }

    [Theory]
    [InlineData(2.0, 1.0)]
    [InlineData(0.0, -1.0)]
    public async Task TempBasalsThatReplaceEachOther_AreHandedOverOncePerMinute(double rate, double excess)
    {
        _stored.AddRange(LoopHour(rate));

        var handed = await HandedAsync();

        ShouldCoverOnce(handed, Ago(60), NowMills);
        Excess(handed).Should().BeApproximately(excess, Tolerance);
    }

    [Fact]
    public async Task TheSameTempBasalsFromTwoUploaders_CountOnce()
    {
        _stored.AddRange(LoopHour(2.0));
        _stored.AddRange(LoopHour(2.0, "mirror"));

        var handed = await HandedAsync();

        ShouldCoverOnce(handed, Ago(60), NowMills);
        Excess(handed).Should().BeApproximately(1.0, Tolerance);
    }

    [Theory]
    [InlineData(10, 20.0)]
    [InlineData(null, 30.0)]
    public async Task ASuspensionOnlyThePumpStateReports_IsHandedOverAsZero(int? endedMinutesAgo, double minutes)
    {
        MockStateSpans.Hold(
            _stateSpans, MockStateSpans.Suspension(Ago(30), endedMinutesAgo is { } ended ? Ago(ended) : null));

        var handed = await HandedAsync();

        handed.Should().OnlyContain(p => p.Rate == 0);
        ShouldCoverOnce(handed, Ago(30), Ago(endedMinutesAgo ?? 0));
        handed.Sum(p => p.Duration).Should().BeApproximately(minutes, Tolerance);
    }

    // oref raises an action time of 4 hours to 5, and skips a record that started before its action time.
    [Theory]
    [InlineData(4.0, 5)]
    [InlineData(7.0, 7)]
    public async Task ATempBasalThatBeganBeforeTheWindow_IsHandedOverInPiecesThatStartInsideIt(double actionHours, int handedHours)
    {
        _therapy.Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(actionHours);
        _stored.Add(Temp(10 * 60, 12 * 60, 2.0));

        var handed = await HandedAsync();

        ShouldCoverOnce(handed, Ago(handedHours * 60), NowMills);
    }

    [Fact]
    public async Task ASuspensionOf90DaysThatEndedAnHourAgo_IsHandedOverOnlyWhereItStillActs()
    {
        // Two minutes off the hour, so the first step of its own grid inside the 5 hours starts 297 minutes ago.
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(Ago(90 * 24 * 60 + 2), Ago(60)));

        var handed = await HandedAsync();

        handed.Should().HaveCount(48);
        ShouldCoverOnce(handed, Ago(297), Ago(60));
        Excess(handed).Should().BeApproximately(-237 / 60.0, Tolerance);
    }

    [Theory]
    [InlineData(0.5, 1.0)]
    [InlineData(1.0, 0.5)]
    public async Task ALongSegmentThatDeliversTheSchedule_IsNoNetInsulinAfterTheScheduleChanges(double before, double after)
    {
        ScheduleChanged(60, before, after);
        _stored.Add(Temp(11 * 60, 10 * 60, before));

        var handed = await HandedAsync();

        ShouldCoverOnce(handed, Ago(5 * 60), Ago(60));
        handed.Should().OnlyContain(p => Math.Abs(p.Rate!.Value - after) < Tolerance);
    }

    [Fact]
    public async Task TempBasalsAtTheScheduleOfTheirOwnTime_AreNoNetInsulinTwoHoursAfterItRose()
    {
        ScheduleChanged(2 * 60, before: 0.5, after: 1.0);
        _stored.AddRange(Enumerable.Range(0, 8).Select(i => Temp(6 * 60 - 30 * i, 30, 0.5)));

        var handed = await HandedAsync();

        ShouldCoverOnce(handed, Ago(5 * 60), Ago(2 * 60));
        Excess(handed).Should().BeApproximately(0, Tolerance);
    }

    [Fact]
    public async Task ASuspensionUnderAHigherScheduleThanNow_IsHandedOverBelowZero()
    {
        ScheduleChanged(60, before: 2.0, after: 0.5);
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(Ago(120), Ago(60)));

        var handed = await HandedAsync();

        handed.Should().OnlyContain(p => p.Rate == -1.5);
        Excess(handed).Should().BeApproximately(-2.0, Tolerance);
    }

    [Fact]
    public async Task AnActiveOverride_ScalesWhatAStepIsMeasuredAgainst()
    {
        OverrideSince(60, 0.5);
        _stored.Add(Temp(120, 120, 1.0));

        var handed = await HandedAsync();

        ShouldCoverOnce(handed, Ago(120), NowMills);
        handed.Where(p => p.Mills < Ago(60)).Should().OnlyContain(p => p.Rate == 1.0);
        handed.Where(p => p.Mills >= Ago(60)).Should().OnlyContain(p => p.Rate == 1.5);
    }

    [Fact]
    public async Task WithNoSchedule_OnlyATempBasalWithItsOwnScheduledRateIsHandedOver()
    {
        UseSchedule(MockBasalSegments.None(), scheduledNow: null);
        var own = Temp(60, 30, 1.0);
        own.ScheduledRate = 0.5;
        _stored.AddRange([own, Temp(30, 30, 1.0)]);

        var handed = await HandedAsync();

        ShouldCoverOnce(handed, Ago(60), Ago(30));
        Excess(handed).Should().BeApproximately(0.25, Tolerance);
    }

    [Fact]
    public async Task ATempBasalOf4Minutes58Seconds_KeepsItsSeconds()
    {
        const double minutes = 298 / 60.0;
        _stored.Add(Temp(10, 30, 2.0));
        var next = Temp(5, 30, 0.5);
        next.StartTimestamp = Now.UtcDateTime.AddSeconds(298 - 600);
        _stored.Add(next);

        var first = (await HandedAsync())[0];

        first.Duration.Should().BeApproximately(minutes, Tolerance);
        using var sent = JsonDocument.Parse(JsonSerializer.Serialize(first));
        sent.RootElement.GetProperty("duration").GetDouble().Should().BeApproximately(minutes, Tolerance);
    }

    [Theory]
    [InlineData("loop", 20.0)]
    [InlineData("mirror", 60.0)]
    public async Task ATempBasalOfUnknownRate_IsLeftOutAndEndsOnlyTheOneItReplaced(string unknownDevice, double minutes)
    {
        _stored.Add(Temp(60, 60, 2.0));
        _stored.Add(Temp(40, 10, null, unknownDevice));

        var handed = await HandedAsync();

        handed.Should().OnlyContain(p => p.Rate == 2.0);
        handed.Sum(p => p.Duration).Should().BeApproximately(minutes, Tolerance);
    }

    /// <remarks>Both figures are rounded to 0.001 U, which is the tolerance.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheHandedPieces_GiveTheBasalIobOfTheCalculator(bool scheduleChanges)
    {
        var suspension = MockStateSpans.Suspension(Ago(90), Ago(70));
        MockStateSpans.Hold(_stateSpans, suspension);
        if (scheduleChanges)
        {
            ScheduleChanged(82, before: 0.6, after: 1.3);
            OverrideSince(40, 0.8, suspension);
        }

        _stored.Add(Temp(9 * 60, 7 * 60, 1.7));
        _stored.AddRange(LoopHour(2.0));
        _stored.AddRange(LoopHour(2.0, "mirror"));
        _stored.Add(Temp(100, 10, null));
        var inputs = await _reader.ReadInputsAsync(NowMills);
        var shown = await _iob.CalculateFromTreatmentsAsync(inputs.Boluses, inputs.TempBasals, inputs.Suspensions, NowMills);

        // FromTempBasals does not clip, so a minute handed over twice would count twice.
        var handed = _iob.FromTempBasals(
            [.. (await HandedAsync()).Select(p => new TempBasal
            {
                StartTimestamp = p.Mills!.Value.ToUtcDateTime(),
                EndTimestamp = (p.Mills.Value + (long)Math.Round(p.Duration!.Value * Minute)).ToUtcDateTime(),
                Rate = p.Rate,
            })],
            new TherapySnapshot(4.0, null, null, null, 0, [new ScheduleEntry { TimeAsSeconds = 0, Value = 50.0 }], null),
            (_, _) => _scheduledNow,
            NowMills,
            NowMills);

        shown.BasalIob.Should().NotBeNull().And.NotBe(0);
        handed.BasalIob!.Value.Should().BeApproximately(shown.BasalIob!.Value, 0.001);
    }

    [Fact]
    public async Task AFailedReadOfTheBasal_IsNoForecast()
    {
        _tempBasals
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("connection refused"));
        var service = Service();

        await Assert.ThrowsAsync<NpgsqlException>(() => service.GetPredictionsAsync());

        service.Treatments.Should().BeNull();
    }
}
