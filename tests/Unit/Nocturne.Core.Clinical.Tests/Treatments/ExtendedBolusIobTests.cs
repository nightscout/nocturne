using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Core.Clinical.Tests.Treatments;

/// <summary>
/// Insulin on board of an extended bolus, at a DIA of 3 hours on the iob.js curve. The expected values are
/// <c>sum(units of a 5 minute part * curve(age of the part))</c>, worked out apart from the calculator.
/// </summary>
public class ExtendedBolusIobTests
{
    private const long Minute = 60_000;
    private const long Start = 1_750_000_200_000;

    private readonly IobCalculator _calculator;

    public ExtendedBolusIobTests()
    {
        var therapySettings = new Mock<ITherapySettingsResolver>();
        therapySettings
            .Setup(t => t.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3.0);
        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity
            .Setup(s => s.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(95.0);
        _calculator = new IobCalculator(
            therapySettings.Object,
            sensitivity.Object,
            MockBasalSegments.Flat(1.0).Object,
            new Mock<IApsSnapshotRepository>().Object,
            new Mock<IPumpSnapshotRepository>().Object,
            MockStateSpans.Empty().Object);
    }

    private static Bolus Bolus(
        double insulin, BolusType? type, double? minutes, double? immediate = null, double? programmed = null) => new()
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start).UtcDateTime,
            Insulin = insulin,
            BolusType = type,
            Duration = minutes,
            ImmediateInsulin = immediate,
            Programmed = programmed,
        };

    private static TherapySnapshot Snapshot(double? dia = 3.0) => new(
        dia: dia, carbsPerHour: 30.0, timezone: null, ccpPercentage: null, ccpTimeshiftMs: 0,
        sensitivityEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 95.0 }],
        carbRatioEntries: [new ScheduleEntry { TimeAsSeconds = 0, Value = 10.0 }]);

    private double? IobAt(Bolus bolus, double minutes) => _calculator.FromBoluses([bolus], Start + (long)(minutes * Minute)).Iob;

    /// <summary>The worked example: 6 U over four hours.</summary>
    [Theory]
    [InlineData(30, 0.724)]
    [InlineData(120, 1.927)]
    [InlineData(240, 2.0)]
    [InlineData(300, 0.669)]
    [InlineData(420, 0.0)]
    public void A_square_bolus_counts_in_parts_over_its_duration(double minutes, double expected)
    {
        IobAt(Bolus(6, BolusType.Square, 240), minutes).Should().BeApproximately(expected, 0.0005);
    }

    [Theory]
    [InlineData(30, 5.533)]
    [InlineData(120, 1.048)]
    [InlineData(240, 0.0)]
    public void A_normal_bolus_counts_from_its_start(double minutes, double expected)
    {
        IobAt(Bolus(6, BolusType.Normal, null), minutes).Should().BeApproximately(expected, 0.0005);
        IobAt(Bolus(6, null, null), minutes).Should().BeApproximately(expected, 0.0005);
    }

    /// <summary>Nightscout's Combo Bolus sends the part given at once as its insulin, beside the duration of the rest.</summary>
    [Fact]
    public void A_duration_with_no_type_does_not_spread_the_insulin()
    {
        var result = _calculator.FromBoluses([Bolus(6, null, 240)], Start + 30 * Minute);

        result.Iob.Should().BeApproximately(5.533, 0.0005);
        result.ExtendedBolusCountedWhole.Should().BeFalse();
    }

    [Theory]
    [InlineData(30, 2.327)]
    [InlineData(120, 1.634)]
    [InlineData(240, 1.333)]
    public void A_dual_bolus_counts_its_immediate_part_at_once_and_the_rest_in_parts(double minutes, double expected)
    {
        var result = _calculator.FromBoluses([Bolus(6, BolusType.Dual, 240, immediate: 2)], Start + (long)minutes * Minute);

        result.Iob.Should().BeApproximately(expected, 0.0005);
        result.ExtendedBolusCountedWhole.Should().BeFalse();
    }

    [Theory]
    [InlineData(BolusType.Dual, 240d, null)]
    [InlineData(BolusType.Dual, null, 2d)]
    [InlineData(BolusType.Square, null, null)]
    [InlineData(BolusType.Square, 0d, null)]
    [InlineData(BolusType.Square, 721d, null)]
    public void An_extended_bolus_of_unknown_shape_counts_from_its_start_and_says_so(
        BolusType type, double? minutes, double? immediate)
    {
        var bolus = Bolus(6, type, minutes, immediate);

        var acting = _calculator.FromBoluses([bolus], Start + 30 * Minute);
        acting.Iob.Should().BeApproximately(5.533, 0.0005);
        acting.ExtendedBolusCountedWhole.Should().BeTrue();
        // Its last insulin can come at its end, or 12 hours after its start when that is not known, and acts 3 hours.
        var lastActs = (minutes is > 0 and <= 720 ? minutes.Value : 720) + 180;
        bool SaidAt(double at) => _calculator.FromBoluses([bolus], Start + (long)(at * Minute)).ExtendedBolusCountedWhole;
        SaidAt(240).Should().BeTrue("the sum has none of it left, and it can still act");
        SaidAt(lastActs - 1).Should().BeTrue();
        SaidAt(lastActs).Should().BeFalse();
    }

    [Fact]
    public async Task The_total_says_that_it_counts_an_extended_bolus_whole()
    {
        var total = await _calculator.CalculateTotalAsync(
            [Bolus(6, BolusType.Dual, 240), Bolus(1, null, null)], null, PumpSuspensions.None, Start + 30 * Minute);

        total.ExtendedBolusCountedWhole.Should().BeTrue();
    }

    /// <summary><see cref="Nocturne.Core.Models.V4.Bolus.Duration"/> is the time it ran, whatever was programmed.</summary>
    [Fact]
    public void What_was_programmed_does_not_change_how_long_it_ran()
    {
        IobAt(Bolus(3, BolusType.Square, 120, programmed: 6), 120).Should().BeApproximately(1.927, 0.0005);
    }

    [Theory]
    [InlineData(240d, 3d, 6d, 120d)]
    [InlineData(240d, 6d, 6d, 240d)]
    [InlineData(240d, 6.1, 6d, 240d)]
    [InlineData(240d, null, 6d, 240d)]
    [InlineData(240d, 0d, 6d, 240d)]
    [InlineData(240d, 3d, null, 240d)]
    [InlineData(null, 3d, 6d, null)]
    public void One_that_gave_less_than_was_programmed_ran_for_its_share_of_the_time(
        double? minutes, double? given, double? programmed, double? expected)
    {
        Nocturne.Core.Models.V4.Bolus.RanFor(minutes, given, programmed).Should().Be(expected);
    }

    [Fact]
    public void Half_of_it_is_given_at_half_its_duration_in_equal_parts()
    {
        var steps = BolusDelivery.Of(Bolus(6, BolusType.Square, 240)).Steps(Start + 120 * Minute).ToList();

        steps.Should().HaveCount(24);
        steps.Should().OnlyContain(s => Math.Abs(s.Units - 0.125) < 1e-9);
        steps.Sum(s => s.Units).Should().BeApproximately(3.0, 1e-9);
        steps.Select(s => s.Mills).Should().Equal(Enumerable.Range(0, 24).Select(i => Start + i * 5 * Minute));
    }

    [Theory]
    [InlineData(2, 0.05)]
    [InlineData(32, 0.8)]
    [InlineData(240, 6.0)]
    [InlineData(600, 6.0)]
    public void Only_what_was_given_by_the_time_asked_about_counts(double minutes, double given)
    {
        var bolus = Bolus(6, BolusType.Square, 240);
        var until = Start + (long)(minutes * Minute);

        BolusDelivery.Of(bolus).Steps(until).Sum(s => s.Units).Should().BeApproximately(given, 1e-9);
        IobAt(bolus, minutes).Should().BeLessThanOrEqualTo(given);
    }

    /// <summary>The carb delay reads the activity at a later time; what the bolus is still to give is not in it.</summary>
    [Fact]
    public void Nothing_given_after_the_cutoff_counts_at_a_later_time()
    {
        var given = Bolus(3, BolusType.Square, 120);
        var running = Bolus(6, BolusType.Square, 240);
        var (cutoff, later) = (Start + 120 * Minute, Start + 180 * Minute);

        var expected = _calculator.FromBoluses([given], Snapshot(), later, later);
        var actual = _calculator.FromBoluses([running], Snapshot(), later, cutoff);

        actual.Iob.Should().Be(expected.Iob).And.BeApproximately(0.669, 0.0005);
        actual.Activity.Should().BeApproximately(expected.Activity!.Value, 1e-9);
    }

    [Fact]
    public async Task The_total_at_a_later_time_leaves_out_what_was_not_given_yet()
    {
        var total = await _calculator.CalculateTotalAsync(
            [Bolus(6, BolusType.Square, 240)], null, PumpSuspensions.None, Start + 180 * Minute, deliveredUntil: Start + 120 * Minute);

        total.BolusIob.Should().BeApproximately(0.669, 0.0005);
    }

    /// <summary>
    /// AAPS sends an extended bolus as a temp basal of <see cref="TempBasalOrigin.ExtendedBolus"/>, and the bolus
    /// beside it, when it sends one, with no insulin.
    /// </summary>
    [Fact]
    public async Task One_sent_as_a_temp_basal_counts_once_as_the_same_square_bolus_does()
    {
        var at = Start + 120 * Minute;
        var temp = new TempBasal
        {
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start + 240 * Minute).UtcDateTime,
            Rate = 2.5, // 1 U/h scheduled and 6 U over four hours
            Origin = TempBasalOrigin.ExtendedBolus,
        };

        var asTemp = await _calculator.CalculateTotalAsync([Bolus(0, null, 240)], [temp], PumpSuspensions.None, at);
        var asBolus = await _calculator.CalculateTotalAsync([Bolus(6, BolusType.Square, 240)], null, PumpSuspensions.None, at);

        asTemp.Iob.Should().Be(asBolus.Iob).And.BeApproximately(1.927, 0.0005);
    }

    [Fact]
    public void With_no_insulin_action_time_it_is_unknown()
    {
        _calculator.FromBoluses([Bolus(6, BolusType.Square, 240)], Snapshot(dia: null), Start + 30 * Minute, Start + 30 * Minute)
            .Iob.Should().BeNull();
    }

    /// <summary>The carb delay also reads the activity at an earlier time, while the bolus had given less.</summary>
    [Fact]
    public void Nothing_given_after_the_time_asked_about_counts_at_it()
    {
        List<Bolus> boluses = [Bolus(6, BolusType.Square, 240)];
        var at = Start + 60 * Minute;

        var actual = _calculator.FromBoluses(boluses, Snapshot(), at, deliveredUntil: Start + 120 * Minute);
        var expected = _calculator.FromBoluses(boluses, Snapshot(), at, deliveredUntil: at);

        (actual.Iob, actual.Activity).Should().Be((expected.Iob, expected.Activity));
    }

    [Fact]
    public void A_dual_bolus_given_all_at_once_has_no_unknown_part()
    {
        var bolus = Bolus(6, BolusType.Dual, null, immediate: 6);

        _calculator.FromBoluses([bolus], Start + 30 * Minute).ExtendedBolusCountedWhole.Should().BeFalse();
    }

    [Fact]
    public void One_of_unknown_length_says_so_with_an_insulin_of_its_own_too()
    {
        var bolus = Bolus(6, BolusType.Square, null);
        bolus.InsulinContext = new TreatmentInsulinContext { Dia = 5, Peak = 75 };

        _calculator.FromBoluses([bolus], Start + 30 * Minute).ExtendedBolusCountedWhole.Should().BeTrue();
    }

    [Fact]
    public void With_no_insulin_action_time_a_series_is_known_again_eight_hours_after_its_end()
    {
        var end = Start + 60 * Minute;

        var ticks = Series(
            [Bolus(6, BolusType.Square, 60)], end + 475 * Minute, end + 485 * Minute, end + 485 * Minute, dia: null);

        ticks[0].Iob.Should().BeNull();
        ticks[^1].Iob.Should().Be(0);
    }

    /// <summary>Carbs that still absorb read the activity at a time to come.</summary>
    [Fact]
    public void The_carb_delay_leaves_out_what_a_running_bolus_is_still_to_give()
    {
        var cob = new CobCalculator(
            _calculator, Mock.Of<ISensitivityResolver>(), Mock.Of<ICarbRatioResolver>(), Mock.Of<ITherapySettingsResolver>(),
            Mock.Of<IApsSnapshotRepository>());
        var time = Start + 120 * Minute;
        var carbs = new CarbIntake { Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start + 60 * Minute).UtcDateTime, Carbs = 90 };
        double? CobWith(Bolus bolus) => cob.FromCarbIntakes([carbs], [bolus], null, Snapshot(), (_, _) => 0, time)?.DecayedBy;

        CobWith(Bolus(60, BolusType.Square, 240)).Should().Be(CobWith(Bolus(30, BolusType.Square, 120)));
        CobWith(Bolus(60, BolusType.Square, 240)).Should().NotBe(CobWith(Bolus(0, null, null)));
    }

    private List<IobCobTick> Series(IEnumerable<Bolus> boluses, long from, long to, long now, double? dia = 3.0, ICobCalculator? cob = null) =>
        IobCobSeries.Build(
            _calculator, cob ?? new Mock<ICobCalculator>(MockBehavior.Strict).Object, boluses, [], null, PumpSuspensions.None,
            new TherapyTimeline([new TherapySegment(Start - 1440 * Minute, Start + 2880 * Minute, Snapshot(dia))]),
            new ScheduledBasal([], []), null, from, to, now, 5 * Minute);

    /// <summary>A normal bolus after it keeps its own window: neither hides the other.</summary>
    [Fact]
    public void Every_tick_of_a_series_agrees_with_the_total_at_that_time()
    {
        var later = Bolus(2, null, null);
        later.Timestamp = later.Timestamp.AddMinutes(60);
        List<Bolus> boluses = [later, Bolus(6, BolusType.Square, 480)];
        var end = Start + 780 * Minute;

        var ticks = Series(boluses, Start - 10 * Minute, end, end);

        ticks.Should().OnlyContain(t => t.Iob == _calculator.FromBoluses(boluses, t.Mills).Iob);
        ticks.Single(t => t.Mills == Start + 480 * Minute).Iob.Should().BeGreaterThan(0.9, "it ended just now, 8 hours after its start");
        ticks[^1].Iob.Should().Be(0);
    }

    /// <summary>Also past the point where the sum has none of it left, as the total does.</summary>
    [Theory]
    [InlineData(BolusType.Dual, 240d)]
    [InlineData(BolusType.Dual, null)]
    [InlineData(BolusType.Square, null)]
    public void Every_tick_that_can_hold_an_extended_bolus_of_unknown_shape_says_so(BolusType type, double? minutes)
    {
        List<Bolus> boluses = [Bolus(6, type, minutes)];
        var end = Start + 910 * Minute;

        var ticks = Series(boluses, Start - 10 * Minute, end, end);

        ticks.Should().OnlyContain(t =>
            t.ExtendedBolusCountedWhole == _calculator.FromBoluses(boluses, t.Mills).ExtendedBolusCountedWhole);
        ticks[0].ExtendedBolusCountedWhole.Should().BeFalse("it is before the bolus");
        ticks[2].ExtendedBolusCountedWhole.Should().BeTrue();
        ticks[^1].ExtendedBolusCountedWhole.Should().BeFalse();
        Series([Bolus(6, BolusType.Dual, 240, immediate: 2)], Start, end, end).Should().NotContain(t => t.ExtendedBolusCountedWhole);
    }

    [Fact]
    public void A_series_past_the_present_counts_no_insulin_that_is_still_to_be_given()
    {
        var now = Start + 120 * Minute;

        var ticks = Series([Bolus(6, BolusType.Square, 240)], now, now + 60 * Minute, now);

        ticks[0].Iob.Should().BeApproximately(1.927, 0.0005);
        ticks[^1].Iob.Should().BeApproximately(0.669, 0.0005);
    }

    [Fact]
    public void An_extended_bolus_does_not_keep_an_earlier_normal_one_in_the_window()
    {
        // With no action time a bolus makes every tick it can reach, 8 hours, unknown.
        var own = Bolus(6, BolusType.Square, 720);
        own.InsulinContext = new TreatmentInsulinContext { PatientInsulinId = Guid.Empty, InsulinName = "x", Dia = 5, Peak = 75 };
        var end = Start + 600 * Minute;

        var ticks = Series([own, Bolus(1, null, null)], end, end, end, dia: null);

        ticks.Single().Iob.Should().BeGreaterThan(0);
    }

    [Fact]
    public void Two_extended_boluses_of_unknown_shape_still_say_so() =>
        _calculator.FromBoluses([Bolus(6, BolusType.Square, null), Bolus(2, BolusType.Dual, null)], Start + 30 * Minute)
            .ExtendedBolusCountedWhole.Should().BeTrue();

    [Fact]
    public void The_immediate_part_counts_from_the_tick_it_is_given_at() =>
        Series([Bolus(6, BolusType.Dual, 240, immediate: 2)], Start, Start + 60 * Minute, Start + 60 * Minute)[0].Iob.Should().Be(2);

    [Fact]
    public void The_last_bolus_is_the_last_one_with_insulin_given_by_then()
    {
        Bolus At(double minutes, double units)
        {
            var bolus = Bolus(units, null, null);
            bolus.Timestamp = bolus.Timestamp.AddMinutes(minutes);
            return bolus;
        }
        var given = At(0, 4);

        var result = _calculator.FromBoluses([given, At(20, 0), At(40, 3)], Start + 30 * Minute);

        result.LastBolus.Should().BeSameAs(given);
        result.Iob.Should().Be(IobAt(given, 30));
    }
}
