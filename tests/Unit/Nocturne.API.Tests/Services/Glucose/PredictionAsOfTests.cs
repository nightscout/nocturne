using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Oref;
using OrefModels = Nocturne.Core.Oref.Models;

namespace Nocturne.API.Tests.Services.Glucose;

/// <summary>A forecast as of a past time is made from what was known and in force then.</summary>
public class PredictionAsOfTests
{
    private const long Minute = 60_000;
    private static readonly DateTimeOffset AsOf = DateTimeOffset.Parse("2026-03-22T12:00:00Z");
    private static readonly long AsOfMills = AsOf.ToUnixTimeMilliseconds();

    [Fact]
    public async Task EveryInput_IsReadAtTheAskedTime_AndOrefIsGivenThatTime()
    {
        var run = new Run();

        var forecast = await run.Service.GetPredictionsAsync("Weekend", AsOf);

        run.Queries.Should().NotBeEmpty().And.OnlyContain(q => q.ToMills == AsOfMills);
        run.TreatmentRange.Should().Be((AsOfMills - 24 * 60 * Minute, AsOfMills));
        run.TimesRead.Should().NotBeEmpty().And.OnlyContain(t => t == AsOfMills);
        run.ProfilesRead.Should().NotBeEmpty().And.OnlyContain(p => p == "Weekend");
        run.Service.TimesGiven.Should().Contain([("iob", AsOf), ("cob", AsOf), ("forecast", AsOf)]).And.OnlyContain(t => t.At == AsOf);
        forecast.Timestamp.Should().Be(AsOf);
    }

    [Fact]
    public async Task OrefIsGivenTheReadingsNewestFirst_WithoutTheErrorCodes()
    {
        var run = new Run(
            new Entry { Mgdl = 110, Mills = AsOfMills - 25 * Minute },
            new Entry { Mgdl = 120, Mills = AsOfMills - 20 * Minute },
            new Entry { Mgdl = 130, Mills = AsOfMills - 15 * Minute },
            new Entry { Mgdl = 140, Mills = AsOfMills - 10 * Minute },
            new Entry { Mgdl = 38, Mills = AsOfMills - 6 * Minute },
            new Entry { Mgdl = 0, Mills = AsOfMills - 5 * Minute },
            new Entry { Mgdl = 150, Mills = AsOfMills });

        await run.Service.GetPredictionsAsync(asOf: AsOf);

        run.Service.Readings.Select(r => r.Sgv).Should().Equal(150, 140, 130, 120, 110);
    }

    [Fact]
    public async Task ANewestReadingOfZero_IsNotTheCurrentGlucose()
    {
        var run = new Run(
            new Entry { Mgdl = 0, Mills = AsOfMills },
            new Entry { Mgdl = 150, Mills = AsOfMills - 5 * Minute },
            new Entry { Mgdl = 140, Mills = AsOfMills - 10 * Minute });

        var forecast = await run.Service.GetPredictionsAsync(asOf: AsOf);

        (forecast.CurrentBg, forecast.Delta).Should().Be((150, 10));
    }

    /// <summary>The stand-in stays in what oref is given, so an alert that reads the forecast still has one.</summary>
    [Theory]
    [InlineData(0, "Above", true)]
    [InlineData(40, "Below", true)]
    [InlineData(60, "Above", false)]
    [InlineData(0, null, false)]
    public async Task AForecastFromAStandIn_IsMadeFromItAndMarked(int minutesAgo, string? side, bool estimate)
    {
        var standIn = new Entry { Mgdl = 401, Mills = AsOfMills - minutesAgo * Minute, OutsideSensorRange = side };
        Entry[] measured = [new Entry { Mgdl = 150, Mills = AsOfMills }, new Entry { Mgdl = 150, Mills = AsOfMills - 5 * Minute }];
        var run = new Run([.. measured.Where(e => e.Mills != standIn.Mills), standIn]);

        var forecast = await run.Service.GetPredictionsAsync(asOf: AsOf);

        forecast.IsEstimate.Should().Be(estimate);
        forecast.CurrentBg.Should().Be(minutesAgo == 0 ? 401 : 150, "the stand-in is still what the forecast starts from");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CarbsBesideInsulinTheClampHides_AreNotCountedInTheForecast(bool lacksHiddenCarbs)
    {
        var enoughForCob = Enumerable.Range(0, 60).Select(i => new Entry { Mgdl = 150, Mills = AsOfMills - i * 5 * Minute }).ToArray();

        var forecast = await new Run(lacksHiddenCarbs, enoughForCob).Service.GetPredictionsAsync(asOf: AsOf);

        (forecast.Cob is null, forecast.CarbsNotCounted).Should().Be((lacksHiddenCarbs, lacksHiddenCarbs));
    }

    private sealed class Run
    {
        public Run(params Entry[] readings) : this(lacksHiddenCarbs: false, readings)
        {
        }

        public Run(bool lacksHiddenCarbs, params Entry[] readings)
        {
            if (readings.Length == 0)
                readings = Enumerable.Range(0, 5).Select(i => new Entry { Mgdl = 150, Mills = AsOfMills - i * 5 * Minute }).ToArray();

            double? At(double value, long time, string? profile)
            {
                TimesRead.Add(time);
                ProfilesRead.Add(profile);
                return value;
            }

            var entries = new Mock<IEntryService>();
            entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
                .Callback((EntryQuery query, CancellationToken _) => Queries.Add(query))
                .ReturnsAsync(readings);
            var treatments = new Mock<ITreatmentService>();
            treatments.Setup(t => t.GetTreatmentsByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Callback((long from, long to, CancellationToken _) => TreatmentRange = (from, to))
                .ReturnsAsync([new Treatment { Carbs = 20, Mills = AsOfMills }]);
            var iobCob = new Mock<IIobCobReader>();
            iobCob.Setup(r => r.ReadInputsAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
                .Callback((long at, CancellationToken _) => TimesRead.Add(at))
                .ReturnsAsync(new IobCobInputs([], [], [], PumpSuspensions.None) { LacksHiddenCarbs = lacksHiddenCarbs });
            var iob = new Mock<IIobCalculator>();
            iob.Setup(i => i.NetBasalStepsAsync(
                    It.IsAny<List<Core.Models.V4.TempBasal>>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<long>(),
                    It.IsAny<CancellationToken>()))
                .Callback((List<Core.Models.V4.TempBasal> _, PumpSuspensions _, long time, long _, CancellationToken _) => TimesRead.Add(time))
                .ReturnsAsync([]);
            var basal = new Mock<IBasalRateResolver>();
            basal.Setup(b => b.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((long t, string? p, CancellationToken _) => At(1, t, p));
            var sensitivity = new Mock<ISensitivityResolver>();
            sensitivity.Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((long t, string? p, CancellationToken _) => At(50, t, p));
            var ratio = new Mock<ICarbRatioResolver>();
            ratio.Setup(c => c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((long t, string? p, CancellationToken _) => At(10, t, p));
            var targets = new Mock<ITargetRangeResolver>();
            targets.Setup(r => r.FindBGTargetRangeAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((long t, string? p, CancellationToken _) => (At(90, t, p)!.Value, 120));
            var settings = new Mock<ITherapySettingsResolver>();
            settings.Setup(s => s.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((long t, string? p, CancellationToken _) => At(5, t, p));

            Service = new CapturingService(
                entries.Object, treatments.Object, iobCob.Object, iob.Object, basal.Object, sensitivity.Object, ratio.Object,
                targets.Object, settings.Object);
        }

        public CapturingService Service { get; }
        public List<EntryQuery> Queries { get; } = [];
        public (long From, long To) TreatmentRange { get; private set; }
        public List<long> TimesRead { get; } = [];
        public List<string?> ProfilesRead { get; } = [];
    }

    private sealed class CapturingService(
        IEntryService entries,
        ITreatmentService treatments,
        IIobCobReader iobCob,
        IIobCalculator iobCalculator,
        IBasalRateResolver basalRate,
        ISensitivityResolver sensitivity,
        ICarbRatioResolver carbRatio,
        ITargetRangeResolver targetRange,
        ITherapySettingsResolver therapySettings)
        : PredictionService(entries, treatments, iobCob, iobCalculator, basalRate, sensitivity, carbRatio, targetRange,
            therapySettings, Mock.Of<IPatientInsulinRepository>(), new FakeTimeProvider(AsOf.AddDays(3)),
            NullLogger<PredictionService>.Instance)
    {
        public List<OrefModels.GlucoseReading> Readings { get; private set; } = [];
        public List<(string Step, DateTimeOffset At)> TimesGiven { get; } = [];

        internal override string? OrefVersion() => "test";

        internal override OrefModels.IobData? CalculateIob(
            OrefModels.OrefProfile profile, List<OrefModels.OrefTreatment> orefTreatments, DateTimeOffset now)
        {
            TimesGiven.Add(("iob", now));
            return new OrefModels.IobData();
        }

        internal override OrefModels.CobResult? CalculateCob(
            OrefModels.OrefProfile profile, List<OrefModels.GlucoseReading> glucose,
            List<OrefModels.OrefTreatment> orefTreatments, DateTimeOffset now)
        {
            Readings = glucose;
            TimesGiven.Add(("cob", now));
            return new OrefModels.CobResult();
        }

        internal override GlucosePredictions? GetPredictions(
            OrefModels.OrefProfile profile, OrefModels.GlucoseStatus glucoseStatus, OrefModels.IobData iobData,
            OrefModels.CurrentTemp currentTemp, DateTimeOffset now, double cob)
        {
            TimesGiven.Add(("forecast", now));
            return null;
        }
    }
}
