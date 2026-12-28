using System.Diagnostics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>
/// COB of a window with very many records, which reads the insulin activity off steps of time. Splitting each record
/// into many of the same instant changes no insulin, so the window as recorded gives the value to compare with.
/// </summary>
public class DenseCarbWindowTests
{
    private const long Minute = 60_000;
    private const long Now = 1_750_000_200_000;
    private const int Parts = 200;

    private static readonly TherapySnapshot Snapshot = Settings(dia: 5.0);

    private static TherapySnapshot Settings(double? dia) => new(
        dia: dia, carbsPerHour: 30.0, timezone: null, ccpPercentage: null, ccpTimeshiftMs: 0,
        sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 50.0 }],
        carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 10.0 }]);

    private readonly IobCalculator _iob;
    private readonly CobCalculator _cob;

    public DenseCarbWindowTests()
    {
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity.Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(50.0);
        var ratio = new Mock<ICarbRatioResolver>();
        ratio.Setup(c => c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(10.0);
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(30.0);
        therapy.Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(5.0);
        var aps = new Mock<IApsSnapshotRepository>();
        var pump = new Mock<IPumpSnapshotRepository>();
        _iob = new IobCalculator(
            therapy.Object, sensitivity.Object, MockBasalSegments.Flat(1).Object, aps.Object, pump.Object, MockStateSpans.Empty().Object);
        _cob = new CobCalculator(_iob, sensitivity.Object, ratio.Object, therapy.Object, aps.Object);
    }

    public static TheoryData<int> Minutes() => [-200, -90, -45, -10, 0, 30];

    [Theory]
    [MemberData(nameof(Minutes))]
    public void AWindowOfManyPartsHasTheCobOfTheWhole(int minute)
    {
        var at = Now + minute * Minute;
        var whole = _cob.FromCarbIntakes(Carbs(), Boluses(1), Temps(), Snapshot, (_, _) => 1.0, at)!;
        var parts = _cob.FromCarbIntakes(Carbs(), Boluses(Parts * 10), Temps(), Snapshot, (_, _) => 1.0, at)!;

        parts.Cob.Should().BeApproximately(whole.Cob, 0.6);
        parts.RawCarbImpact.Should().BeApproximately(whole.RawCarbImpact!.Value, 0.01);
    }

    [Theory]
    [MemberData(nameof(Minutes))]
    public async Task AWindowOfManyPartsHasTheCobOfTheWhole_ReadAtOneTime(int minute)
    {
        var at = Now + minute * Minute;
        var whole = (await _cob.CalculateFromTreatmentsAsync(Carbs(), Boluses(1), Temps(), PumpSuspensions.None, at))!;
        var parts = (await _cob.CalculateFromTreatmentsAsync(Carbs(), Boluses(Parts * 10), Temps(), PumpSuspensions.None, at))!;

        parts.Cob.Should().BeApproximately(whole.Cob, 0.6);
    }

    [Fact]
    public void InsulinWithNoActionTimeLeavesTheCobUnknown()
    {
        IReadOnlyList<MissingTherapySetting>? missing = null;

        _cob.FromCarbIntakes(Carbs(), Boluses(Parts * 10), Temps(), Settings(dia: null), (_, _) => 1.0, Now, m => missing = m).Should().BeNull();

        missing.Should().Equal(MissingTherapySetting.InsulinActionTime);
    }

    /// <summary>Insulin with no action time leaves the COB unknown only while a reading takes it in.</summary>
    [Theory]
    [InlineData(-120, null, false)]
    [InlineData(null, -120, false)]
    [InlineData(-25 * 60, null, true)]
    [InlineData(null, -25 * 60, true)]
    public void InsulinWithNoActionTimeIsReadAsInAWindowOfFewRecords(int? bolusAt, int? tempAt, bool known)
    {
        foreach (var parts in new[] { 1, Parts * 10 })
        {
            var boluses = Boluses(parts);
            foreach (var bolus in boluses)
                bolus.InsulinContext = new TreatmentInsulinContext { Dia = 5 };
            if (bolusAt is { } at)
                boluses.Add(new Bolus { Timestamp = (Now + at * Minute).ToUtcDateTime(), Insulin = 1 });
            List<TempBasal> temps = tempAt is { } start
                ? [new() { StartTimestamp = (Now + start * Minute).ToUtcDateTime(), EndTimestamp = (Now + (start + 30) * Minute).ToUtcDateTime(), Rate = 3 }]
                : [];

            (_cob.FromCarbIntakes(Carbs(), boluses, temps, Settings(dia: null), (_, _) => 1.0, Now) is not null)
                .Should().Be(known, "{0} parts", parts);
        }
    }

    /// <summary>A dose or a rate no pump gives leaves the COB unknown while it can act, and not after.</summary>
    [Theory]
    [InlineData(-120, null, false)]
    [InlineData(null, -120, false)]
    [InlineData(-900, null, true)]
    [InlineData(null, -900, true)]
    public async Task AnAmountNoPumpGivesIsReadAsInAWindowOfFewRecords(int? bolusAt, int? tempAt, bool known)
    {
        foreach (var parts in new[] { 1, Parts * 10 })
        {
            var boluses = Boluses(parts);
            if (bolusAt is { } bolus)
                boluses.Add(new Bolus { Timestamp = (Now + bolus * Minute).ToUtcDateTime(), Insulin = 1e300 });
            var temps = Temps();
            if (tempAt is { } temp)
                temps.Insert(0, new TempBasal
                {
                    StartTimestamp = (Now + temp * Minute).ToUtcDateTime(),
                    EndTimestamp = (Now + (temp + 10) * Minute).ToUtcDateTime(),
                    Rate = 1e300,
                });

            (_cob.FromCarbIntakes(Carbs(), boluses, temps, Snapshot, (_, _) => 1.0, Now) is not null)
                .Should().Be(known, "{0} parts, from a snapshot", parts);
            (await _cob.CalculateFromTreatmentsAsync(Carbs(), boluses, temps, PumpSuspensions.None, Now) is not null)
                .Should().Be(known, "{0} parts, read at one time", parts);
        }
    }

    [Fact]
    public async Task ManyCarbsBesideManyBolusesAreRead()
    {
        var carbs = Enumerable.Range(0, 4000)
            .Select(i => new CarbIntake { Timestamp = (Now - 300 * Minute + i * 4000).ToUtcDateTime(), Carbs = 1 }).ToList();
        var boluses = Enumerable.Range(0, 4000)
            .Select(i => new Bolus { Timestamp = (Now - 300 * Minute + i * 4000).ToUtcDateTime(), Insulin = 0.01 }).ToList();
        var clock = Stopwatch.StartNew();

        for (var tick = 0; tick < 100; tick++)
            _cob.FromCarbIntakes(carbs, boluses, null, Snapshot, (_, _) => 1.0, Now + tick * Minute);
        await _cob.CalculateFromTreatmentsAsync(carbs, boluses, null, PumpSuspensions.None, Now);

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "a busy runner that collects coverage needs up to 7 s");
    }

    private static List<CarbIntake> Carbs() =>
    [
        .. new[] { (-240, 60), (-180, 15), (-60, 40), (-20, 25), (-5, 10) }.Select(c =>
            new CarbIntake { Timestamp = (Now + c.Item1 * Minute).ToUtcDateTime(), Carbs = c.Item2 }),
    ];

    private static List<Bolus> Boluses(int parts) =>
    [
        .. new[] { (-241, 6.0), (-120, 0.7), (-61, 4.0), (-33, 0.5), (-6, 1.0) }.SelectMany(b =>
            Enumerable.Range(0, parts).Select(_ =>
                new Bolus { Timestamp = (Now + b.Item1 * Minute).ToUtcDateTime(), Insulin = b.Item2 / parts })),
    ];

    private static List<TempBasal> Temps() =>
    [
        new()
        {
            StartTimestamp = (Now - 100 * Minute).ToUtcDateTime(),
            EndTimestamp = (Now - 40 * Minute).ToUtcDateTime(),
            Rate = 3,
        },
    ];
}
