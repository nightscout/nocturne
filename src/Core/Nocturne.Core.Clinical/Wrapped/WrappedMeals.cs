using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>One meal and what followed it.</summary>
/// <param name="Mills">The meal's instant: a carb entry, those at one instant one meal (<see cref="EventAnchors.Meals"/>).</param>
/// <param name="Curve">Glucose every 5 minutes from the meal to three hours after, mg/dL, null for gaps.</param>
/// <param name="Steady">Whether glucose stayed in range for the three hours; null without enough readings to tell.</param>
/// <param name="Bolused">Whether a manual bolus was given for it (<see cref="MealPairing"/>).</param>
/// <param name="LeadMinutes">How long before the meal its first bolus came, when that was a pre-bolus; else null.</param>
/// <param name="StepsAfter">Steps in the <see cref="WrappedMeals.WalkWindowMs"/> after it; null on a local day with no step record that says when.</param>
/// <param name="PeakRiseMgdl">Its highest glucose above its glucose at the meal; null without enough readings or one at the meal.</param>
public sealed record WrappedMeal(
    long Mills,
    double Grams,
    IReadOnlyList<double?> Curve,
    bool? Steady,
    bool Bolused,
    int? LeadMinutes,
    double? StepsAfter,
    double? PeakRiseMgdl)
{
    public bool? Walked => StepsAfter is { } steps ? steps >= WrappedMeals.WalkSteps : null;
}

/// <summary>The year's meals as the meal facts read them, and the shares the archetype and the reports read.</summary>
public sealed record WrappedMealAnalysis(IReadOnlyList<WrappedMeal> Meals)
{
    /// <summary>The meals glucose could be judged for.</summary>
    public IEnumerable<WrappedMeal> Judged => Meals.Where(m => m.Steady.HasValue);

    public IEnumerable<WrappedMeal> Bolused => Meals.Where(m => m.Bolused);

    /// <summary>The meals on a day with steps.</summary>
    public IEnumerable<WrappedMeal> Tracked => Meals.Where(m => m.Walked.HasValue);

    public WrappedMealSummary Summary => new(
        Meals.Count,
        WrappedTherapyMath.Percent(Judged.Count(m => m.Steady == true), Judged.Count()),
        WrappedTherapyMath.Percent(Bolused.Count(m => m.LeadMinutes.HasValue), Bolused.Count()),
        WrappedTherapyMath.Percent(Tracked.Count(m => m.Walked == true), Tracked.Count()),
        WrappedTherapyMath.Median(Meals.Where(m => m.LeadMinutes.HasValue).Select(m => (double)m.LeadMinutes!.Value)) is { } lead
            ? (int)Math.Round(lead, MidpointRounding.AwayFromZero)
            : null);
}

/// <param name="Meals">The meals in the window.</param>
/// <param name="SteadyPercent">Of the meals glucose could be judged for, the percent that stayed in range for three hours.</param>
/// <param name="PreBolusPercent">Of the meals with a manual bolus, the percent pre-bolused.</param>
/// <param name="PostMealWalkPercent">Of the meals on a day with steps, the percent followed by a walk.</param>
/// <param name="TypicalLeadMinutes">The median lead of the pre-bolused meals.</param>
public sealed record WrappedMealSummary(
    int Meals, double? SteadyPercent, double? PreBolusPercent, double? PostMealWalkPercent, int? TypicalLeadMinutes);

/// <param name="Count">Meals that stayed in range for three hours.</param>
/// <param name="Percent">Of the meals glucose could be judged for.</param>
/// <param name="Curves">Up to <see cref="WrappedMeals.SteadyCurveCount"/> of them, spread through the year.</param>
public sealed record WrappedSteadyMealsResult(int Count, double Percent, IReadOnlyList<IReadOnlyList<double?>> Curves);

/// <param name="Count">Pre-bolused meals.</param>
/// <param name="Percent">Of the meals with a manual bolus.</param>
/// <param name="TypicalMinutes">The median lead.</param>
/// <param name="LeadMinutes">Each pre-bolused meal's lead, in time order, at most <see cref="WrappedMeals.MaxLeads"/>.</param>
public sealed record WrappedPreBolusResult(int Count, double Percent, int TypicalMinutes, IReadOnlyList<int> LeadMinutes);

/// <param name="Count">Meals followed by a walk, among those compared.</param>
/// <param name="Percent">Of the meals on a day with steps.</param>
/// <param name="SmallerRiseMgdl">The median peak rise of meals with no walk less that of meals with one.</param>
/// <param name="WithWalk">The median curve of the walked meals: the compared meals' median glucose at the meal plus the median rise at each point.</param>
/// <param name="Without">The same for the meals with no walk.</param>
public sealed record WrappedWalksResult(
    int Count, double Percent, double SmallerRiseMgdl, IReadOnlyList<double?> WithWalk, IReadOnlyList<double?> Without);

/// <summary>
/// The meal facts: meals that stayed steady, pre-boluses and walks after eating. A meal is the event-response report's
/// meal anchor (<see cref="EventAnchors.Meals"/>), and its bolus is the one <see cref="MealPairing"/> pairs with it.
/// </summary>
public static class WrappedMeals
{
    public const long AfterMealMs = 3 * LocalSlotBinning.HourMs;

    /// <summary>Points of a meal's curve: the meal to three hours after, every 5 minutes.</summary>
    public const int CurvePoints = 37;

    /// <summary>The share of a meal's curve that needs a reading for its glucose to be judged.</summary>
    public const double MinimumCoverage = 0.8;

    public const double SteadyLowMgdl = 70;

    public const double SteadyHighMgdl = 180;

    /// <summary>The least lead that makes a bolus a pre-bolus: closer than this is a bolus at the meal.</summary>
    public const long PreBolusMinMs = 5 * LocalSlotBinning.MinuteMs;

    public const long PreBolusMaxMs = EventAnchors.BolusBeforeMealMs;

    public const long WalkWindowMs = 90 * LocalSlotBinning.MinuteMs;

    public const double WalkSteps = 1000;

    public const int MinimumSteadyMeals = 10;

    public const int MinimumPreBoluses = 10;

    public const int MinimumWalks = 5;

    /// <summary>The fewest meals with no walk the walked meals are compared with.</summary>
    public const int MinimumUnwalked = 5;

    public const int SteadyCurveCount = 12;

    public const int MaxLeads = 400;

    /// <summary>Every meal in <c>[from, to)</c>, judged.</summary>
    /// <param name="glucose">Readings to <see cref="AfterMealMs"/> past <paramref name="to"/>; none leaves every meal unjudged.</param>
    /// <param name="doses">Boluses; only manual ones count, from <see cref="PreBolusMaxMs"/> before <paramref name="from"/>.</param>
    /// <param name="steps">Step records; none, or day totals alone, leaves every meal's walk unknown.</param>
    public static WrappedMealAnalysis Analyse(
        IEnumerable<GlucoseSample> glucose,
        IEnumerable<CarbEvent> carbs,
        IEnumerable<InsulinDose> doses,
        IEnumerable<WrappedStepSample> steps,
        TimeZoneInfo zone,
        long from,
        long to)
    {
        var readings = WrappedTherapyMath.Readings(glucose);
        var pairing = new MealPairing(carbs);
        var firstDose = new Dictionary<int, long>();
        foreach (var dose in doses.Where(d => !d.Automatic && d.Units > 0))
        {
            if (pairing.MealOf(dose) is { } meal && (!firstDose.TryGetValue(meal, out var first) || dose.Mills < first))
                firstDose[meal] = dose.Mills;
        }

        var stepList = steps.Where(s => s.Steps > 0 && !s.IsDayTotal).OrderBy(s => s.Mills).ToList();
        var stepDays = stepList.Select(s => LocalSlotBinning.LocalDay(s.Mills, zone)).ToHashSet();

        var meals = new List<WrappedMeal>();
        for (var i = 0; i < pairing.Meals.Count; i++)
        {
            var anchor = pairing.Meals[i];
            if (anchor.Mills < from || anchor.Mills >= to)
                continue;

            var curve = WrappedTherapyMath.Trace(readings, anchor.Mills, CurvePoints);
            var judged = WrappedTherapyMath.Coverage(curve) >= MinimumCoverage;
            bool? steady = judged ? StaysInRange(readings, anchor.Mills) : null;
            double? peakRise = judged && curve[0] is { } atMeal ? curve.Max()!.Value - atMeal : null;

            int? lead = null;
            if (firstDose.TryGetValue(i, out var bolusAt))
            {
                var ahead = anchor.Mills - bolusAt;
                if (ahead is >= PreBolusMinMs and <= PreBolusMaxMs)
                    lead = (int)Math.Round(ahead / (double)LocalSlotBinning.MinuteMs, MidpointRounding.AwayFromZero);
            }

            double? stepsAfter = stepDays.Contains(LocalSlotBinning.LocalDay(anchor.Mills, zone))
                ? StepsWithin(stepList, anchor.Mills, anchor.Mills + WalkWindowMs)
                : null;

            meals.Add(new WrappedMeal(anchor.Mills, anchor.Grams ?? 0, curve, steady, firstDose.ContainsKey(i), lead, stepsAfter, peakRise));
        }
        return new WrappedMealAnalysis(meals);
    }

    /// <summary>Null with fewer than <see cref="MinimumSteadyMeals"/> steady meals.</summary>
    public static WrappedSteadyMealsResult? SteadyMeals(WrappedMealAnalysis analysis)
    {
        var steady = analysis.Meals.Where(m => m.Steady == true).ToList();
        if (steady.Count < MinimumSteadyMeals || analysis.Summary.SteadyPercent is not { } percent)
            return null;
        return new WrappedSteadyMealsResult(steady.Count, percent, [.. WrappedTherapyMath.Capped(steady, SteadyCurveCount).Select(m => m.Curve)]);
    }

    /// <summary>Null with fewer than <see cref="MinimumPreBoluses"/> pre-bolused meals.</summary>
    public static WrappedPreBolusResult? PreBolus(WrappedMealAnalysis analysis)
    {
        var leads = analysis.Meals.Where(m => m.LeadMinutes.HasValue).Select(m => m.LeadMinutes!.Value).ToList();
        var summary = analysis.Summary;
        if (leads.Count < MinimumPreBoluses || summary.PreBolusPercent is not { } percent || summary.TypicalLeadMinutes is not { } typical)
            return null;
        return new WrappedPreBolusResult(leads.Count, percent, typical, WrappedTherapyMath.Capped(leads, MaxLeads));
    }

    /// <summary>
    /// The walked meals against those with no walk, over the meals on a day with steps whose peak rise is known. Null with
    /// fewer than <see cref="MinimumWalks"/> walked or <see cref="MinimumUnwalked"/> unwalked meals, or when the walked
    /// meals' median rise is not smaller.
    /// </summary>
    public static WrappedWalksResult? Walks(WrappedMealAnalysis analysis)
    {
        var compared = analysis.Meals.Where(m => m.Walked.HasValue && m.PeakRiseMgdl.HasValue).ToList();
        var walked = compared.Where(m => m.Walked == true).ToList();
        var unwalked = compared.Where(m => m.Walked == false).ToList();
        if (walked.Count < MinimumWalks || unwalked.Count < MinimumUnwalked || analysis.Summary.PostMealWalkPercent is not { } percent)
            return null;

        var smaller = WrappedTherapyMath.Median(unwalked.Select(m => m.PeakRiseMgdl!.Value))!.Value
            - WrappedTherapyMath.Median(walked.Select(m => m.PeakRiseMgdl!.Value))!.Value;
        if (smaller <= 0)
            return null;

        var baseline = WrappedTherapyMath.Median(compared.Select(m => m.Curve[0]!.Value))!.Value;
        return new WrappedWalksResult(walked.Count, percent, ScaledRounding.Round(smaller, 1), Profile(walked, baseline), Profile(unwalked, baseline));
    }

    /// <summary>At each point, <paramref name="baseline"/> plus the median rise of <paramref name="meals"/> from their glucose at the meal.</summary>
    private static IReadOnlyList<double?> Profile(IReadOnlyList<WrappedMeal> meals, double baseline) =>
    [
        .. Enumerable.Range(0, CurvePoints).Select(i =>
            WrappedTherapyMath.Median(meals.Where(m => m.Curve[i].HasValue).Select(m => m.Curve[i]!.Value - m.Curve[0]!.Value)) is { } rise
                ? ScaledRounding.Round(baseline + rise, 1)
                : (double?)null),
    ];

    /// <summary>Whether every reading from the meal to <see cref="AfterMealMs"/> after it is in range.</summary>
    private static bool StaysInRange(IReadOnlyList<GlucoseSample> sorted, long meal)
    {
        for (var i = SortedSearch.FirstEndingAfter(sorted, meal - 1, static g => g.Mills); i < sorted.Count && sorted[i].Mills <= meal + AfterMealMs; i++)
        {
            if (sorted[i].Mgdl < SteadyLowMgdl || sorted[i].Mgdl > SteadyHighMgdl)
                return false;
        }
        return true;
    }

    private static double StepsWithin(IReadOnlyList<WrappedStepSample> sorted, long from, long to)
    {
        double steps = 0;
        for (var i = SortedSearch.FirstEndingAfter(sorted, from - 1, static s => s.Mills); i < sorted.Count && sorted[i].Mills < to; i++)
            steps += sorted[i].Steps;
        return steps;
    }
}
