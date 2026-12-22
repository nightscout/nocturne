using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Glucose;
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
    private readonly IobCalculator _iob;
    private readonly IobCobReader _reader;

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

        var boluses = new Mock<IBolusRepository>();
        boluses
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var carbs = new Mock<ICarbIntakeRepository>();
        carbs
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var segments = MockBasalSegments.Flat(Scheduled).Object;
        var aps = Mock.Of<IApsSnapshotRepository>();
        var pump = Mock.Of<IPumpSnapshotRepository>();
        _iob = new IobCalculator(_therapy.Object, _sensitivity.Object, segments, aps, pump, _stateSpans.Object);
        _reader = new IobCobReader(
            _iob, Mock.Of<ICobCalculator>(), boluses.Object, _tempBasals.Object, carbs.Object,
            Mock.Of<ITherapyTimelineResolver>(), segments, _stateSpans.Object, aps, pump,
            TestTenantCache.Create(), NullLogger<IobCobReader>.Instance);
    }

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
                == Task.FromResult<IEnumerable<Entry>>(new[] { new Entry { Sgv = 150, Mgdl = 150, Mills = NowMills } })),
            Mock.Of<ITreatmentService>(t =>
                t.GetTreatmentsByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>())
                == Task.FromResult<IReadOnlyList<Treatment>>(Array.Empty<Treatment>())),
            _reader,
            Mock.Of<IBasalRateResolver>(b =>
                b.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())
                == Task.FromResult<double?>(Scheduled)),
            _sensitivity.Object,
            Mock.Of<ICarbRatioResolver>(),
            Mock.Of<ITargetRangeResolver>(),
            _therapy.Object,
            Mock.Of<IPatientInsulinRepository>(),
            new FakeTimeProvider(Now),
            NullLogger<PredictionService>.Instance)
        {
            Version = "test",
            Status = new OrefModels.GlucoseStatus { Glucose = 150 },
        };

    private async Task<List<OrefModels.OrefTreatment>> HandedAsync()
    {
        var service = Service();
        await Assert.ThrowsAsync<PredictionServiceTests.StopAtIob>(() => service.GetPredictionsAsync());
        service.Treatments!.Should().OnlyContain(t => t.EventType == TreatmentTypes.TempBasal);
        return service.Treatments!;
    }

    /// <summary>What the pieces deliver above the schedule, in units, added up as oref adds them: each for its whole length.</summary>
    private static double Excess(IEnumerable<OrefModels.OrefTreatment> pieces) =>
        pieces.Sum(p => (p.Rate!.Value - Scheduled) * p.Duration!.Value / 60);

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

    [Fact]
    public async Task ATempBasalThatBeganBeforeTheWindow_IsHandedOverInPiecesThatStartInsideIt()
    {
        _stored.Add(Temp(10 * 60, 12 * 60, 2.0));

        var handed = await HandedAsync();

        ShouldCoverOnce(handed, Ago(10 * 60), NowMills);
        // oref reads a record by its start, so the last 4 hours must start as pieces of their own.
        var acting = handed.Where(p => p.Mills >= Ago(4 * 60)).ToList();
        ShouldCoverOnce(acting, Ago(4 * 60), NowMills);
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
    [Fact]
    public async Task TheHandedPieces_GiveTheBasalIobOfTheCalculator()
    {
        _stored.Add(Temp(9 * 60, 7 * 60, 1.7));
        _stored.AddRange(LoopHour(2.0));
        _stored.AddRange(LoopHour(2.0, "mirror"));
        _stored.Add(Temp(100, 10, null));
        MockStateSpans.Hold(_stateSpans, MockStateSpans.Suspension(Ago(90), Ago(70)));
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
            (_, _) => Scheduled,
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
