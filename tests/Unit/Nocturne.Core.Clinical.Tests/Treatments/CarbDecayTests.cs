using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>When carbs start to decay, what holds them back, and at which time each setting is read.</summary>
public class CarbDecayTests
{
    private const long Minute = 60 * 1000;

    /// <summary>2025-06-15T15:10:00Z.</summary>
    private const long Now = 1_750_000_200_000;

    private const int ThreePm = 15 * 3600;
    private const double CarbsPerHour = 30;

    [Theory]
    [InlineData(19, 0)]
    [InlineData(20, 0)]
    [InlineData(21, 1)]
    public async Task CarbsAreOnBoardButDoNotDecay_ForTheirFirstTwentyMinutes(int minutesAgo, double isDecaying)
    {
        var result = await CobAsync(Snapshot([(0, 50)], [(0, 10)]), [Carbs(minutesAgo, 60)]);

        Assert.Equal(isDecaying, result.IsDecaying);
        Assert.Equal(isDecaying * 50 / 10 * CarbsPerHour / 60, result.RawCarbImpact!.Value, 9);
        Assert.Equal(Now + (120 + 20 - minutesAgo) * Minute, result.DecayedBy);
        Assert.Equal(Math.Min(60, 60 + (20 - minutesAgo) * CarbsPerHour / 60), result.Cob, 9);
    }

    /// <summary>The profile absorbs 30 g/h. Without an absorption time of its own an entry keeps that rate.</summary>
    [Theory]
    [InlineData(180, 80, 40)]
    [InlineData(60, 1, 60)]
    [InlineData(60, 50, 30)]
    [InlineData(null, 80, 30)]
    [InlineData(0, 10, 60)]
    [InlineData(0, 21, 0)]
    [InlineData(-60, 80, 30)]
    public async Task TheCarbsLeft_AreTheTimeLeftAtTheEntrysOwnRate(int? absorptionMinutes, int minutesAgo, double expected)
    {
        var result = await CobAsync(Snapshot([(0, 50)], [(0, 10)]), [Carbs(minutesAgo, 60, absorptionMinutes)]);

        Assert.Equal(expected, result.Cob, 9);
    }

    /// <summary>
    /// The bolus and the end of the meal are those of <see cref="ActiveInsulin_HoldsBackCarbsThatWouldBeGoneWithoutIt"/>,
    /// so 10.16 g are held back: 30 minutes at 20 g/h and 14 at 45 g/h, of which 10 have passed.
    /// </summary>
    [Theory]
    [InlineData(90, 20, 20 / 3.0)]
    [InlineData(40, 4, 3)]
    public async Task InsulinHoldsBackTheSameGrams_WhateverTheEntrysRate(int absorptionMinutes, int minutesLeft, double expected)
    {
        var result = await CobAsync(
            Snapshot([(0, 50)], [(0, 20)]), [Carbs(absorptionMinutes + 30, 30, absorptionMinutes)], [BolusOf(90, 12)]);

        Assert.Equal(Now + minutesLeft * Minute, result.DecayedBy);
        Assert.Equal(expected, result.Cob, 9);
    }

    [Fact]
    public async Task ASecondMeal_IsAbsorbedAfterTheFirst_AndDecaysFromTheMomentItIsEaten()
    {
        // The first is gone at 40 minutes from now: 20 g left. The second adds its hour after that.
        var result = await CobAsync(Snapshot([(0, 50)], [(0, 10)]), [Carbs(40, 30), Carbs(10, 30)]);

        Assert.Equal(20 + 30, result.Cob, 9);
        Assert.Equal(Now + 100 * Minute, result.DecayedBy);
        Assert.Equal(1, result.IsDecaying);
    }

    [Fact]
    public async Task ActiveInsulin_HoldsBackCarbsThatWouldBeGoneWithoutIt()
    {
        // 30 g eaten 90 minutes ago end 10 minutes ago. The bolus of 12 U acts then at
        // 50 * 12 * (2 / 180 - 5 * 2 / 180 / 105) = 6.349. The start of the average is the end of the
        // meal before, and with none it is 0, so 20 * 3.175 * 8 / 50 = 10.2 g or 20 minutes more.
        List<Bolus> boluses = [BolusOf(90, 12)];
        var snapshot = Snapshot([(0, 50)], [(0, 20)]);

        var held = await CobAsync(snapshot, [Carbs(90, 30)], boluses);
        var alone = await CobAsync(snapshot, [Carbs(90, 30)]);

        Assert.Equal(Now + 10 * Minute, held.DecayedBy);
        Assert.Equal(5, held.Cob, 9);
        Assert.Equal(Now - 10 * Minute, alone.DecayedBy);
        Assert.Equal(0, alone.Cob);
    }

    [Fact]
    public async Task ABolusPastItsAction_ChangesNothingAboutTheDelay()
    {
        var snapshot = Snapshot([(0, 50)], [(0, 20)]);

        var result = await CobAsync(snapshot, [Carbs(90, 30)], [BolusOf(300, 1), BolusOf(90, 12)]);

        Assert.Equal(Now + 10 * Minute, result.DecayedBy);
        Assert.Equal(5, result.Cob, 9);
    }

    [Fact]
    public async Task AnEntryOfNoCarbs_IsNoMeal()
    {
        var snapshot = Snapshot([(0, 50)], [(0, 10)]);

        var afterAMeal = await CobAsync(snapshot, [Carbs(60, 40), Carbs(5, 0)]);
        var alone = await Calculator(snapshot, _ => null)
            .CalculateFromTreatmentsAsync([Carbs(10, 0)], [], null, PumpSuspensions.None, Now);

        Assert.Equal(40, afterAMeal.LastCarbs!.Carbs);
        Assert.Equal(0, alone!.Cob);
    }

    [Fact]
    public async Task TheDelayReadsTheRatioAndSensitivityOfTheMeal_AndTheCarbImpactThoseOfNow()
    {
        // Eaten at 14:40, before both schedules change at 15:00. 40 g end 70 minutes from now without
        // the bolus, which acts then at the sensitivity of that time:
        // 100 * 12 * (2 / 180 - 55 * 2 / 180 / 105) = 6.349. Averaged with 0 for no meal before, the
        // delay is 10 * 3.175 * 8 / 50 = 5.1 g, or 10 minutes.
        var snapshot = Snapshot([(0, 50), (ThreePm, 100)], [(0, 10), (ThreePm, 15)]);

        var result = await CobAsync(snapshot, [Carbs(30, 40)], [BolusOf(60, 12)]);

        Assert.Equal(Now + 80 * Minute, result.DecayedBy);
        Assert.Equal(100.0 / 15 * CarbsPerHour / 60, result.RawCarbImpact!.Value, 9);
    }

    [Fact]
    public async Task CarbsAreAbsorbedAtTheRateOfTheMeal_AndTheCarbImpactReadsTheRateOfNow()
    {
        var snapshot = Snapshot([(0, 50)], [(0, 10)]);

        var result = await Calculator(snapshot, rateAt: t => t < Now - 10 * Minute ? 20 : 30)
            .CalculateFromTreatmentsAsync([Carbs(30, 40)], [], null, PumpSuspensions.None, Now);

        Assert.Equal(Now + 110 * Minute, result!.DecayedBy);
        Assert.Equal(30, result.CarbsHr);
        Assert.Equal(50.0 / 10 * 30 / 60, result.RawCarbImpact!.Value, 9);
    }

    /// <summary>The COB of a single reading, which the chart's calculation from a snapshot must give too.</summary>
    private static async Task<CobResult> CobAsync(TherapySnapshot snapshot, List<CarbIntake> carbs, List<Bolus>? boluses = null)
    {
        var calculator = Calculator(snapshot, _ => CarbsPerHour);
        var single = await calculator.CalculateFromTreatmentsAsync(carbs, boluses ?? [], null, PumpSuspensions.None, Now);
        var chart = calculator.FromCarbIntakes(carbs, boluses ?? [], null, snapshot, (_, _) => null, Now);

        Assert.Equal(
            (single!.Cob, single.DecayedBy, single.IsDecaying, single.RawCarbImpact),
            (chart!.Cob, chart.DecayedBy, chart.IsDecaying, chart.RawCarbImpact));
        return single;
    }

    private static CobCalculator Calculator(TherapySnapshot snapshot, Func<long, double?> rateAt)
    {
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity
            .Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => snapshot.FindSensitivityAt(t));
        var carbRatio = new Mock<ICarbRatioResolver>();
        carbRatio
            .Setup(c => c.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => snapshot.CarbRatioAt(t));
        var settings = new Mock<ITherapySettingsResolver>();
        settings
            .Setup(t => t.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => rateAt(t));
        settings
            .Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot.Dia);
        var iob = new IobCalculator(
            settings.Object, sensitivity.Object, MockBasalSegments.None().Object, Mock.Of<IApsSnapshotRepository>(),
            Mock.Of<IPumpSnapshotRepository>(), MockStateSpans.Empty().Object);
        return new CobCalculator(iob, sensitivity.Object, carbRatio.Object, settings.Object, Mock.Of<IApsSnapshotRepository>());
    }

    private static TherapySnapshot Snapshot((int Seconds, double Value)[] sensitivity, (int Seconds, double Value)[] carbRatio) => new(
        dia: 3, CarbsPerHour, timezone: null, ccpPercentage: null, ccpTimeshiftMs: 0,
        sensitivity.Select(e => new ScheduleEntry { TimeAsSeconds = e.Seconds, Value = e.Value }),
        carbRatio.Select(e => new ScheduleEntry { TimeAsSeconds = e.Seconds, Value = e.Value }));

    private static CarbIntake Carbs(int minutesAgo, double grams, int? absorptionMinutes = null) => new()
    {
        AbsorptionTime = absorptionMinutes,
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - minutesAgo * Minute).UtcDateTime,
        Carbs = grams,
    };

    private static Bolus BolusOf(int minutesAgo, double units) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Now - minutesAgo * Minute).UtcDateTime,
        Insulin = units,
    };
}
