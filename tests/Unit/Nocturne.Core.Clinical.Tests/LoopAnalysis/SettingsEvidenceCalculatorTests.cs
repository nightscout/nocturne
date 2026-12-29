using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class SettingsEvidenceCalculatorTests
{
    private static readonly TimeZoneInfo Sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;
    private const long Day = 24 * Hour;

    private static long Local(int y, int mo, int d, int h, int mi = 0) =>
        new DateTimeOffset(new DateTime(y, mo, d, h, mi, 0), Sydney.GetUtcOffset(new DateTime(y, mo, d, h, mi, 0)))
            .ToUnixTimeMilliseconds();

    // June in Sydney, UTC+10 with no DST.
    private static readonly long June = Local(2024, 6, 3, 0);

    private static SettingsEvidenceRange Calculate(
        DailyProfileInputs series, TherapyTimeline therapy, long from, long to,
        LoopAnalysisMaskSources? sources = null, LoopAnalysisMasks? masks = null, bool listEpisodes = true)
    {
        var inputs = new SettingsEvidenceInputs { Series = series, Sources = sources ?? new(), Therapy = therapy };
        var mask = LoopAnalysisMask.Build(masks ?? new LoopAnalysisMasks(), from, to, Sydney, inputs.Sources);
        return SettingsEvidenceCalculator.Calculate(inputs, mask, from, to, listEpisodes);
    }

    private static TherapyTimeline Therapy(long from, long to, double? isf = 40, double? carbRatio = 10, double dia = 4) =>
        new([new TherapySegment(from, to, new TherapySnapshot(
            dia, 30, Sydney, null, 0,
            isf is { } sensitivity ? [new ScheduleEntry { TimeAsSeconds = 0, Value = sensitivity }] : null,
            carbRatio is { } ratio ? [new ScheduleEntry { TimeAsSeconds = 0, Value = ratio }] : null))]);

    #region Recovery from a simulated loop

    private const int SimulatedDays = 28;

    /// <summary>
    /// Four weeks of three meals a day, breakfast at 07:00 and dinner at 19:30 announced. On even days
    /// lunch at 12:00 is announced; on odd days a snack at 11:30 is eaten unannounced and corrected
    /// with a manual bolus at 15:30, which gives the midday block its ISF.
    /// </summary>
    private static LoopSimulation DayPlan(bool corrections = true)
    {
        var meals = new List<SimulatedMeal>();
        var boluses = new List<(long, double)>();
        for (var d = -1; d <= SimulatedDays; d++)
        {
            var day = June + d * Day;
            meals.Add(new(day + 7 * Hour, 40 + (d + 3) % 3 * 10));
            meals.Add(new(day + 19 * Hour + 30 * Minute, 50 + (d + 4) % 4 * 5));
            if ((d + 2) % 2 == 0)
                meals.Add(new(day + 12 * Hour, 45));
            else
            {
                meals.Add(new(day + 11 * Hour + 30 * Minute, 40, Announced: false));
                if (corrections)
                    boluses.Add((day + 15 * Hour + 30 * Minute, 3));
            }
        }
        return new LoopSimulation { Zone = Sydney, Meals = meals, Corrections = boluses };
    }

    /// <summary>
    /// Five weeks on a three-night cycle, so the overnight block has its own basal need, ISF and
    /// carb ratio: fasting nights, with breakfast at 10:00, give 02:00-08:00 its basal; on the next
    /// night a 02:15 meal gives a carb ratio; on the third an unannounced snack at 22:00 is corrected
    /// at 02:00. Dinner is at 19:00 throughout.
    /// </summary>
    private static LoopSimulation NightPlan(bool corrections = true)
    {
        var meals = new List<SimulatedMeal>();
        var boluses = new List<(long, double)>();
        for (var d = -1; d <= NightDays; d++)
        {
            var day = June + d * Day;
            meals.Add(new(day - 5 * Hour, 50 + (d + 4) % 4 * 5));
            switch ((d + 3) % 3)
            {
                case 0:
                    meals.Add(new(day + 10 * Hour, 40));
                    break;
                case 1:
                    meals.Add(new(day + 2 * Hour + 15 * Minute, 30 + (d + 3) % 3 * 10));
                    meals.Add(new(day + 7 * Hour, 40));
                    break;
                default:
                    if (corrections)
                    {
                        meals.Add(new(day - 2 * Hour, 40, Announced: false));
                        boluses.Add((day + 2 * Hour, 3));
                    }
                    meals.Add(new(day + 7 * Hour, 40));
                    break;
            }
        }
        return new LoopSimulation { Zone = Sydney, Meals = meals, Corrections = boluses };
    }

    private const int NightDays = 36;

    private static SettingsEvidenceRange Recover(LoopSimulation plan, int days = SimulatedDays)
    {
        var (from, to) = (June, June + days * Day);
        var sim = plan.Run(from - Day, to + Day);
        return Calculate(
            new DailyProfileInputs
            {
                Zone = sim.Zone,
                Glucose = sim.Glucose,
                Insulin = new NetInsulinAboveSchedule(sim.Delivered, sim.Schedule(from - 2 * Day, to + 2 * Day), sim.Doses),
                Carbs = sim.Carbs,
                IobCob = sim.IobCob,
                TargetAt = _ => sim.TargetRange,
            },
            sim.Therapy(from - 2 * Day, to + 2 * Day),
            from,
            to);
    }

    private static BasalEvidenceBlock BasalBlock(SettingsEvidenceRange range, int startHour) =>
        range.Basal.Single(b => b.StartHour == startHour);

    private static IsfEvidenceBlock Isf(SettingsEvidenceRange range, SettingsEvidenceBlock block) =>
        range.Isf.Single(b => b.Block == block);

    private static CarbRatioEvidenceBlock CarbRatio(SettingsEvidenceRange range, SettingsEvidenceBlock block) =>
        range.CarbRatio.Single(b => b.Block == block);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProfileWrongInAllThreeSettings_IsSeenThrough_ByATempLooperAndAnSmbLooper(bool smb)
    {
        var range = Recover(DayPlan() with
        {
            TrueBasal = _ => 1.2,
            TrueIsf = 40,
            TrueCr = 8,
            ProfileBasal = 1.0,
            ProfileIsf = 50,
            ProfileCr = 10,
            Smb = smb,
        });

        foreach (var hour in new[] { 2, 4 })
        {
            var basal = BasalBlock(range, hour);
            basal.Profile.Should().Be(1.0);
            basal.Observed.Should().BeApproximately(1.2, 0.05, $"the true basal is 1.2 U/h at {hour:00}:00");
            basal.MeanNetLoopCorrection.Should().BeApproximately(0.2, 0.05,
                "the loop tops a short schedule up, by temp basal or by automatic bolus");
            basal.Consistency.Should().Be(1);
        }

        var isf = Isf(range, SettingsEvidenceBlock.Midday);
        isf.Profile.Should().Be(50);
        isf.Observed.Should().BeApproximately(40, 2);
        isf.BasalDependent.Should().BeTrue("the midday window borrows the overnight blocks' basal ratio");

        foreach (var block in new[] { SettingsEvidenceBlock.Morning, SettingsEvidenceBlock.Midday, SettingsEvidenceBlock.Evening })
        {
            var cr = CarbRatio(range, block);
            cr.Profile.Should().Be(10);
            cr.Observed.Should().BeApproximately(8, 0.5, $"the true carb ratio is 8 g/U at {block}");
        }
    }

    [Fact]
    public void ABlockWithNoObservedIsf_ConvertsAtTheProfileIsfScaledByTheObservedToProfileRatio()
    {
        var range = Recover(
            NightPlan(corrections: true) with { TrueIsf = 40, TrueCr = 8, ProfileIsf = 80, ProfileCr = 14 },
            NightDays);

        var borrowed = range.CarbRatio.SelectMany(b => b.Episodes).Where(e => e.IsfDependent).ToList();

        borrowed.Should().NotBeEmpty();
        borrowed.Should().OnlyContain(e => Math.Abs(e.Isf - 40) < 4);
    }

    [Fact]
    public void AWrongProfileIsf_DoesNotPassIntoTheCarbRatio_WhereTheBlockObservesItsOwn()
    {
        SettingsEvidenceRange Run(bool corrections) => Recover(
            NightPlan(corrections) with { TrueIsf = 40, TrueCr = 8, ProfileIsf = 80, ProfileCr = 14 },
            NightDays);

        var observed = Run(corrections: true);
        var isf = Isf(observed, SettingsEvidenceBlock.Overnight);
        isf.Observed.Should().BeApproximately(40, 3);
        SettingsEvidenceCalculator.Lendable(isf).Should().BeTrue();
        var overnight = CarbRatio(observed, SettingsEvidenceBlock.Overnight);
        overnight.IsfDependent.Should().BeFalse();
        overnight.BasalDependent.Should().BeFalse("02:00 to 06:15 lies in blocks whose own basal need is observed");
        overnight.Observed.Should().BeApproximately(8, 0.5);

        var inherited = CarbRatio(Run(corrections: false), SettingsEvidenceBlock.Overnight);
        inherited.IsfDependent.Should().BeTrue();
        inherited.Confidence.Should().NotBe(SettingsEvidenceConfidence.High,
            "its glucose term and its basal excess, each under the material share, together move it past it");
        inherited.Episodes.Should().OnlyContain(e => e.Isf == 80);
        Math.Abs(inherited.Observed!.Value - 8).Should().BeGreaterThan(Math.Abs(overnight.Observed!.Value - 8) + 0.2,
            "converting the meals' glucose change at the profile's ISF of 80 carries its error into the ratio");
    }

    [Fact]
    public void ABasalNeedThatVariesThroughTheDay_FlagsTheFiguresThatBorrowItsMean()
    {
        // The night needs 1.25 U/h and the day 1.0, as the profile has it; only the night is fasting,
        // so the daytime windows borrow the night's ratio and overstate the basal need under them.
        var range = Recover(DayPlan() with { TrueBasal = h => h < 6 ? 1.25 : 1.0 });

        BasalBlock(range, 2).Observed.Should().BeApproximately(1.25, 0.05);
        foreach (var figure in new InsulinActedFigure[]
                 {
                     CarbRatio(range, SettingsEvidenceBlock.Morning),
                     CarbRatio(range, SettingsEvidenceBlock.Midday),
                     CarbRatio(range, SettingsEvidenceBlock.Evening),
                 })
        {
            figure.BasalDependent.Should().BeTrue();
            figure.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.BasalDependent);
            figure.Confidence.Should().NotBe(SettingsEvidenceConfidence.High);
            figure.Observed.Should().BeGreaterThan(11, "the night's higher need, lent to the day, is taken off the meal's insulin");
        }
    }

    [Fact]
    public void ABasalBlockStillSettlingFromDinner_IsSuppressedForItsTrend()
    {
        var range = Recover(DayPlan() with { TrueIsf = 40, TrueCr = 8, ProfileIsf = 80, ProfileCr = 14 });

        var block = BasalBlock(range, 2);
        block.UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.SteepTrend);
        block.Observed.Should().BeNull();
        block.GlucoseTrend!.Mean.Should().BeLessThan(-ObservedBasalNeed.MaxTrendMgdlPerHour);
        block.MeanNetLoopCorrection.Should().NotBeNull("the block's correction and trend are reported even when its need is not");
    }

    [Fact]
    public void AProfileThatIsRight_ReadsModerate_WithOnlyTheBorrowedBasalAgainstIt()
    {
        var range = Recover(DayPlan());

        foreach (var block in new[] { SettingsEvidenceBlock.Morning, SettingsEvidenceBlock.Midday, SettingsEvidenceBlock.Evening })
        {
            var cr = CarbRatio(range, block);
            cr.Observed.Should().BeApproximately(10, 0.3);
            cr.Confidence.Should().Be(SettingsEvidenceConfidence.Moderate, $"{block}: {string.Join(",", cr.ConfidenceReasons)}");
            cr.ConfidenceReasons.Should().Equal(SettingsEvidenceConfidenceReason.BasalDependent);
        }
    }

    public static TheoryData<string> Departures =>
        ["noise", "longModelDia", "shortModelDia", "bodyActsLonger", "slowAbsorption", "nightNeedsMore", "nightNeedsLess", "dayNeedsMore",
         "profileBasalHigh", "profileBasalLow", "profileIsfHigh", "profileIsfLow", "profileCrHigh", "profileCrLow",
         "profileAllLowLongModelDia"];

    /// <summary>
    /// A body that departs from what the calculator assumes, with the profile right by day: CGM
    /// noise of ±8 mg/dL, an IOB curve half as long again or half as long as the body's insulin acts,
    /// meals that absorb over five hours, past the four-hour window, and a night that needs 1.25 or
    /// 0.7 U/h against a schedule of 1.0, which the day's windows borrow. Or a profile 20% to 25% off
    /// the body in one setting, or in all three with that longer IOB curve. Each figure must stay within
    /// an honest tolerance of the truth. One more than 15% off towards more insulin (a basal above the
    /// truth, an ISF or carb ratio below it) must be Low; one that far off the other way must not be High.
    /// </summary>
    [Theory]
    [MemberData(nameof(Departures))]
    public void ABodyThatDepartsFromTheModel_IsReadWithinTolerance_OrWithLowerConfidence(string departure)
    {
        var plan = DayPlan() with { TrueIsf = 50, TrueCr = 10, ProfileIsf = 50, ProfileCr = 10 };
        plan = departure switch
        {
            "noise" => plan with { NoiseMgdl = 8 },
            "longModelDia" => plan with { ModelDiaSteps = 72, ModelPeakSteps = 18 },
            "shortModelDia" => plan with { ModelDiaSteps = 24, ModelPeakSteps = 10 },
            "bodyActsLonger" => plan with { BodyDiaSteps = 72, BodyPeakSteps = 18 },
            "slowAbsorption" => plan with { AbsorptionSteps = 60 },
            "nightNeedsMore" => plan with { TrueBasal = h => h < 6 ? 1.25 : 1.0 },
            "nightNeedsLess" => plan with { TrueBasal = h => h < 6 ? 0.7 : 1.0 },
            "dayNeedsMore" => plan with { TrueBasal = h => h < 6 ? 1.0 : 1.25 },
            "profileBasalHigh" => plan with { TrueBasal = _ => 0.8 },
            "profileBasalLow" => plan with { TrueBasal = _ => 1.25 },
            "profileIsfHigh" => plan with { TrueIsf = 40 },
            "profileIsfLow" => plan with { TrueIsf = 62.5 },
            "profileCrHigh" => plan with { TrueCr = 8 },
            "profileCrLow" => plan with { TrueCr = 12.5 },
            "profileAllLowLongModelDia" => plan with { TrueBasal = _ => 1.25, TrueIsf = 62.5, TrueCr = 12.5, ModelDiaSteps = 72, ModelPeakSteps = 18 },
            _ => throw new ArgumentOutOfRangeException(nameof(departure)),
        };

        var range = Recover(plan);

        var figures = range.Basal.Select(b => (Figure: (SettingsEvidenceFigure)b, Truth: plan.TrueBasal(b.StartHour), HigherMeansMore: true))
            .Concat(range.Isf.Select(b => (Figure: (SettingsEvidenceFigure)b, Truth: plan.TrueIsf, HigherMeansMore: false)))
            .Concat(range.CarbRatio.Select(b => (Figure: (SettingsEvidenceFigure)b, Truth: plan.TrueCr, HigherMeansMore: false)))
            .Where(f => f.Figure.Observed is not null)
            .ToList();
        figures.Should().NotBeEmpty();
        foreach (var (figure, truth, higherMeansMore) in figures)
        {
            var observed = figure.Observed!.Value;
            var error = Math.Abs(observed - truth) / truth;
            var because = $"{departure}: {figure.GetType().Name} read {observed} against {truth}, {error:P0} off, {figure.Confidence} [{string.Join(",", figure.ConfidenceReasons)}]";
            error.Should().BeLessThan(Tolerance[departure], because);
            if (error <= 0.15)
                continue;
            if (higherMeansMore ? observed > truth : observed < truth)
                figure.Confidence.Should().Be(SettingsEvidenceConfidence.Low, because);
            else
                figure.Confidence.Should().NotBe(SettingsEvidenceConfidence.High, because);
        }
    }

    private static readonly Dictionary<string, double> Tolerance = new()
    {
        ["noise"] = 0.05,
        ["longModelDia"] = 0.25,
        ["shortModelDia"] = 0.2,
        ["slowAbsorption"] = 0.3,
        ["nightNeedsMore"] = 0.35,
        ["nightNeedsLess"] = 0.3,
        ["bodyActsLonger"] = 0.2,
        ["dayNeedsMore"] = 0.3,
        ["profileBasalHigh"] = 0.05,
        ["profileBasalLow"] = 0.05,
        ["profileIsfHigh"] = 0.05,
        ["profileIsfLow"] = 0.05,
        ["profileCrHigh"] = 0.05,
        ["profileCrLow"] = 0.05,
        ["profileAllLowLongModelDia"] = 0.35,
    };

    #endregion

    #region Directed scenarios

    /// <summary>
    /// A week of flat data: glucose at 120, the schedule and the loop at 1 U/h, IOB from the doses on
    /// a straight four-hour decline, and a target of 80 to 140. Each test bends one part of it.
    /// </summary>
    private sealed class Week
    {
        public long From { get; init; } = June;
        public int Days { get; init; } = 7;
        public long To => From + Days * Day;
        public Func<long, double> Glucose { get; set; } = _ => 120;
        public Func<long, bool> Reading { get; set; } = _ => true;
        public Func<long, SensorRangeSide?> Side { get; set; } = _ => null;
        public Func<long, double?> Iob { get; set; } = _ => null;
        public Func<long, double> Cob { get; set; } = _ => 0;
        public Func<long, bool> Tick { get; set; } = _ => true;
        public Func<long, IobCobSource> IobSource { get; set; } = _ => IobCobSource.Device;
        public Func<long, (double Rate, BasalDeliveryOrigin Origin)?> Basal { get; set; } = _ => (1, BasalDeliveryOrigin.Algorithm);
        public Func<long, (double Low, double High)?> Target { get; set; } = _ => (80, 140);
        public List<CarbEvent> Carbs { get; } = [];
        public List<InsulinDose> Doses { get; } = [];
        public LoopAnalysisMaskSources Sources { get; set; } = new();
        public LoopAnalysisMasks Masks { get; set; } = new();
        public double? Isf { get; init; } = 40;
        public double Dia { get; init; } = 4;
        public double? CarbRatio { get; init; } = 10;
        public double Scheduled { get; init; } = 1;
        public Func<long, double>? ScheduledAt { get; init; }

        public long At(int day, int hour, int minute = 0) => From + day * Day + hour * Hour + minute * Minute;

        public TherapyTimeline Timeline() => Therapy(From - Day, To + Day, isf: Isf, carbRatio: CarbRatio, dia: Dia);

        public SettingsEvidenceRange Run(bool listEpisodes = true) =>
            Calculate(Series(), Timeline(), From, To, Sources, Masks, listEpisodes);

        /// <summary>
        /// IOB calculated from <paramref name="temps"/> and the doses as the Settings evidence load
        /// calculates it (<see cref="IobCobSeries"/>), with the basal delivered as the temps set it and
        /// the schedule elsewhere.
        /// </summary>
        public Week WithCalculatedIob(IReadOnlyList<TempBasal> temps)
        {
            var (start, end) = (From - Day, To + Day);
            List<Bolus> boluses = [.. Doses.Select(d => new Bolus
            {
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(d.Mills).UtcDateTime,
                Insulin = d.Units,
                Kind = d.Automatic ? BolusKind.Algorithm : BolusKind.Manual,
            })];
            var calculator = new IobCalculator(
                Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), Mock.Of<IBasalSegmentService>(),
                Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(), MockStateSpans.Empty().Object);
            var iob = IobCobSeries.Build(
                    calculator, Mock.Of<ICobCalculator>(), boluses, [], temps, PumpSuspensions.None, Timeline(),
                    new ScheduledBasal(MockBasalSegments.Over(From - Day, To + Day, [new ScheduleEntry { TimeAsSeconds = 0, Value = 1 }], timeZoneId: Sydney.Id), []),
                    null,
                    start, end, end, 5 * Minute)
                .ToDictionary(t => t.Mills, t => t.Iob);
            Iob = t => iob[t];
            IobSource = _ => IobCobSource.Calculated;
            Basal = t => (temps.FirstOrDefault(tb => tb.StartMills <= t && t < tb.EndMills)?.Rate ?? 1, BasalDeliveryOrigin.Algorithm);
            return this;
        }

        public DailyProfileInputs Series()
        {
            var (start, end) = (From - Day, To + Day);
            var glucose = new List<GlucoseSample>();
            var ticks = new List<IobCobTick>();
            var delivered = new List<DeliveredBasalSegment>();
            for (var t = start; t < end; t += 5 * Minute)
            {
                if (Reading(t))
                    glucose.Add(new GlucoseSample(t, Glucose(t), Side(t)));
                if (Tick(t))
                    ticks.Add(new IobCobTick(t, Iob(t) ?? DoseIob(t), IobSource(t), Cob(t), IobCobSource.Device));
                if (Basal(t) is { } basal)
                    delivered.Add(new DeliveredBasalSegment(t, t + 5 * Minute, basal.Rate, basal.Origin));
            }
            return new DailyProfileInputs
            {
                Zone = Sydney,
                Glucose = glucose,
                Insulin = new NetInsulinAboveSchedule(delivered, Schedule(start, end), Doses),
                Carbs = Carbs,
                IobCob = ticks,
                CalculatedIobCobTime = IntervalSet.Of(start, end),
                TargetAt = Target,
            };
        }

        private List<RateSegment> Schedule(long start, long end) => ScheduledAt is not { } at
            ? [new RateSegment(start, end, Scheduled)]
            : [.. Enumerable.Range(0, (int)((end - start) / Hour)).Select(h => new RateSegment(start + h * Hour, start + (h + 1) * Hour, at(start + h * Hour)))];

        private double DoseIob(long t) =>
            Doses.Where(d => d.Mills <= t).Sum(d => d.Units * Math.Max(0, 1 - (t - d.Mills) / (4.0 * Hour)));
    }

    /// <summary>
    /// A correction of 2 U at 14:00 every day: glucose at 200 for the hour before, falling evenly to
    /// 120 by 18:00. An ISF of 40.
    /// </summary>
    private static Week Corrections(int days = 7)
    {
        var week = new Week { Days = Math.Max(7, days) };
        var bolus = Enumerable.Range(0, days).Select(d => week.At(d, 14)).ToList();
        week.Doses.AddRange(bolus.Select(b => new InsulinDose(b, 2, Automatic: false)));
        week.Glucose = t =>
        {
            foreach (var b in bolus)
            {
                if (t >= b - Hour && t < b)
                    return 200;
                if (t >= b && t < b + 4 * Hour)
                    return 200 - 80.0 * (t - b) / (4 * Hour);
            }
            return 120;
        };
        return week;
    }

    /// <summary>40 g at 08:00 every day, bolused 4 U, glucose flat throughout: a carb ratio of 10.</summary>
    private static Week Meals(int days = 7, double? carbRatio = 10)
    {
        var week = new Week { Days = Math.Max(7, days), CarbRatio = carbRatio };
        for (var d = 0; d < days; d++)
        {
            week.Carbs.Add(new CarbEvent(week.At(d, 8), 40));
            week.Doses.Add(new InsulinDose(week.At(d, 8), 4, Automatic: false));
        }
        return week;
    }

    private static int Rejected(SettingsEvidenceFigure figure, SettingsEvidenceRule rule) =>
        figure.Rejections.Single(r => r.Rule == rule).Count;

    private static MillsInterval[] Span(long start, long end) => [new(start, end)];

    private static readonly List<DayOfWeek> AllButThursday = [.. Enum.GetValues<DayOfWeek>().Where(d => d != DayOfWeek.Thursday)];

    [Fact]
    public void AFlatWeek_ReadsTheScheduleAsTheNeed_AndListsEveryRule()
    {
        var range = new Week().Run();

        range.Basal.Should().HaveCount(12);
        var block = BasalBlock(range, 2);
        block.N.Should().Be(7);
        block.Observed.Should().Be(1);
        block.Profile.Should().Be(1);
        block.MeanNetLoopCorrection.Should().Be(0);
        block.Consistency.Should().Be(1, "a correction of zero agrees with either sign");
        block.Confidence.Should().Be(SettingsEvidenceConfidence.Low);
        block.IsfDependent.Should().BeTrue();
        block.ConfidenceReasons.Should().Equal(
            SettingsEvidenceConfidenceReason.FewEpisodes,
            SettingsEvidenceConfidenceReason.FastingUnverifiable);
        block.Rejections.Select(r => r.Rule).Should().HaveCount(18).And.OnlyHaveUniqueItems();
        block.Rejections.Should().OnlyContain(r => r.Count == 0);
        var day = block.Days.First();
        day.Date.Should().Be("2024-06-03");
        day.Time.Should().Be("02:00");
        day.Hours.Should().Be(2);
    }

    public static TheoryData<SettingsEvidenceRule> BasalRules =>
    [
        SettingsEvidenceRule.OpenLoop, SettingsEvidenceRule.Override, SettingsEvidenceRule.TemporaryTarget,
        SettingsEvidenceRule.Exercise, SettingsEvidenceRule.Illness, SettingsEvidenceRule.CarbsBefore, SettingsEvidenceRule.RiseBefore,
        SettingsEvidenceRule.ManualBolus, SettingsEvidenceRule.CarbsOnBoard, SettingsEvidenceRule.Filtered,
        SettingsEvidenceRule.ManualDelivery, SettingsEvidenceRule.InferredDelivery, SettingsEvidenceRule.InsulinUncovered,
        SettingsEvidenceRule.IobUnknown, SettingsEvidenceRule.IobSourceChanged, SettingsEvidenceRule.MissingGlucose,
        SettingsEvidenceRule.PastSensorRange,
    ];

    [Theory]
    [MemberData(nameof(BasalRules))]
    public void EachBasalRule_RejectsTheBlockItFails_AndIsCounted(SettingsEvidenceRule rule)
    {
        var week = new Week();
        var (start, end) = (week.At(3, 2), week.At(3, 4));
        var inside = start + 30 * Minute;
        switch (rule)
        {
            case SettingsEvidenceRule.OpenLoop: week.Sources = new() { OpenLoop = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.Override: week.Sources = new() { Overrides = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.TemporaryTarget: week.Sources = new() { TemporaryTargets = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.Exercise: week.Sources = new() { Exercise = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.Illness: week.Sources = new() { Illness = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.CarbsBefore: week.Carbs.Add(new CarbEvent(start - 3 * Hour - 50 * Minute, 20)); break;
            case SettingsEvidenceRule.RiseBefore: week.Glucose = t => t >= start - Hour && t < start - 15 * Minute ? 120 + 80.0 * (t - start + Hour) / (45 * Minute) : t >= start - 15 * Minute && t < start + 30 * Minute ? 200 : 120; break;
            case SettingsEvidenceRule.ManualBolus: week.Doses.Add(new InsulinDose(start - 3 * Hour - 50 * Minute, 1, Automatic: false)); break;
            case SettingsEvidenceRule.CarbsOnBoard: week.Cob = t => t >= inside && t < inside + Hour ? 1 : 0; break;
            case SettingsEvidenceRule.Filtered: week.Masks = new() { Days = AllButThursday }; break;
            case SettingsEvidenceRule.ManualDelivery: week.Basal = t => (1.5, t >= inside && t < inside + Hour ? BasalDeliveryOrigin.Manual : BasalDeliveryOrigin.Algorithm); break;
            case SettingsEvidenceRule.InferredDelivery: week.Basal = t => t >= inside && t < inside + Hour ? (1.5, BasalDeliveryOrigin.Inferred) : (1, BasalDeliveryOrigin.Algorithm); break;
            case SettingsEvidenceRule.InsulinUncovered: week.Basal = t => t >= inside && t < inside + Hour ? null : (1, BasalDeliveryOrigin.Algorithm); break;
            case SettingsEvidenceRule.IobUnknown: week.Tick = t => t < start - 10 * Minute || t > start; break;
            case SettingsEvidenceRule.IobSourceChanged: week.IobSource = t => t == start ? IobCobSource.Calculated : IobCobSource.Device; break;
            case SettingsEvidenceRule.MissingGlucose: week.Reading = t => Math.Abs(t - end) > 5 * Minute; break;
            case SettingsEvidenceRule.PastSensorRange: week.Side = t => t == end ? SensorRangeSide.Above : null; break;
        }

        var block = BasalBlock(week.Run(), 2);

        Rejected(block, rule).Should().Be(1, "June 6th is a Thursday");
        block.N.Should().Be(6);
        block.Rejections.Sum(r => r.Count).Should().Be(1);
        block.Days.Select(d => d.Date).Should().NotContain("2024-06-06");
    }

    [Fact]
    public void AnExtendedBolusDeliveredAsATempBasal_KeepsTheBlockAfterItFromBeingFasting()
    {
        var week = new Week();
        var before = week.At(3, 2) - 3 * Hour - 50 * Minute;
        week.Basal = t => t >= before && t < before + 30 * Minute ? (2, BasalDeliveryOrigin.ExtendedBolus) : (1.5, BasalDeliveryOrigin.Algorithm);

        var block = BasalBlock(week.Run(), 2);

        Rejected(block, SettingsEvidenceRule.ManualBolus).Should().Be(1);
        block.N.Should().Be(6);
    }

    [Fact]
    public void TheCarbsAndBolusLookback_ReachFourAndFiveHoursBeforeTheBlock_NotTheDia()
    {
        var week = new Week();
        var block = week.At(3, 2);
        week.Carbs.Add(new CarbEvent(block - 4 * Hour - Minute, 20));
        week.Doses.Add(new InsulinDose(block - 5 * Hour - Minute, 1, Automatic: false));

        var range = week.Run();

        Rejected(BasalBlock(range, 2), SettingsEvidenceRule.CarbsBefore).Should().Be(0);
        Rejected(BasalBlock(range, 2), SettingsEvidenceRule.ManualBolus).Should().Be(0);
        Rejected(BasalBlock(range, 0), SettingsEvidenceRule.CarbsBefore).Should().Be(1);
        Rejected(BasalBlock(range, 0), SettingsEvidenceRule.ManualBolus).Should().Be(0, "the carbs before it are counted first");
    }

    [Fact]
    public void AnEveningBolus_DoesNotRejectTheNightsBlocks_UnderALongDia()
    {
        var week = new Week();
        week.Doses.Add(new InsulinDose(week.At(2, 20), 1, Automatic: false));

        var range = week.Run();

        Rejected(BasalBlock(range, 0), SettingsEvidenceRule.ManualBolus).Should().Be(1, "20:00 is within five hours of 00:00");
        Rejected(BasalBlock(range, 2), SettingsEvidenceRule.ManualBolus).Should().Be(0, "a ten-hour DIA would reach it; the lookback does not");
    }

    [Fact]
    public void FewerFastingDaysThanTheMinimum_LeaveTheNeedUnavailable_ButReportTheDays()
    {
        var block = BasalBlock(new Week { Days = ObservedBasalNeed.MinimumDays - 1 }.Run(), 2);

        block.UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.TooFew);
        block.Observed.Should().BeNull();
        block.Spread.Should().BeNull();
        block.Confidence.Should().BeNull();
        block.N.Should().Be(ObservedBasalNeed.MinimumDays - 1);
        block.Days.Should().HaveCount(ObservedBasalNeed.MinimumDays - 1);
    }

    [Fact]
    public void ASteepTrend_SuppressesTheNeed()
    {
        var week = new Week();
        week.Glucose = t =>
        {
            var hour = LocalSlotBinning.LocalTime(t, Sydney).TimeOfDay.TotalHours;
            return hour is >= 2 and <= 4 ? 120 + 15 * (hour - 2) : 120;
        };

        var block = BasalBlock(week.Run(), 2);

        block.GlucoseTrend!.P50.Should().Be(15);
        block.UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.SteepTrend);
        block.Observed.Should().BeNull();
    }

    [Fact]
    public void ACorrectionThatChangesSignFromDayToDay_IsInconsistent()
    {
        var week = new Week();
        week.Basal = t => (LocalSlotBinning.LocalDay(t, Sydney).Day % 2 == 0 ? 1.3 : 0.7, BasalDeliveryOrigin.Algorithm);

        var block = BasalBlock(week.Run(), 2);

        block.Consistency.Should().BeApproximately(4.0 / 7, 0.001);
        block.UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.Inconsistent);
        block.MeanNetLoopCorrection.Should().BeApproximately(-0.3 / 7, 0.001, "four of the seven days are odd");
    }

    [Fact]
    public void InsulinCarriedIntoAFastingBlock_CountsAsActingInIt()
    {
        var week = new Week();
        // IOB falls from 0.6 U to 0.2 U across 02:00-04:00 every day, with glucose flat: 0.2 U/h of
        // earlier insulin met the block's need, on top of the schedule.
        week.Iob = t =>
        {
            var hour = LocalSlotBinning.LocalTime(t, Sydney).TimeOfDay.TotalHours;
            return hour is >= 1 and <= 5 ? 0.6 - 0.2 * (hour - 2) : 0;
        };

        var block = BasalBlock(week.Run(), 2);

        block.Days.Should().OnlyContain(d => d.CarriedInsulin == 0.2);
        block.Observed.Should().BeApproximately(1.2, 0.001);
        block.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.CarriedInsulinMaterial,
            "0.2 of a 1.2 U/h need is the IOB curve's to give");
    }

    [Fact]
    public void ACorrection_ReadsItsDropOverTheInsulinThatActed()
    {
        var range = Corrections().Run();

        var midday = Isf(range, SettingsEvidenceBlock.Midday);
        (midday.StartHour, midday.EndHour).Should().Be((11, 17));
        range.CarbRatio.Select(b => (b.StartHour, b.EndHour)).Should().Equal((0, 6), (6, 11), (11, 17), (17, 24));
        foreach (var hour in Enumerable.Range(0, 24))
        {
            var (start, end) = SettingsEvidenceCalculator.HoursOf(SettingsEvidenceCalculator.BlockOf(hour));
            hour.Should().BeInRange(start, end - 1);
        }
        midday.N.Should().Be(7);
        midday.Observed.Should().Be(40);
        midday.Profile.Should().Be(40);
        midday.Confidence.Should().Be(SettingsEvidenceConfidence.Low);
        midday.ConfidenceReasons.Should().Equal(SettingsEvidenceConfidenceReason.FewEpisodes, SettingsEvidenceConfidenceReason.BasalDependent);
        midday.BasalDependent.Should().BeTrue();
        var episode = midday.Episodes.First();
        episode.Time.Should().Be("14:00");
        episode.Units.Should().Be(2);
        episode.Drop.Should().Be(80);
        episode.IobAtStart.Should().Be(2, "the tick at the bolus holds it");
        episode.InsulinActed.Should().Be(2);
        (episode.End - episode.At).Should().Be(TimeSpan.FromHours(4));
        Isf(range, SettingsEvidenceBlock.Morning).UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.NoCandidates);
    }

    [Fact]
    public void ACorrectionsDrop_IsTheSameOnTheEventsPage_OverTheSameWindow()
    {
        var week = Corrections();
        var isf = Isf(week.Run(), SettingsEvidenceBlock.Midday).Episodes;
        var definition = new EventResponseDefinition
        {
            Cohorts = [new EventCohortDefinition { Cohort = 1, Anchor = EventAnchorKind.CorrectionBolus }],
            MinutesAfter = (int)(ObservedIsf.WindowMs / Minute),
        };

        var events = EventResponseCalculator.Calculate(
            new EventResponseInputs { Series = week.Series() },
            LoopAnalysisMask.Build(new LoopAnalysisMasks(), week.From, week.To, Sydney, new LoopAnalysisMaskSources()),
            week.From,
            week.To,
            definition).Events;

        isf.Should().HaveCount(7);
        events.Select(e => e.Metrics.Drop).Should().Equal(isf.Select(e => (double?)e.Drop));
        events.Should().OnlyContain(e => e.Metrics.Drop == 80 && e.Metrics.Nadir <= e.Metrics.StartGlucose - e.Metrics.Drop,
            "the lowest glucose takes in the reading the drop ends at");
    }

    [Fact]
    public void IobStillOnBoardAtTheWindowsEnd_IsTakenOffTheInsulinThatActed()
    {
        var week = Corrections();
        var bolus = week.At(2, 14);
        week.Iob = t => t >= bolus && t < bolus + 4 * Hour + 5 * Minute
            ? 2 - 1.5 * Math.Min(1, (t - bolus) / (4.0 * Hour))
            : null;

        var episode = Isf(week.Run(), SettingsEvidenceBlock.Midday).Episodes.Single(e => e.Date == "2024-06-05");

        episode.IobAtEnd.Should().Be(0.5);
        episode.NetInsulin.Should().Be(0, "the bolus is in the IOB at the window's start, not delivered after it");
        episode.InsulinActed.Should().Be(1.5);
        episode.Value.Should().BeApproximately(80 / 1.5, 0.001);
    }

    public static TheoryData<SettingsEvidenceRule> IsfRules =>
    [
        SettingsEvidenceRule.CarbsNear, SettingsEvidenceRule.NotIsolated, SettingsEvidenceRule.Override, SettingsEvidenceRule.TemporaryTarget,
        SettingsEvidenceRule.Exercise, SettingsEvidenceRule.Illness, SettingsEvidenceRule.Filtered,
        SettingsEvidenceRule.MissingGlucose, SettingsEvidenceRule.NoTarget, SettingsEvidenceRule.NotAboveTarget, SettingsEvidenceRule.StartUnstable,
        SettingsEvidenceRule.IobUnknown, SettingsEvidenceRule.IobAtBolus, SettingsEvidenceRule.IobSourceChanged,
        SettingsEvidenceRule.InsulinUncovered, SettingsEvidenceRule.WentLow, SettingsEvidenceRule.PastSensorRange, SettingsEvidenceRule.TooLittleInsulin,
    ];

    [Theory]
    [MemberData(nameof(IsfRules))]
    public void EachIsfRule_RejectsTheCorrectionItFails_AndIsCounted(SettingsEvidenceRule rule)
    {
        var week = Corrections();
        var bolus = week.At(3, 14);
        var end = bolus + 4 * Hour;
        var inside = bolus + Hour;
        var target = week.Target;
        switch (rule)
        {
            case SettingsEvidenceRule.CarbsNear: week.Carbs.Add(new CarbEvent(bolus + 2 * Hour, 15)); break;
            case SettingsEvidenceRule.NotIsolated: week.Doses.Add(new InsulinDose(bolus + 3 * Hour + 30 * Minute, 1, Automatic: false)); break;
            case SettingsEvidenceRule.Override: week.Sources = new() { Overrides = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.TemporaryTarget: week.Sources = new() { TemporaryTargets = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.Exercise: week.Sources = new() { Exercise = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.Illness: week.Sources = new() { Illness = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.Filtered: week.Masks = new() { Days = AllButThursday }; break;
            case SettingsEvidenceRule.MissingGlucose: week.Reading = t => Math.Abs(t - end) > 5 * Minute; break;
            case SettingsEvidenceRule.NoTarget: week.Target = t => t == bolus ? null : target(t); break;
            case SettingsEvidenceRule.NotAboveTarget: week.Target = t => t == bolus ? (80, 200) : target(t); break;
            case SettingsEvidenceRule.StartUnstable: { var glucose = week.Glucose; week.Glucose = t => Math.Abs(t - (bolus - 15 * Minute)) <= 5 * Minute ? 170 : glucose(t); break; }
            case SettingsEvidenceRule.IobUnknown: week.Tick = t => t != bolus; break;
            case SettingsEvidenceRule.IobAtBolus: week.Iob = t => t == bolus - 5 * Minute ? 2.1 : null; break;
            case SettingsEvidenceRule.InsulinUncovered: week.Basal = t => t >= inside && t < inside + Hour ? null : (1, BasalDeliveryOrigin.Algorithm); break;
            case SettingsEvidenceRule.IobSourceChanged: week.IobSource = t => t == end ? IobCobSource.Calculated : IobCobSource.Device; break;
            case SettingsEvidenceRule.WentLow: { var glucose = week.Glucose; week.Glucose = t => Math.Abs(t - (bolus + 2 * Hour)) <= 5 * Minute ? 65 : glucose(t); break; }
            case SettingsEvidenceRule.PastSensorRange: week.Side = t => t == bolus ? SensorRangeSide.Above : null; break;
            case SettingsEvidenceRule.TooLittleInsulin: week.Iob = t => t == end ? 1.6 : null; break;
        }

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        Rejected(midday, rule).Should().Be(1);
        midday.Rejections.Sum(r => r.Count).Should().Be(1);
        midday.N.Should().Be(6);
    }

    [Fact]
    public void WithNoSensitivity_EveryReadingIsSkipped_NotCountedAsZero()
    {
        var corrections = Corrections();
        var unset = new Week { Days = 7, Isf = null };
        unset.Doses.AddRange(corrections.Doses);
        unset.Glucose = corrections.Glucose;
        var meals = Meals();
        var mealsUnset = new Week { Days = 7, Isf = null };
        mealsUnset.Carbs.AddRange(meals.Carbs);
        mealsUnset.Doses.AddRange(meals.Doses);

        var midday = Isf(unset.Run(), SettingsEvidenceBlock.Midday);
        var carbRatios = mealsUnset.Run().CarbRatio;
        var basal = BasalBlock(new Week { Isf = null }.Run(), 2);

        Rejected(midday, SettingsEvidenceRule.NoSensitivity).Should().Be(7);
        midday.N.Should().Be(0);
        carbRatios.Sum(b => b.N).Should().Be(0);
        carbRatios.Sum(b => Rejected(b, SettingsEvidenceRule.NoSensitivity)).Should().Be(7);
        basal.N.Should().Be(0);
        Rejected(basal, SettingsEvidenceRule.NoSensitivity).Should().BeGreaterThan(0);

        Rejected(Isf(corrections.Run(), SettingsEvidenceBlock.Midday), SettingsEvidenceRule.NoSensitivity).Should().Be(0);
        meals.Run().CarbRatio.Sum(b => b.N).Should().BeGreaterThan(0);
        Rejected(BasalBlock(new Week().Run(), 2), SettingsEvidenceRule.NoSensitivity).Should().Be(0);
    }

    [Fact]
    public void CarbsLateInTheWindow_EndItAtThemInsteadOfRejectingIt()
    {
        var week = Corrections();
        var bolus = week.At(3, 14);
        week.Carbs.Add(new CarbEvent(bolus + 3 * Hour + 30 * Minute, 30));

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        midday.N.Should().Be(7);
        var episode = midday.Episodes.Single(e => e.Date == "2024-06-06");
        (episode.End - episode.At).Should().Be(TimeSpan.FromMinutes(210));
        episode.EndGlucose.Should().Be(130);
    }

    [Fact]
    public void FewerCorrectionsThanTheMinimum_LeaveTheIsfUnavailable()
    {
        var midday = Isf(Corrections(days: SettingsEvidenceCalculator.MinimumEpisodes - 1).Run(), SettingsEvidenceBlock.Midday);

        midday.UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.TooFew);
        midday.Observed.Should().BeNull();
        midday.Episodes.Should().HaveCount(SettingsEvidenceCalculator.MinimumEpisodes - 1);
    }

    [Fact]
    public void AMeal_ReadsItsGramsOverTheInsulinItNeeded()
    {
        var range = Meals().Run();

        var morning = CarbRatio(range, SettingsEvidenceBlock.Morning);
        morning.N.Should().Be(7);
        morning.Observed.Should().Be(10);
        morning.Profile.Should().Be(10);
        morning.IsfDependent.Should().BeTrue("no correction gave an observed ISF");
        morning.BasalDependent.Should().BeTrue("a week of flat data gives no basal need confident enough to read above");
        var episode = morning.Episodes.First();
        episode.Time.Should().Be("08:00");
        episode.Grams.Should().Be(40);
        episode.InsulinActed.Should().Be(4);
        episode.InsulinNeeded.Should().Be(4);
        (episode.End - episode.At).Should().Be(TimeSpan.FromHours(4));
    }

    [Fact]
    public void AMealWithNoCarbRatioSet_IsObserved_ButComparedWithNoSetRatio()
    {
        var morning = CarbRatio(Meals(carbRatio: null).Run(), SettingsEvidenceBlock.Morning);

        morning.Observed.Should().Be(10);
        morning.Profile.Should().BeNull();
        morning.TowardsMoreInsulin.Should().BeFalse();
        morning.TowardsLessInsulin.Should().BeFalse();
        morning.Episodes.Should().NotBeEmpty().And.OnlyContain(e => e.Profile == null);
    }

    public static TheoryData<SettingsEvidenceRule> CarbRatioRules =>
    [
        SettingsEvidenceRule.NotIsolated, SettingsEvidenceRule.Override, SettingsEvidenceRule.TemporaryTarget,
        SettingsEvidenceRule.Exercise, SettingsEvidenceRule.Illness, SettingsEvidenceRule.Filtered,
        SettingsEvidenceRule.MissingGlucose, SettingsEvidenceRule.StartOutOfRange, SettingsEvidenceRule.StartUnstable,
        SettingsEvidenceRule.IobUnknown, SettingsEvidenceRule.IobSourceChanged, SettingsEvidenceRule.InsulinUncovered,
        SettingsEvidenceRule.PastSensorRange, SettingsEvidenceRule.TooLittleInsulin,
    ];

    [Theory]
    [MemberData(nameof(CarbRatioRules))]
    public void EachCarbRatioRule_RejectsTheMealItFails_AndIsCounted(SettingsEvidenceRule rule)
    {
        var week = Meals();
        var meal = week.At(3, 8);
        var start = meal - 15 * Minute;
        var inside = meal + Hour;
        switch (rule)
        {
            case SettingsEvidenceRule.NotIsolated: week.Doses.Add(new InsulinDose(meal + 2 * Hour, 1, Automatic: false)); break;
            case SettingsEvidenceRule.Override: week.Sources = new() { Overrides = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.TemporaryTarget: week.Sources = new() { TemporaryTargets = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.Exercise: week.Sources = new() { Exercise = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.Illness: week.Sources = new() { Illness = Span(inside, inside + Hour) }; break;
            case SettingsEvidenceRule.Filtered: week.Masks = new() { Days = AllButThursday }; break;
            case SettingsEvidenceRule.MissingGlucose: week.Reading = t => Math.Abs(t - start) > 5 * Minute; break;
            case SettingsEvidenceRule.StartOutOfRange: week.Glucose = t => Math.Abs(t - start) <= 5 * Minute ? 190 : 120; break;
            case SettingsEvidenceRule.StartUnstable: week.Glucose = t => Math.Abs(t - start) <= 5 * Minute ? 100 : 120; break;
            case SettingsEvidenceRule.IobUnknown: week.Tick = t => t != start; break;
            case SettingsEvidenceRule.IobSourceChanged: week.IobSource = t => t == start ? IobCobSource.Calculated : IobCobSource.Device; break;
            case SettingsEvidenceRule.InsulinUncovered: week.Basal = t => t >= inside && t < inside + Hour ? null : (1, BasalDeliveryOrigin.Algorithm); break;
            case SettingsEvidenceRule.PastSensorRange: week.Side = t => t == meal + 4 * Hour ? SensorRangeSide.Above : null; break;
            case SettingsEvidenceRule.TooLittleInsulin: week.Doses.RemoveAll(d => d.Mills == meal); break;
        }

        var morning = CarbRatio(week.Run(), SettingsEvidenceBlock.Morning);

        Rejected(morning, rule).Should().Be(1);
        morning.Rejections.Sum(r => r.Count).Should().Be(1);
        morning.N.Should().Be(6);
    }

    [Fact]
    public void WithNoAnnouncedMeals_TheCarbRatioIsUnavailable_AndSaysWhy()
    {
        var range = Corrections().Run();

        range.CarbRatio.Should().HaveCount(4);
        range.CarbRatio.Should().OnlyContain(b =>
            b.UnavailableReason == SettingsEvidenceUnavailableReason.NoAnnouncedMeals
            && b.Observed == null && b.Spread == null && b.Confidence == null
            && b.Episodes.Count == 0 && !b.IsfDependent);
    }

    [Fact]
    public void MealsThatAreNeverIsolated_LeaveTheCarbRatioUnavailableForThat()
    {
        var week = Meals();
        week.Doses.AddRange(Enumerable.Range(0, 7).Select(d => new InsulinDose(week.At(d, 10), 1, Automatic: false)));

        var morning = CarbRatio(week.Run(), SettingsEvidenceBlock.Morning);

        morning.UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.NoneIsolated);
        Rejected(morning, SettingsEvidenceRule.NotIsolated).Should().Be(7);
    }

    [Fact]
    public void AnUnannouncedRiseInTheWindow_LeavesTheMealNotIsolated()
    {
        var week = Meals(days: 1);
        var rise = week.At(0, 10);
        week.Glucose = t => t < rise ? 120 : t < rise + 45 * Minute ? 120 + 80.0 * (t - rise) / (45 * Minute) : 200;

        var morning = CarbRatio(week.Run(), SettingsEvidenceBlock.Morning);

        Rejected(morning, SettingsEvidenceRule.NotIsolated).Should().Be(1);
    }

    [Fact]
    public void TheComparisonRange_ListsNoEpisodes()
    {
        var range = Corrections().Run(listEpisodes: false);

        range.Basal.Should().OnlyContain(b => b.Days.Count == 0);
        var midday = Isf(range, SettingsEvidenceBlock.Midday);
        midday.Episodes.Should().BeEmpty();
        midday.N.Should().Be(7);
        midday.Observed.Should().Be(40);
    }

    [Fact]
    public void BlocksAcrossDstChanges_RunAnHourLongOrShort_AndStayInTheirLocalBlock()
    {
        // 2024-04-07 in Sydney: 03:00 AEDT falls back to 02:00 AEST, so 02:00-04:00 holds three hours.
        // 2024-10-06: 02:00 AEST springs forward to 03:00 AEDT, so it holds one.
        var fallBack = new Week { From = Local(2024, 4, 4, 0) };
        var springForward = new Week { From = Local(2024, 10, 3, 0) };

        var autumn = fallBack.Run();
        var spring = springForward.Run();

        BasalBlock(autumn, 2).Days.Single(d => d.Date == "2024-04-07").Hours.Should().Be(3);
        BasalBlock(spring, 2).Days.Single(d => d.Date == "2024-10-06").Hours.Should().Be(1);
        BasalBlock(spring, 2).Days.Single(d => d.Date == "2024-10-06").Time.Should().Be("03:00");
        BasalBlock(autumn, 4).Days.Single(d => d.Date == "2024-04-07").Time.Should().Be("04:00");
        foreach (var block in new[] { BasalBlock(autumn, 2), BasalBlock(spring, 2) })
        {
            block.N.Should().Be(7);
            block.Observed.Should().Be(1, "a rate is per hour however long the block ran");
        }
    }

    [Fact]
    public void ACorrectionOnTheDstMorning_FallsInTheBlockOfItsLocalHour()
    {
        var week = new Week { From = Local(2024, 10, 3, 0) };
        var bolus = Local(2024, 10, 6, 5, 30);
        week.Doses.Add(new InsulinDose(bolus, 2, Automatic: false));
        week.Glucose = t => t >= bolus - Hour && t < bolus ? 200
            : t >= bolus && t < bolus + 4 * Hour ? 200 - 80.0 * (t - bolus) / (4 * Hour)
            : 120;

        var range = week.Run();

        Isf(range, SettingsEvidenceBlock.Overnight).Episodes.Single().Time.Should().Be("05:30");
        Isf(range, SettingsEvidenceBlock.Morning).UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.NoCandidates);
    }

    [Fact]
    public void AClimbPeakingWithinFourHoursOfTheBlock_RejectsIt_ThoughItStartedEarlier()
    {
        var week = new Week();
        var climb = week.At(3, 2) - 5 * Hour;
        week.Glucose = t =>
            t < climb || t >= climb + 3 * Hour ? 120
            : t < climb + 45 * Minute ? 120 + 80.0 * (t - climb) / (45 * Minute)
            : t < climb + 90 * Minute ? 200 + 30.0 * (t - climb - 45 * Minute) / (45 * Minute)
            : 230 - 110.0 * (t - climb - 90 * Minute) / (90 * Minute);

        var block = BasalBlock(week.Run(), 2);

        Rejected(block, SettingsEvidenceRule.RiseBefore).Should().Be(1, "it started five hours before 02:00 but peaked three and a half before");
    }

    [Fact]
    public void FastingIsVerifiable_OnlyWhereAFifthOfTheDaysHoldACarbEntry()
    {
        var week = new Week();
        week.Carbs.Add(new CarbEvent(week.At(3, 12), 30));
        BasalBlock(week.Run(), 2).ConfidenceReasons.Should().Contain(
            SettingsEvidenceConfidenceReason.FastingUnverifiable, "one snack in a week is the exception");

        week.Carbs.Add(new CarbEvent(week.At(5, 12), 30));
        BasalBlock(week.Run(), 2).ConfidenceReasons.Should().NotContain(SettingsEvidenceConfidenceReason.FastingUnverifiable);
    }

    [Fact]
    public void ACorrectionEndingBelowTarget_StillCounts_ButOneThatWentLowDoesNot()
    {
        var week = Corrections();
        var target = week.Target;
        week.Target = t => LocalSlotBinning.LocalTime(t, Sydney).Hour == 18 ? (125, 140) : target(t);

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        midday.N.Should().Be(7, "ending at 120 under a 125 target is a drop like any other");
        Rejected(midday, SettingsEvidenceRule.WentLow).Should().Be(0);
    }

    [Fact]
    public void ACorrectionWhoseDropEndsBelow70JustAfterTheWindow_WentLow()
    {
        var week = Corrections();
        var bolus = week.At(3, 14);
        week.Doses.RemoveAll(d => d.Mills == bolus);
        week.Doses.Add(new InsulinDose(bolus + 3 * Minute, 2, Automatic: false));
        var glucose = week.Glucose;
        week.Glucose = t => t == bolus + 4 * Hour + 5 * Minute ? 65 : glucose(t);

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        Rejected(midday, SettingsEvidenceRule.WentLow).Should().Be(1, "65 at 18:05 is the reading nearest a window ending at 18:03");
        midday.N.Should().Be(6);
    }

    [Fact]
    public void MuchIobLeftAtTheWindowsEnd_LowersConfidence()
    {
        var week = Corrections();
        week.Iob = t => LocalSlotBinning.LocalTime(t, Sydney) is { Hour: 18, Minute: 0 } ? 0.9 : null;

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        midday.Episodes.Should().OnlyContain(e => e.InsulinActed == 1.1);
        midday.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.ResidualIob, "0.9 of 2 U is still on board");
    }

    [Fact]
    public void LessIobAtTheEndThanBeforeTheBolus_LeavesNoResidualIob()
    {
        var week = Corrections();
        var boluses = week.Doses.Select(d => d.Mills).ToList();
        week.Iob = t => (boluses.Any(b => t >= b - Hour && t < b) ? 1.5 : 0.4) + boluses.Where(b => b <= t).Sum(b => 2 * Math.Max(0, 1 - (t - b) / (4.0 * Hour)));

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        midday.Episodes.Should().NotBeEmpty().And.OnlyContain(e => e.IobAtEnd == 0.4 && e.ResidualIob == 0);
    }

    [Fact]
    public void InsulinWithheldBeforeACorrection_RejectsIt_AsMuchAsInsulinOnBoardDoes()
    {
        var week = Corrections();
        week.Iob = t => t == week.At(3, 14) - 5 * Minute ? -2.1 : null;

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        Rejected(midday, SettingsEvidenceRule.IobAtBolus).Should().Be(1);
        midday.N.Should().Be(6);
    }

    [Fact]
    public void AStandingLoopTopUp_IsNotResidualIob()
    {
        var week = Corrections();
        var boluses = week.Doses.Select(d => d.Mills).ToList();
        week.Iob = t => 0.8 + boluses.Where(b => b <= t).Sum(b => 2 * Math.Max(0, 1 - (t - b) / (4.0 * Hour)));

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        midday.Episodes.Should().OnlyContain(e => e.IobAtEnd == 0.8 && e.ResidualIob == 0);
        midday.ConfidenceReasons.Should().NotContain(SettingsEvidenceConfidenceReason.ResidualIob);
    }

    [Fact]
    public void MostMealsNotIsolated_LowersConfidenceInTheFew_ThatWere()
    {
        var week = Meals(days: 14);
        week.Doses.AddRange(Enumerable.Range(0, 8).Select(d => new InsulinDose(week.At(d, 10), 1, Automatic: false)));

        var morning = CarbRatio(week.Run(), SettingsEvidenceBlock.Morning);

        morning.N.Should().Be(6);
        Rejected(morning, SettingsEvidenceRule.NotIsolated).Should().Be(8);
        morning.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.MostNotIsolated);
    }

    [Fact]
    public void AWindowReachingPastTheRange_IsOutsideIt_NotFiltered()
    {
        var week = Corrections();
        week.Doses.Add(new InsulinDose(week.At(6, 22), 2, Automatic: false));
        week.Carbs.Add(new CarbEvent(week.At(0, 0, 10), 30));
        week.Doses.Add(new InsulinDose(week.At(0, 0, 10), 3, Automatic: false));

        var range = week.Run();

        Rejected(Isf(range, SettingsEvidenceBlock.Evening), SettingsEvidenceRule.OutsideRange).Should().Be(1);
        Rejected(CarbRatio(range, SettingsEvidenceBlock.Overnight), SettingsEvidenceRule.OutsideRange).Should().Be(1);
    }

    private static SettingsEvidenceFigure Rated(int n, double observed, double profile, bool higherMeansMoreInsulin, bool borrowed,
        params SettingsEvidenceConfidenceReason[] reasons)
    {
        var figure = new SettingsEvidenceFigure { Profile = profile, N = n };
        SettingsEvidenceCalculator.Rate(
            figure, observed, [.. Enumerable.Repeat(observed, n)], higherMeansMoreInsulin, borrowed, reasons);
        return figure;
    }

    [Fact]
    public void FewerThanSixEpisodes_AreLowConfidence_AndOnlyAWellFoundedFigureIsLent()
    {
        Rated(5, 10, 10, false, false).Confidence.Should().Be(SettingsEvidenceConfidence.Low);

        var few = Rated(8, 10, 10, false, false);
        few.Confidence.Should().Be(SettingsEvidenceConfidence.Moderate);
        SettingsEvidenceCalculator.Lendable(few).Should().BeFalse("its one reason is its n");

        var dependent = Rated(12, 10, 10, false, false, SettingsEvidenceConfidenceReason.BasalDependent);
        dependent.Confidence.Should().Be(SettingsEvidenceConfidence.Moderate);
        SettingsEvidenceCalculator.Lendable(dependent).Should().BeTrue();

        SettingsEvidenceCalculator.Lendable(Rated(12, 10, 10, false, false)).Should().BeTrue();
    }

    [Fact]
    public void AFigureTowardsMoreInsulin_IsLoweredALevel_OnlyWhereABorrowedInputIsMaterial()
    {
        var capped = Rated(12, 8, 10, higherMeansMoreInsulin: false, borrowed: true);
        capped.TowardsMoreInsulin.Should().BeTrue();
        capped.Confidence.Should().Be(SettingsEvidenceConfidence.Moderate);
        capped.ConfidenceReasons.Should().Equal(SettingsEvidenceConfidenceReason.MoreInsulinOnBorrowedInput);

        Rated(12, 8, 10, higherMeansMoreInsulin: false, borrowed: false).Confidence.Should().Be(SettingsEvidenceConfidence.High);
        Rated(12, 12, 10, higherMeansMoreInsulin: false, borrowed: true).Confidence.Should().Be(SettingsEvidenceConfidence.High);
        Rated(12, 1.2, 1.0, higherMeansMoreInsulin: true, borrowed: true).Confidence.Should().Be(SettingsEvidenceConfidence.Moderate);
        Rated(12, 8, 10, higherMeansMoreInsulin: false, borrowed: true, SettingsEvidenceConfidenceReason.BasalDependent)
            .Confidence.Should().Be(SettingsEvidenceConfidence.Low, "it is lowered a level from Moderate, not held there");
        var close = Rated(12, 9.5, 10, higherMeansMoreInsulin: false, borrowed: true);
        close.Confidence.Should().Be(SettingsEvidenceConfidence.High, "5% from the profile is inside the direction deadband");
        close.TowardsMoreInsulin.Should().BeFalse();
        Rated(12, 12, 10, higherMeansMoreInsulin: false, borrowed: true).TowardsMoreInsulin.Should().BeFalse();
    }

    [Theory]
    [InlineData(8, false, true, false)]
    [InlineData(12, false, false, true)]
    [InlineData(1.2, true, true, false)]
    [InlineData(0.8, true, false, true)]
    [InlineData(9.5, false, false, false)]
    [InlineData(1.05, true, false, false)]
    public void AFigureSaysWhichWayItPoints_OnlyBeyondTheDeadband(
        double observed, bool higherMeansMoreInsulin, bool more, bool less)
    {
        var profile = higherMeansMoreInsulin ? 1.0 : 10.0;
        var figure = Rated(12, observed, profile, higherMeansMoreInsulin, borrowed: false);

        figure.TowardsMoreInsulin.Should().Be(more);
        figure.TowardsLessInsulin.Should().Be(less);
    }

    [Fact]
    public void TheDeadband_ReadsTheFigureAsShown_NotTheUnroundedValue()
    {
        var figure = Rated(12, 1.0999996, 1.0, higherMeansMoreInsulin: true, borrowed: false);

        figure.Observed.Should().Be(1.1);
        figure.TowardsMoreInsulin.Should().BeTrue("1.100 against 1.000 is the 10% the deadband allows");
    }

    [Fact]
    public void TheRules_NameTheThresholdsTheCalculatorsApply()
    {
        var rules = SettingsEvidenceCalculator.Rules();

        rules.BasalCarbFreeMs.Should().Be(ObservedBasalNeed.CarbFreeMs);
        rules.BasalManualBolusFreeMs.Should().Be(ObservedBasalNeed.ManualBolusFreeMs);
        rules.IsfCarbFreeBeforeMs.Should().Be(ObservedIsf.CarbFreeBeforeMs);
        rules.IsfMinimumWindowMs.Should().Be(ObservedIsf.MinimumWindowMs);
        rules.IsfWindowMs.Should().Be(ObservedIsf.WindowMs);
        rules.CarbRatioWindowMs.Should().Be(ObservedCarbRatio.WindowAfterMs);
        rules.LowMgdl.Should().Be(ObservedIsf.LowMgdl);
        (rules.StartLowMgdl, rules.StartHighMgdl).Should().Be((ObservedCarbRatio.StartLowMgdl, ObservedCarbRatio.StartHighMgdl));
    }

    [Fact]
    public void GlucoseStillFallingAtTheWindowsEnd_SaysTheWindowMissedPartOfTheResponse()
    {
        var week = Corrections();
        var boluses = week.Doses.Select(d => d.Mills).ToList();
        week.Glucose = t =>
        {
            foreach (var b in boluses)
            {
                if (t >= b - Hour && t < b + 3 * Hour + 30 * Minute)
                    return 200;
                if (t >= b + 3 * Hour + 30 * Minute && t <= b + 4 * Hour)
                    return 200 - 2.0 * (t - b - 3 * Hour - 30 * Minute) / Minute;
            }
            return 120;
        };

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        midday.Episodes.Should().OnlyContain(e => e.EndTrend == -2);
        midday.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.StillMovingAtEnd);
    }

    [Fact]
    public void AGlucoseTermReadAtAnUnscaledProfileIsf_IsWeighedAtTwiceItsShare()
    {
        // 40 g bolused 4 U with glucose 20 mg/dL higher at the end: the glucose term is 0.5 U at an ISF
        // of 40, about 11% of the 4.5 U needed. That is under the material share but over half of it,
        // and no ISF in the range is observed to scale the profile's by.
        var week = new Week();
        for (var d = 0; d < 7; d++)
        {
            week.Carbs.Add(new CarbEvent(week.At(d, 8), 40));
            week.Doses.Add(new InsulinDose(week.At(d, 8), 4, Automatic: false));
        }
        week.Glucose = t => LocalSlotBinning.LocalTime(t, Sydney).TimeOfDay.TotalHours is >= 8.5 and <= 12.5 ? 140 : 120;

        var morning = CarbRatio(week.Run(), SettingsEvidenceBlock.Morning);

        morning.IsfDependent.Should().BeTrue();
        morning.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.IsfDependent);
    }

    [Fact]
    public void WhatALoopGaveBeforeAMeal_CountsAsOnBoardBeforeTheMealsOwnBolus()
    {
        var week = Meals();
        var meal = week.At(3, 8);
        var loopDose = meal - 50 * Minute;
        week.Doses.Add(new InsulinDose(loopDose, 0.5, Automatic: true));
        week.Iob = t => t >= loopDose - Hour && t < loopDose ? 0.4
            : t >= loopDose && t < meal ? 0.8
            : t == meal + 4 * Hour ? 1.0
            : null;

        var episode = CarbRatio(week.Run(), SettingsEvidenceBlock.Morning).Episodes.Single(e => e.Date == "2024-06-06");

        episode.ResidualIob.Should().Be(0.2);
    }

    [Fact]
    public void IobOnBoardAtAMealsEnd_IsMeasuredAboveWhatWasOnBoardBeforeItsBolus_EvenAPreBolus()
    {
        var week = Meals();
        var meal = week.At(3, 8);
        week.Doses.RemoveAll(d => d.Mills == meal);
        week.Doses.Add(new InsulinDose(meal - 25 * Minute, 4, Automatic: false));
        week.Iob = t => t == meal + 4 * Hour ? 0.9 : null;

        var episode = CarbRatio(week.Run(), SettingsEvidenceBlock.Morning).Episodes.Single(e => e.Date == "2024-06-06");

        episode.IobAtStart.Should().BeGreaterThan(3, "the pre-bolus is on board at the window's start");
        episode.ResidualIob.Should().Be(0.9, "none of it was on board before the meal's own bolus");
    }

    #endregion

    #region Calculated IOB carried against net insulin

    private static TempBasal TempOf(long start, long end, double rate) => new()
    {
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(end).UtcDateTime,
        Rate = rate,
        Origin = TempBasalOrigin.Algorithm,
        Device = "pump",
    };

    /// <summary>One temp a day, from <paramref name="startHour"/> to <paramref name="endHour"/>, as one record or as five-minute records.</summary>
    private static List<TempBasal> DailyTemps(Week week, int startHour, int endHour, double rate, bool fiveMinutePieces = false)
    {
        var temps = new List<TempBasal>();
        for (var d = -1; d <= week.Days; d++)
        {
            var (start, end) = (week.At(d, startHour), week.At(d, endHour));
            if (!fiveMinutePieces)
                temps.Add(TempOf(start, end, rate));
            else
                for (var t = start; t < end; t += 5 * Minute)
                    temps.Add(TempOf(t, t + 5 * Minute, rate));
        }
        return temps;
    }

    // The DIA 5 h curve: minutes scale by 3/5, so a dose a minutes old is m = 0.6a curve minutes old.
    // Before the 75 min peak it keeps 1 - 0.001852 (m/5)(m/5 + 1) of itself, after it
    // 0.001323 x^2 - 0.054233 x + 0.55556 with x = (m - 75) / 5, and nothing from m = 180.
    // Twelve five-minute chunks 5 to 60 minutes old are at m = 3k, k = 1..12, and keep
    // 12 - 0.001852 * (0.36 * 650 + 0.6 * 78) = 11.4799584 between them. Twelve 125 to 180 minutes
    // old are at x = 0.6i, i = 0..11, and keep 0.001323 * 0.36 * 506 - 0.054233 * 0.6 * 66
    // + 12 * 0.55556 = 4.76009088.

    [Fact]
    public void AZeroTempBeforeABlockAtSchedule_IsCarriedIntoItAsNegativeInsulin()
    {
        // Schedule 1 U/h, DIA 5 h, zero temp 01:00-02:00: twelve chunks of -1/12 U. On board
        // -11.4799584 / 12 = -0.957 U at 02:00 and -4.76009088 / 12 = -0.397 U at 04:00.
        var week = new Week { Dia = 5 };
        week.WithCalculatedIob(DailyTemps(week, 1, 2, 0));

        var block = BasalBlock(week.Run(), 2);

        block.N.Should().Be(7);
        block.Days.Should().OnlyContain(d => d.CarriedInsulin == -0.28 && d.NetLoopCorrection == 0,
            "acted is 0 U delivered above schedule + -0.957 - -0.397 = -0.56 U over two hours");
        block.Observed.Should().Be(0.72, "the 0.56 U the zero temp left missing acts in the block");
    }

    [Fact]
    public void ALongHighTemp_IsCarriedTheSame_AsOneRecordOrAsFiveMinuteRecords()
    {
        // 1.5 U/h on a 1 U/h schedule from 01:00 to 04:00, DIA 5 h: chunks of 1/24 U. At 02:00 twelve
        // are on board, 11.4799584 / 24 = 0.478 U. At 04:00 all 36 are, 5 to 180 minutes old: the 24
        // before the peak at m = 3k keep 24 - 0.001852 * (0.36 * 4900 + 0.6 * 300) = 20.399712 and the
        // twelve after it 4.76009088, so 25.15980288 / 24 = 1.048 U. Acted over 02:00-04:00 is
        // 1.0 + 0.478 - 1.048 = 0.43 U.
        SettingsEvidenceRange Run(bool fiveMinutePieces)
        {
            var week = new Week { Dia = 5 };
            return week.WithCalculatedIob(DailyTemps(week, 1, 4, 1.5, fiveMinutePieces)).Run();
        }

        var whole = BasalBlock(Run(fiveMinutePieces: false), 2);
        var pieces = BasalBlock(Run(fiveMinutePieces: true), 2);

        whole.Observed.Should().Be(1.215, "1.0 scheduled + 0.5 correction + (0.43 / 2 - 0.5) carried");
        whole.Days.Should().OnlyContain(d => d.CarriedInsulin == -0.285);
        pieces.Observed.Should().Be(whole.Observed);
        pieces.Days.Select(d => d.CarriedInsulin).Should().Equal(whole.Days.Select(d => d.CarriedInsulin));
    }

    [Fact]
    public void AZeroTempBeforeACorrection_IsTakenOffTheInsulinThatActed()
    {
        // A 2 U correction at 14:00 after a zero temp from 13:00, DIA 5 h. On board at 14:00:
        // 2 - 0.957 = 1.043 U. At 18:00 the bolus is m = 144, x = 13.8: 2 * (0.001323 * 190.44
        // - 0.054233 * 13.8 + 0.55556) = 0.118 U. The zero temp's chunk 300 minutes old is off the
        // curve; the eleven 245 to 295 minutes old are at x = 14.4 + 0.6i, i = 0..10, and keep
        // 0.001323 * 3369.96 - 0.054233 * 191.4 + 11 * 0.55556 = 0.18942088, plus 0.0002132 because
        // the one at x = 20.4 is below zero and counts as 0: -0.18963408 / 12 = -0.016 U still missing.
        // So 1.043 - (0.118 - 0.016) = 0.941 U acted against an 80 mg/dL drop, an ISF of 85.016.
        // Counting the zero temp as nothing, 1.882 U would read an ISF of 42.5.
        var week = new Week { Dia = 5, Glucose = Corrections().Glucose };
        week.Doses.AddRange(Enumerable.Range(0, 7).Select(d => new InsulinDose(week.At(d, 14), 2, Automatic: false)));
        week.WithCalculatedIob(DailyTemps(week, 13, 14, 0));

        var isf = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        isf.N.Should().Be(7);
        isf.Episodes.Should().OnlyContain(e => e.InsulinActed == 0.941 && e.Value == 85.016);
        isf.Observed.Should().Be(85.016);
    }

    [Fact]
    public void ACarriedTermThatLeavesTheNeedTooHigh_ReadsLow()
    {
        // A high temp before the block that the body has already used: glucose stays flat at
        // schedule, but on the calculated curve its twelve 0.125 U chunks still hold
        // 0.125 * 11.4799584 = 1.435 U at 02:00 and 0.125 * 4.76009088 = 0.595 U at 04:00. The 0.84 U
        // between them makes the need read 1.42 U/h against a body that needs 1.0. The carried term
        // is 30% of it, which is material, and the figure points towards more insulin, so it reads Low.
        var week = new Week { Dia = 5, Days = 14 };
        for (var d = 0; d < week.Days; d++)
            week.Carbs.Add(new CarbEvent(week.At(d, 12), 30));
        week.WithCalculatedIob(DailyTemps(week, 1, 2, 2.5));

        var block = BasalBlock(week.Run(), 2);

        block.Observed.Should().Be(1.42);
        block.TowardsMoreInsulin.Should().BeTrue();
        block.ConfidenceReasons.Should().Equal(
            SettingsEvidenceConfidenceReason.CarriedInsulinMaterial,
            SettingsEvidenceConfidenceReason.MoreInsulinOnBorrowedInput);
        block.Confidence.Should().Be(SettingsEvidenceConfidence.Low);
    }

    #endregion

    #region Corrections that went low

    /// <summary>
    /// A 3 U correction at 14:00 every day from 220 mg/dL, glucose falling evenly over four hours by
    /// the day's own ISF times 3 U, the IOB on a straight four-hour decline.
    /// </summary>
    private static Week CorrectionsAtIsf(IReadOnlyList<double> isfByDay, double profileIsf)
    {
        var week = new Week { Days = isfByDay.Count, Isf = profileIsf };
        for (var d = 0; d < isfByDay.Count; d++)
            week.Doses.Add(new InsulinDose(week.At(d, 14), 3, Automatic: false));
        week.Glucose = t =>
        {
            for (var d = 0; d < isfByDay.Count; d++)
            {
                var bolus = week.At(d, 14);
                var drop = 3 * isfByDay[d];
                if (t >= bolus - Hour && t < bolus)
                    return 220;
                if (t >= bolus && t < bolus + 4 * Hour)
                    return 220 - drop * (t - bolus) / (4 * Hour);
                if (t >= bolus + 4 * Hour && t < bolus + 6 * Hour)
                    return 220 - drop;
            }
            return 120;
        };
        return week;
    }

    [Fact]
    public void CorrectionsLeftOutForGoingLow_AreAReasonForLessConfidence_WhenAMaterialShare()
    {
        // The review's hand example: the ISF is 40 to 58 by day. Every day above 50 ends below
        // 70 mg/dL and is rejected, so the median of the rest is 45 against a mean of 49.
        var isf = Isf(CorrectionsAtIsf([40, 42, 44, 46, 48, 50, 52, 54, 56, 58], profileIsf: 55).Run(), SettingsEvidenceBlock.Midday);

        Rejected(isf, SettingsEvidenceRule.WentLow).Should().Be(4);
        isf.Observed.Should().Be(45);
        isf.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.ManyWentLow);
        isf.TowardsMoreInsulin.Should().BeTrue();
        isf.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.MoreInsulinOnBorrowedInput,
            "what the lows took out of the median cannot be sized, and it points the riskier way");
        isf.Confidence.Should().Be(SettingsEvidenceConfidence.Low);
    }

    [Fact]
    public void OneCorrectionInTenGoingLow_IsNoReason()
    {
        var isf = Isf(CorrectionsAtIsf([40, 41, 42, 43, 44, 45, 46, 47, 48, 52], profileIsf: 44).Run(), SettingsEvidenceBlock.Midday);

        Rejected(isf, SettingsEvidenceRule.WentLow).Should().Be(1);
        isf.ConfidenceReasons.Should().NotContain(SettingsEvidenceConfidenceReason.ManyWentLow, "a tenth is under the material share");
    }

    #endregion

    #region Rules read with a schedule, a need or an ISF that differs

    /// <param name="majority">The loop's correction on four of the seven days, against a schedule of 2 U/h.</param>
    /// <param name="others">Its correction on the other three, within a tenth of the schedule.</param>
    [Theory]
    [InlineData(0.5, -0.15)]
    [InlineData(-0.5, 0.15)]
    public void ACorrectionWithinATenthOfTheSchedule_AgreesWithEitherSign(double majority, double others)
    {
        var week = new Week { Scheduled = 2 };
        week.Basal = t => (2 + (LocalSlotBinning.LocalDay(t, Sydney).Day % 2 == 1 ? majority : others), BasalDeliveryOrigin.Algorithm);

        var block = BasalBlock(week.Run(), 2);

        block.Consistency.Should().Be(1);
        block.UnavailableReason.Should().BeNull();
    }

    [Fact]
    public void TheBasalBlocks_AreTheTwelvePairsOfHoursOfADay() =>
        new Week().Run().Basal.Select(b => (b.StartHour, b.EndHour))
            .Should().Equal(Enumerable.Range(0, 12).Select(b => (2 * b, 2 * b + 2)));

    [Fact]
    public void ABlockWhoseDaysWereAllRejected_IsToldApartFromOneTheRangeDoesNotHold()
    {
        var suspended = new Week { Basal = _ => (0, BasalDeliveryOrigin.Suspended) };
        var hour = new Week();

        BasalBlock(suspended.Run(), 2).UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.NoneQualified);
        BasalBlock(Calculate(hour.Series(), hour.Timeline(), hour.From, hour.From + Hour), 2)
            .UnavailableReason.Should().Be(SettingsEvidenceUnavailableReason.NoCandidates);

        var low = Corrections();
        low.Target = _ => (80, 200);
        Isf(low.Run(), SettingsEvidenceBlock.Midday).UnavailableReason
            .Should().Be(SettingsEvidenceUnavailableReason.NoneQualified, "no correction started above target");
    }

    [Fact]
    public void ANeedThatRestsOnADriftReadAtTheProfilesIsf_SaysSo()
    {
        // 16 mg/dL up in two hours is 0.2 U/h at an ISF of 40, a sixth of the 1.2 U/h needed.
        var drifting = new Week();
        drifting.Glucose = t => LocalSlotBinning.LocalTime(t, Sydney).TimeOfDay.TotalHours is >= 2 and <= 4 and var hour ? 120 + 8 * (hour - 2) : 120;

        var block = BasalBlock(drifting.Run(), 2);

        block.Observed.Should().BeApproximately(1.2, 0.001);
        block.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.IsfDependent);
        BasalBlock(new Week().Run(), 2).ConfidenceReasons.Should().NotContain(SettingsEvidenceConfidenceReason.IsfDependent);
    }

    /// <summary>
    /// The schedule is 2 U/h and the body needs 2.4 from 02:00 to 08:00, which the loop delivers. A correction of 2 U,
    /// 200 mg/dL down to 120 in four hours, comes on each of <paramref name="days"/> at <paramref name="hour"/>.
    /// </summary>
    private static Week HigherNeedAtNight(int length, IEnumerable<int> days, int hour)
    {
        var week = new Week { Days = length, Scheduled = 2 };
        week.Basal = t => (LocalSlotBinning.LocalTime(t, Sydney).Hour is >= 2 and < 8 ? 2.4 : 2, BasalDeliveryOrigin.Algorithm);
        var boluses = days.Select(d => week.At(d, hour)).ToList();
        week.Doses.AddRange(boluses.Select(b => new InsulinDose(b, 2, Automatic: false)));
        week.Glucose = t => boluses.Where(b => t >= b - Hour && t < b + 4 * Hour).Select(b => (long?)b).FirstOrDefault() is { } bolus
            ? 200 - 80.0 * Math.Max(0, t - bolus) / (4 * Hour)
            : 120;
        return week;
    }

    [Fact]
    public void InsulinThatMetTheBlocksOwnBasalNeed_IsNotTheCorrections()
    {
        var overnight = Isf(HigherNeedAtNight(28, Enumerable.Range(0, 14).Select(i => 2 * i + 1), 3).Run(), SettingsEvidenceBlock.Overnight);

        overnight.N.Should().Be(14);
        overnight.Episodes.Should().OnlyContain(e => e.BasalExcess == 1.6 && e.InsulinActed == 2 && !e.BasalDependent,
            "0.4 U/h above the schedule for four hours met the need the fasting nights show");
        overnight.Observed.Should().Be(40);
        overnight.IsfDependent.Should().BeFalse("an ISF is read off glucose and insulin alone");
    }

    [Fact]
    public void ABlockWithNoNeedOfItsOwn_BorrowsTheMeanOfTheOthers()
    {
        var range = HigherNeedAtNight(14, Enumerable.Range(0, 14), 14).Run();

        // The correction keeps the blocks it reaches from being fasting; of the rest, three read 1.2 of the schedule.
        var lent = range.Basal.Where(b => b.Observed is not null).ToList();
        lent.Count(b => b.Observed == 2.4).Should().Be(3);
        lent.Select(b => b.StartHour).Should().NotContain([14, 16]);
        var excess = 4 * 2 * 0.2 * 3 / lent.Count;
        Isf(range, SettingsEvidenceBlock.Midday).Episodes.Should().NotBeEmpty()
            .And.OnlyContain(e => e.BasalDependent && Math.Abs(e.BasalExcess - excess) < 0.001);
    }

    [Fact]
    public void TheGlucoseAndTheBasalShareOfACarbRatio_AreJudgedTogether()
    {
        // 5 U for 40 g every other night at 03:00, 10 mg/dL up at the end: a glucose term of 0.25 U, weighed twice, and
        // 0.64 U of basal need above the schedule. Each is under 15% of the insulin and the two together over it.
        var week = new Week { Days = 28 };
        week.Basal = t => (LocalSlotBinning.LocalTime(t, Sydney).Hour is >= 2 and < 8 ? 1.15 : 1, BasalDeliveryOrigin.Algorithm);
        var meals = Enumerable.Range(0, 14).Select(i => week.At(2 * i + 1, 3)).ToList();
        week.Carbs.AddRange(meals.Select(m => new CarbEvent(m, 40)));
        week.Doses.AddRange(meals.Select(m => new InsulinDose(m, 5, Automatic: false)));
        week.Glucose = t => meals.Any(m => t >= m + 3 * Hour && t <= m + 5 * Hour) ? 130 : 120;

        var overnight = CarbRatio(week.Run(), SettingsEvidenceBlock.Overnight);

        overnight.N.Should().Be(14);
        overnight.BasalDependent.Should().BeFalse();
        overnight.TowardsMoreInsulin.Should().BeTrue();
        overnight.ConfidenceReasons.Should().Equal(SettingsEvidenceConfidenceReason.MoreInsulinOnBorrowedInput);
    }

    [Fact]
    public void AGlucoseTermReadAtAnIsfScaledByAnObservedOne_IsWeighedAtItsShareOnly()
    {
        var week = Corrections(days: 14);
        var corrected = week.Glucose;
        week.Glucose = t => LocalSlotBinning.LocalTime(t, Sydney).TimeOfDay.TotalHours is >= 8.5 and <= 12.5 ? 140 : corrected(t);
        for (var d = 0; d < 14; d++)
        {
            week.Carbs.Add(new CarbEvent(week.At(d, 8), 40));
            week.Doses.Add(new InsulinDose(week.At(d, 8), 4, Automatic: false));
        }

        var range = week.Run();

        SettingsEvidenceCalculator.Lendable(Isf(range, SettingsEvidenceBlock.Midday)).Should().BeTrue();
        var morning = CarbRatio(range, SettingsEvidenceBlock.Morning);
        morning.IsfDependent.Should().BeTrue();
        morning.ConfidenceReasons.Should().NotContain(SettingsEvidenceConfidenceReason.IsfDependent, "0.5 U of 4.5 U is 11%");
    }

    [Fact]
    public void AFigureIsComparedWithTheProfilesSettingOfItsOwnHours()
    {
        var week = Corrections();
        var timeline = new TherapyTimeline([new TherapySegment(week.From - Day, week.To + Day, new TherapySnapshot(
            4, 30, Sydney, null, 0,
            [new ScheduleEntry { TimeAsSeconds = 0, Value = 40 }, new ScheduleEntry { TimeAsSeconds = 11 * 3600, Value = 60 },
             new ScheduleEntry { TimeAsSeconds = 17 * 3600, Value = 50 }],
            null))]);

        var range = Calculate(week.Series(), timeline, week.From, week.To);

        range.Isf.Select(b => b.Profile).Should().Equal(40, 40, 60, 50);
    }

    #endregion

    #region Which corrections and meals count

    [Fact]
    public void TwoBolusesAtOneInstant_AreOneCorrectionOfTheirSum()
    {
        var week = Corrections();
        var bolus = week.At(3, 14);
        week.Doses.RemoveAll(d => d.Mills == bolus);
        week.Doses.AddRange([new InsulinDose(bolus, 1.25, Automatic: false), new InsulinDose(bolus, 0.75, Automatic: false)]);

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        midday.N.Should().Be(7);
        midday.Episodes.Should().OnlyContain(e => e.Units == 2);
    }

    [Theory]
    [InlineData(-59, true)]
    [InlineData(-61, false)]
    public void CarbsInTheHourBeforeACorrection_RejectIt(int minutes, bool rejected)
    {
        var week = Corrections();
        week.Carbs.Add(new CarbEvent(week.At(3, 14) + minutes * Minute, 15));

        Rejected(Isf(week.Run(), SettingsEvidenceBlock.Midday), SettingsEvidenceRule.CarbsNear).Should().Be(rejected ? 1 : 0);
    }

    [Fact]
    public void ACorrectionOrMealOutsideTheRange_IsNoCandidate()
    {
        var corrections = Corrections();
        var meals = Meals();
        foreach (var day in new[] { -1, 7 })
        {
            corrections.Doses.Add(new InsulinDose(corrections.At(day, 14), 2, Automatic: false));
            meals.Carbs.Add(new CarbEvent(meals.At(day, 8), 40));
            meals.Doses.Add(new InsulinDose(meals.At(day, 8), 4, Automatic: false));
        }

        var isf = Isf(corrections.Run(), SettingsEvidenceBlock.Midday);
        var carbRatio = CarbRatio(meals.Run(), SettingsEvidenceBlock.Morning);

        (isf.N, isf.Rejections.Sum(r => r.Count)).Should().Be((7, 0));
        (carbRatio.N, carbRatio.Rejections.Sum(r => r.Count)).Should().Be((7, 0));
    }

    [Fact]
    public void AnOpenLoopTheFilterKeeps_RejectsTheBasalNeedOnly()
    {
        var corrections = Corrections();
        var meals = Meals();
        corrections.Sources = new() { OpenLoop = Span(corrections.From, corrections.To) };
        meals.Sources = new() { OpenLoop = Span(meals.From, meals.To) };
        corrections.Masks = meals.Masks = new() { ExcludeOpenLoop = false };

        var range = corrections.Run();

        Isf(range, SettingsEvidenceBlock.Midday).N.Should().Be(7);
        CarbRatio(meals.Run(), SettingsEvidenceBlock.Morning).N.Should().Be(7);
        range.Basal.Should().OnlyContain(b => b.N == 0);
    }

    [Fact]
    public void CarbsOutsideTheRange_DoNotMakeItsFastingVerifiable()
    {
        var week = new Week();
        week.Carbs.AddRange(new[] { -1, 3, 7 }.Select(d => new CarbEvent(week.At(d, 12), 30)));

        BasalBlock(week.Run(), 2).ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.FastingUnverifiable);
    }

    #endregion

    #region The limits of confidence

    [Fact]
    public void AFigureIsAvailableFromTheFewestEpisodesOn()
    {
        Isf(Corrections(days: SettingsEvidenceCalculator.MinimumEpisodes).Run(), SettingsEvidenceBlock.Midday).Observed.Should().Be(40);
        BasalBlock(new Week { Days = ObservedBasalNeed.MinimumDays }.Run(), 2).Observed.Should().Be(1);

        var enough = Rated(SettingsEvidenceCalculator.ConfidentEpisodes, 10, 10, false, false, SettingsEvidenceConfidenceReason.BasalDependent);
        enough.ConfidenceReasons.Should().Equal(SettingsEvidenceConfidenceReason.BasalDependent);
        SettingsEvidenceCalculator.Lendable(enough).Should().BeTrue();
    }

    [Theory]
    [InlineData(2.4, false)]
    [InlineData(2.6, true)]
    public void AnInterquartileRangeOverHalfTheFigure_IsAReasonForLessConfidence(double deviation, bool wide)
    {
        var figure = new SettingsEvidenceFigure { Profile = 10, N = 12 };
        List<double> values = [.. Enumerable.Repeat(10 - deviation, 6), .. Enumerable.Repeat(10 + deviation, 6)];

        SettingsEvidenceCalculator.Rate(figure, 10, values, higherMeansMoreInsulin: false, materialBorrowed: false, []);

        figure.ConfidenceReasons.Contains(SettingsEvidenceConfidenceReason.WideSpread).Should().Be(wide);
        figure.Confidence.Should().Be(wide ? SettingsEvidenceConfidence.Moderate : SettingsEvidenceConfidence.High);
    }

    [Fact]
    public void HalfTheMealsNotIsolated_IsNoReason()
    {
        var week = Meals(days: 14);
        week.Doses.AddRange(Enumerable.Range(0, 7).Select(d => new InsulinDose(week.At(d, 10), 1, Automatic: false)));

        var morning = CarbRatio(week.Run(), SettingsEvidenceBlock.Morning);

        Rejected(morning, SettingsEvidenceRule.NotIsolated).Should().Be(7);
        morning.ConfidenceReasons.Should().NotContain(SettingsEvidenceConfidenceReason.MostNotIsolated);
    }

    #endregion

    #region The edges of a range, a block and a window

    [Fact]
    public void TheBlockThatEndsTheRange_AndCarbsAtTheEndOfABlock_DoNotKeepItFromBeingFasting()
    {
        var week = new Week();
        for (var d = 0; d < 7; d++)
            week.Carbs.Add(new CarbEvent(week.At(d, 8), 30));

        var range = week.Run();

        BasalBlock(range, 22).N.Should().Be(7);
        BasalBlock(range, 6).N.Should().Be(7, "breakfast at 08:00 comes after it");
        BasalBlock(range, 8).N.Should().Be(0);
    }

    [Fact]
    public void ReadingsThatStopBeforeTheRangeEnds_AreReadToTheirLast()
    {
        var week = Corrections();
        var rise = week.At(6, 19);
        var glucose = week.Glucose;
        week.Glucose = t => t < rise ? glucose(t) : 120 + 80 * Math.Min(1, (t - rise) / (45.0 * Minute));
        week.Reading = t => t <= rise + 25 * Minute;

        var range = week.Run();

        Isf(range, SettingsEvidenceBlock.Midday).N.Should().Be(7);
        var evening = BasalBlock(range, 20);
        (evening.N, Rejected(evening, SettingsEvidenceRule.RiseBefore)).Should().Be((6, 1), "glucose was still climbing at the last reading");

        var stopped = Corrections();
        stopped.Reading = t => t <= stopped.At(6, 18);
        var midday = Isf(stopped.Run(), SettingsEvidenceBlock.Midday);
        midday.N.Should().Be(7);
        midday.Episodes[^1].EndGlucose.Should().Be(120, "the last reading ends the last correction's window");
    }

    [Fact]
    public void ALunchBeforeACorrection_DoesNotMoveTheEndThatDinnerSets()
    {
        var week = Corrections();
        var bolus = week.At(3, 14);
        week.Carbs.AddRange([new CarbEvent(bolus - 2 * Hour, 30), new CarbEvent(bolus + 3 * Hour + 30 * Minute, 30)]);

        var episode = Isf(week.Run(), SettingsEvidenceBlock.Midday).Episodes.Single(e => e.Date == "2024-06-06");

        (episode.End - episode.At).Should().Be(TimeSpan.FromMinutes(210));
    }

    /// <summary>
    /// IOB is 0.2 before an automatic bolus at 07:10, 1.0 as the meal's window starts at 07:45, 0.9 just before the
    /// meal at 08:00 and 1.3 as the window ends at 12:00.
    /// </summary>
    /// <param name="bolusMinutes">When the meal's own bolus is given, after the meal.</param>
    [Theory]
    [InlineData(0, 0.4)]
    [InlineData(9, 0.3)]
    public void WhatWasOnBoardBeforeAMeal_IsReadJustBeforeItsBolus_AndForALateBolusAtTheWindowsStart(int bolusMinutes, double residual)
    {
        var week = Meals();
        var meal = week.At(3, 8);
        week.Doses.RemoveAll(d => d.Mills == meal);
        week.Doses.AddRange([new InsulinDose(meal - 50 * Minute, 0.1, Automatic: true), new InsulinDose(meal + bolusMinutes * Minute, 4, Automatic: false)]);
        week.Iob = t => ((t - meal) / Minute) switch
        {
            < -50 and > -120 => 0.2,
            >= -50 and <= -15 => 1.0,
            > -15 and < 0 => 0.9,
            240 => 1.3,
            _ => null,
        };

        CarbRatio(week.Run(), SettingsEvidenceBlock.Morning).Episodes.Single(e => e.Date == "2024-06-06").ResidualIob.Should().Be(residual);
    }

    [Fact]
    public void ABlockTheScheduleGivesNothingIn_LendsNoRatio()
    {
        var week = new Week { Days = 14, ScheduledAt = t => LocalSlotBinning.LocalTime(t, Sydney).Hour < 2 ? 0 : 1 };
        week.Basal = t => (LocalSlotBinning.LocalTime(t, Sydney).Hour < 2 ? 0.1 : 1, BasalDeliveryOrigin.Algorithm);
        var corrections = Corrections(days: 14);
        week.Doses.AddRange(corrections.Doses);
        week.Glucose = corrections.Glucose;

        var range = week.Run();

        BasalBlock(range, 0).Observed.Should().Be(0.1);
        SettingsEvidenceCalculator.Lendable(BasalBlock(range, 0)).Should().BeTrue();
        Isf(range, SettingsEvidenceBlock.Midday).Episodes.Should().HaveCount(14).And.OnlyContain(e => e.BasalExcess == 0);
    }

    #endregion

    #region The stated limits, at the limit

    [Fact]
    public void AtEachLimit_AFigureKeepsWhatTheLimitSays()
    {
        SettingsEvidenceCalculator.Stable(185, 200).Should().BeTrue("15 mg/dL in 15 minutes is 1 a minute");
        SettingsEvidenceCalculator.Stable(184, 200).Should().BeFalse();
        SettingsEvidenceCalculator.Material([0.15]).Should().BeTrue();
        SettingsEvidenceCalculator.Material([0.149]).Should().BeFalse();
    }

    [Theory]
    [InlineData(6, false)]
    [InlineData(5, true)]
    public void AFifthOfTheDaysWithCarbs_IsEnoughToReadFastingOff(int carbDays, bool unverifiable)
    {
        var week = new Week { Days = 30 };
        week.Carbs.AddRange(Enumerable.Range(0, carbDays).Select(d => new CarbEvent(week.At(d, 12), 30)));

        BasalBlock(week.Run(), 2).ConfidenceReasons.Contains(SettingsEvidenceConfidenceReason.FastingUnverifiable).Should().Be(unverifiable);
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(6, false)]
    public void SevenDaysOfTenWithOneSign_AreConsistent(int up, bool consistent)
    {
        var week = new Week { Days = 10 };
        week.Basal = t => ((t - week.From) / Day < up ? 1.3 : 0.7, BasalDeliveryOrigin.Algorithm);

        (BasalBlock(week.Run(), 2).UnavailableReason is null).Should().Be(consistent);
    }

    [Fact]
    public void ThreeTenthsOfTheInsulinLeft_AndATrendOfOneAMinute_AreNoReason()
    {
        var week = Corrections();
        var glucose = week.Glucose;
        week.Iob = t => LocalSlotBinning.LocalTime(t, Sydney) is { Hour: 18, Minute: 0 } ? 0.6 : null;
        week.Glucose = t => LocalSlotBinning.LocalTime(t, Sydney) is { Hour: 17, Minute: 30 } ? 150 : glucose(t);

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        midday.Episodes.Should().OnlyContain(e => e.ResidualIob == 0.6 && e.InsulinActed == 1.4 && e.EndTrend == -1);
        midday.ConfidenceReasons.Should().Equal(SettingsEvidenceConfidenceReason.FewEpisodes, SettingsEvidenceConfidenceReason.BasalDependent);
    }

    [Theory]
    [InlineData(7, 1, false)]
    [InlineData(17, 3, true)]
    public void CorrectionsThatWentLow_AreAReasonFromFifteenPercentOn(int kept, int low, bool reason)
    {
        var week = Corrections(days: kept + low);
        var glucose = week.Glucose;
        week.Glucose = t => (t - week.From) / Day < low && LocalSlotBinning.LocalTime(t, Sydney) is { Hour: 16, Minute: 0 } ? 65 : glucose(t);

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        (midday.N, Rejected(midday, SettingsEvidenceRule.WentLow)).Should().Be((kept, low));
        midday.ConfidenceReasons.Contains(SettingsEvidenceConfidenceReason.ManyWentLow).Should().Be(reason);
    }

    [Fact]
    public void AMealThatStartsAtTheLowestTarget_Counts()
    {
        var week = Meals();
        week.Glucose = _ => 70;

        CarbRatio(week.Run(), SettingsEvidenceBlock.Morning).N.Should().Be(7);
    }

    #endregion

    #region Readings past the sensor's range

    /// <summary>The week as a sensor that measures 40 to 400 mg/dL shows it: past either end, a stand-in one step out.</summary>
    private static void Clip(Week week)
    {
        var real = week.Glucose;
        week.Glucose = t => Math.Clamp(real(t), 39, 401);
        week.Side = t => real(t) < 40 ? SensorRangeSide.Below : real(t) > 400 ? SensorRangeSide.Above : null;
    }

    private static SettingsEvidenceRange ReadAsMeasured(Week week)
    {
        var side = week.Side;
        week.Side = _ => null;
        var range = week.Run();
        week.Side = side;
        return range;
    }

    /// <summary>
    /// 4 U at 14:00 every day, each unit lowering glucose by 50 mg/dL: on the first
    /// <paramref name="fromHigh"/> days from 480, which the sensor shows as HIGH, on the others from 350.
    /// </summary>
    private static Week CorrectionsFromHigh(int fromHigh, int fromMeasured)
    {
        var week = new Week { Days = fromHigh + fromMeasured, Isf = 50 };
        for (var d = 0; d < week.Days; d++)
            week.Doses.Add(new InsulinDose(week.At(d, 14), 4, Automatic: false));
        week.Glucose = t =>
        {
            var hour = LocalSlotBinning.LocalTime(t, Sydney).TimeOfDay.TotalHours;
            var start = (t - week.From) / Day < fromHigh ? 480 : 350;
            return hour is < 13 or > 19 ? 120 : start - 50 * Math.Clamp(hour - 14, 0, 4);
        };
        Clip(week);
        return week;
    }

    [Fact]
    public void ACorrectionFromHigh_IsLeftOut_SoItsStandInDoesNotLowerTheIsf()
    {
        var week = CorrectionsFromHigh(fromHigh: 5, fromMeasured: 4);

        Isf(ReadAsMeasured(week), SettingsEvidenceBlock.Midday).Observed.Should().Be(30.25, "401 to 280 over 4 U is not the drop from 480");

        var isf = Isf(week.Run(), SettingsEvidenceBlock.Midday);
        isf.Observed.Should().Be(50);
        isf.N.Should().Be(4);
        Rejected(isf, SettingsEvidenceRule.PastSensorRange).Should().Be(5);
        isf.TowardsMoreInsulin.Should().BeFalse();
    }

    /// <summary>
    /// 40 g and 4 U at 08:00 every day, from 120 mg/dL. The first <paramref name="pastRange"/> days end
    /// at <paramref name="end"/>, the others where they started, which is a carb ratio of 10.
    /// </summary>
    private static Week MealsEndingAt(double end, int pastRange, int measured)
    {
        var week = Meals(pastRange + measured);
        week.Glucose = t =>
        {
            var hour = LocalSlotBinning.LocalTime(t, Sydney).TimeOfDay.TotalHours;
            return (t - week.From) / Day < pastRange && hour is >= 8 and <= 13 ? 120 + (end - 120) * Math.Min(1, (hour - 8) / 4) : 120;
        };
        Clip(week);
        return week;
    }

    [Theory]
    [InlineData(480, 3.628)]
    [InlineData(20, 20.253)]
    public void AMealThatEndsAtHighOrLow_IsLeftOut(double end, double asMeasured)
    {
        var week = MealsEndingAt(end, pastRange: 5, measured: 4);

        CarbRatio(ReadAsMeasured(week), SettingsEvidenceBlock.Morning).Observed.Should().BeApproximately(asMeasured, 0.001);

        var morning = CarbRatio(week.Run(), SettingsEvidenceBlock.Morning);
        morning.Observed.Should().Be(10);
        morning.N.Should().Be(4);
        Rejected(morning, SettingsEvidenceRule.PastSensorRange).Should().Be(5);
    }

    [Fact]
    public void ANightThatStartsAtHigh_IsLeftOut()
    {
        var week = new Week { Days = 10 };
        // Three nights hold at 450 until 02:00 and fall to 390 by 04:00.
        week.Glucose = t =>
        {
            var local = LocalSlotBinning.LocalTime(t, Sydney);
            var hour = local.TimeOfDay.TotalHours;
            return (t - week.From) / Day < 3 && hour < 6 ? 450 - 30 * Math.Clamp(hour - 2, 0, 2) : 120;
        };
        week.Carbs.Add(new CarbEvent(week.At(0, 12), 20));
        Clip(week);

        BasalBlock(ReadAsMeasured(week), 2).Observed.Should().BeApproximately(0.959, 0.001, "401 to 390 counts as a need of 0.86 U/h, not 0.25");

        var night = BasalBlock(week.Run(), 2);
        night.Observed.Should().Be(1);
        night.N.Should().Be(7);
        Rejected(night, SettingsEvidenceRule.PastSensorRange).Should().Be(3);
        night.ConfidenceReasons.Should().Contain(SettingsEvidenceConfidenceReason.LeftOutPastSensorRange);
    }

    [Theory]
    [InlineData(-15, true)]
    [InlineData(0, true)]
    [InlineData(120, false)]
    [InlineData(210, true)]
    [InlineData(240, true)]
    public void ACorrection_IsLeftOutForTheReadingsItRestsOn_NotForOneBetweenThem(int minute, bool leftOut)
    {
        var week = Corrections();
        week.Side = t => t == week.At(3, 14, minute) ? SensorRangeSide.Above : null;

        Rejected(Isf(week.Run(), SettingsEvidenceBlock.Midday), SettingsEvidenceRule.PastSensorRange).Should().Be(leftOut ? 1 : 0);
    }

    [Theory]
    [InlineData(-15, true)]
    [InlineData(0, true)]
    [InlineData(120, false)]
    [InlineData(210, true)]
    [InlineData(240, true)]
    public void AMeal_IsLeftOutForTheReadingsItRestsOn_NotForOneBetweenThem(int minute, bool leftOut)
    {
        var week = Meals();
        week.Side = t => t == week.At(3, 8, minute) ? SensorRangeSide.Above : null;

        Rejected(CarbRatio(week.Run(), SettingsEvidenceBlock.Morning), SettingsEvidenceRule.PastSensorRange).Should().Be(leftOut ? 1 : 0);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(60, false)]
    [InlineData(120, true)]
    public void ANight_IsLeftOutForTheReadingsAtItsEnds_NotForOneBetweenThem(int minute, bool leftOut)
    {
        var week = new Week();
        week.Side = t => t == week.At(3, 2, minute) ? SensorRangeSide.Below : null;

        Rejected(BasalBlock(week.Run(), 2), SettingsEvidenceRule.PastSensorRange).Should().Be(leftOut ? 1 : 0);
    }

    [Fact]
    public void ACorrectionThatEndsAtLow_IsCountedAsWentLow()
    {
        var week = Corrections();
        var (glucose, end) = (week.Glucose, week.At(3, 18));
        week.Glucose = t => t == end ? 39 : glucose(t);
        week.Side = t => t == end ? SensorRangeSide.Below : null;

        var midday = Isf(week.Run(), SettingsEvidenceBlock.Midday);

        Rejected(midday, SettingsEvidenceRule.WentLow).Should().Be(1, "the lows left out are what lowers the confidence in a low ISF");
        Rejected(midday, SettingsEvidenceRule.PastSensorRange).Should().Be(0);
    }

    [Theory]
    [InlineData(1, 7, false)]
    [InlineData(3, 17, true)]
    public void EpisodesLeftOutForLowOrHigh_AreAReasonFromFifteenPercentOn(int leftOut, int kept, bool reason)
    {
        var isf = Isf(CorrectionsFromHigh(leftOut, kept).Run(), SettingsEvidenceBlock.Midday);
        var carbRatio = CarbRatio(MealsEndingAt(20, leftOut, kept).Run(), SettingsEvidenceBlock.Morning);

        foreach (var figure in new SettingsEvidenceFigure[] { isf, carbRatio })
        {
            (figure.N, Rejected(figure, SettingsEvidenceRule.PastSensorRange)).Should().Be((kept, leftOut));
            figure.ConfidenceReasons.Contains(SettingsEvidenceConfidenceReason.LeftOutPastSensorRange).Should().Be(reason);
        }
    }

    [Fact]
    public void ABasalNeedTowardsMoreInsulin_IsLessSure_WhenEvenOneNightThatFellToLowIsLeftOut()
    {
        // The loop adds 0.2 U/h every night, and glucose falls from 150 to below 40 by 04:00 on the low nights.
        Week Nights(int low)
        {
            var week = new Week { Days = 14 };
            for (var d = 0; d < 14; d += 2)
                week.Carbs.Add(new CarbEvent(week.At(d, 12), 20));
            week.Basal = _ => (1.2, BasalDeliveryOrigin.Algorithm);
            week.Glucose = t =>
            {
                var hour = LocalSlotBinning.LocalTime(t, Sydney).TimeOfDay.TotalHours;
                return (t - week.From) / Day < low && hour < 6 ? 150 - 60 * Math.Clamp(hour - 2, 0, 2) : 120;
            };
            Clip(week);
            return week;
        }

        BasalBlock(ReadAsMeasured(Nights(2)), 2).Observed.Should().BeApproximately(1.002, 0.001);
        var all = BasalBlock(Nights(0).Run(), 2);
        var kept = BasalBlock(Nights(1).Run(), 2);

        Rejected(kept, SettingsEvidenceRule.PastSensorRange).Should().Be(1);
        kept.Observed.Should().Be(1.2);
        (all.TowardsMoreInsulin, all.Confidence).Should().Be((true, SettingsEvidenceConfidence.High));
        (kept.TowardsMoreInsulin, kept.Confidence).Should().Be((true, SettingsEvidenceConfidence.Low));
        kept.ConfidenceReasons.Should().Equal(
            SettingsEvidenceConfidenceReason.LeftOutPastSensorRange,
            SettingsEvidenceConfidenceReason.MoreInsulinOnBorrowedInput);
    }

    [Fact]
    public void ACarbRatioTowardsMoreInsulin_IsLessSure_WhenTheMealsThatEndedAtLowAreLeftOut()
    {
        // 5 U for 40 g every other night at 03:00; the other nights give the block a basal need of its own, so nothing is borrowed.
        CarbRatioEvidenceBlock Overnight(int low)
        {
            var week = new Week { Days = 28 };
            var meals = Enumerable.Range(0, 14).Select(i => week.At(2 * i + 1, 3)).ToList();
            week.Carbs.AddRange(meals.Select(m => new CarbEvent(m, 40)));
            week.Doses.AddRange(meals.Select(m => new InsulinDose(m, 5, Automatic: false)));
            week.Side = t => meals.Take(low).Any(m => t == m + 4 * Hour) ? SensorRangeSide.Below : null;
            return CarbRatio(week.Run(), SettingsEvidenceBlock.Overnight);
        }

        var (all, kept) = (Overnight(0), Overnight(3));

        (all.TowardsMoreInsulin, all.Confidence).Should().Be((true, SettingsEvidenceConfidence.High));
        (kept.N, kept.TowardsMoreInsulin, kept.Confidence).Should().Be((11, true, SettingsEvidenceConfidence.Low));
        kept.ConfidenceReasons.Should().Equal(
            SettingsEvidenceConfidenceReason.LeftOutPastSensorRange,
            SettingsEvidenceConfidenceReason.MoreInsulinOnBorrowedInput);
    }

    #endregion
}
