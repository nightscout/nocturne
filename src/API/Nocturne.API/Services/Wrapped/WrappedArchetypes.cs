using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Services.Wrapped;

/// <summary>
/// Picks the year's archetype from the glucose summary, the meal summary and growth: each archetype scores how far
/// the person stands out on its figure, in percentage points, and the highest score wins (the earlier archetype on a
/// tie). Only a score above zero qualifies, so an archetype never names a strength that is the person's weakness
/// (a Steady Hand needs CV below <see cref="StableCvPercent"/>); with none, there is no archetype.
/// </summary>
public static class WrappedArchetypes
{
    /// <summary>The CV, percent, below which glucose counts as stable (international consensus).</summary>
    public const double StableCvPercent = 36;

    /// <summary>How much a point of CV below <see cref="StableCvPercent"/> weighs against a point of time in range.</summary>
    public const double CvWeight = 1.5;

    /// <summary>The pre-bolus share a Planner beats; half a point of score per point above it.</summary>
    public const double TypicalPreBolusPercent = 40;

    /// <summary>The post-meal walk share a Walker beats; half a point of score per point above it.</summary>
    public const double TypicalWalkPercent = 30;

    public const double HabitWeight = 0.5;

    /// <summary>Meals a habit archetype needs.</summary>
    public const int MinimumMeals = 50;

    /// <summary>Whole nights a Night Owl needs.</summary>
    public const int MinimumNights = 14;

    public const int MaxTraits = 3;

    public static WrappedArchetypePayload? Pick(
        GlucoseYearSummary? summary, WrappedMealSummary? meals, IReadOnlyList<GrowthFact> growth)
    {
        if (summary is null)
            return null;

        var qualifying = Scores(summary, meals, growth).Where(s => s.Score > 0).ToList();
        if (qualifying.Count == 0)
            return null;
        var archetype = qualifying.OrderByDescending(s => s.Score).ThenBy(s => s.Archetype).First().Archetype;
        return new WrappedArchetypePayload(archetype, Traits(archetype, summary, meals, growth));
    }

    internal static List<(WrappedArchetype Archetype, double Score)> Scores(
        GlucoseYearSummary summary, WrappedMealSummary? meals, IReadOnlyList<GrowthFact> growth)
    {
        var scores = new List<(WrappedArchetype, double)>();
        if (summary.NightTirPercent is { } night && summary.Nights >= MinimumNights)
            scores.Add((WrappedArchetype.NightOwl, night - summary.TirPercent));
        if (summary.MorningTirPercent is { } morning)
            scores.Add((WrappedArchetype.EarlyBird, morning - summary.TirPercent));
        if (summary is { WeekendTirPercent: { } weekend, WeekdayTirPercent: { } weekday })
            scores.Add((WrappedArchetype.WeekendRider, weekend - weekday));
        scores.Add((WrappedArchetype.SteadyHand, (StableCvPercent - summary.CvPercent) * CvWeight));
        if (meals is { Meals: >= MinimumMeals, PreBolusPercent: { } preBolus })
            scores.Add((WrappedArchetype.Planner, (preBolus - TypicalPreBolusPercent) * HabitWeight));
        if (meals is { Meals: >= MinimumMeals, PostMealWalkPercent: { } walks })
            scores.Add((WrappedArchetype.Walker, (walks - TypicalWalkPercent) * HabitWeight));
        if (TimeInRangeGrowth(growth) is { } climb)
            scores.Add((WrappedArchetype.Climber, climb.To - climb.From));
        return scores;
    }

    private static GrowthFact? TimeInRangeGrowth(IReadOnlyList<GrowthFact> growth) =>
        growth.FirstOrDefault(g => g.Figure == GrowthFigure.TimeInRange);

    private static List<WrappedTrait> Traits(
        WrappedArchetype archetype, GlucoseYearSummary summary, WrappedMealSummary? meals, IReadOnlyList<GrowthFact> growth)
    {
        double? quietNights = summary.Nights > 0 ? 100.0 * summary.NightsInRange / summary.Nights : null;
        var climb = TimeInRangeGrowth(growth);
        (WrappedTraitId Id, double? Value, int Digits)[] candidates = archetype switch
        {
            WrappedArchetype.NightOwl =>
                [(WrappedTraitId.NightTir, summary.NightTirPercent, 0), (WrappedTraitId.QuietNights, quietNights, 0), (WrappedTraitId.CalmestHour, summary.CalmestHour, 0)],
            WrappedArchetype.EarlyBird =>
                [(WrappedTraitId.MorningTir, summary.MorningTirPercent, 0), (WrappedTraitId.Tir, summary.TirPercent, 0), (WrappedTraitId.CalmestHour, summary.CalmestHour, 0)],
            WrappedArchetype.WeekendRider =>
                [(WrappedTraitId.WeekendTir, summary.WeekendTirPercent, 0), (WrappedTraitId.WeekdayTir, summary.WeekdayTirPercent, 0), (WrappedTraitId.Tir, summary.TirPercent, 0)],
            WrappedArchetype.Planner =>
                [(WrappedTraitId.PreBolusPercent, meals?.PreBolusPercent, 0), (WrappedTraitId.LeadMinutes, meals?.TypicalLeadMinutes, 0), (WrappedTraitId.SteadyMealPercent, meals?.SteadyPercent, 0)],
            WrappedArchetype.Walker =>
                [(WrappedTraitId.WalkPercent, meals?.PostMealWalkPercent, 0), (WrappedTraitId.SteadyMealPercent, meals?.SteadyPercent, 0), (WrappedTraitId.Tir, summary.TirPercent, 0)],
            WrappedArchetype.Climber =>
                [(WrappedTraitId.TirFrom, climb?.From, 0), (WrappedTraitId.TirTo, climb?.To, 0), (WrappedTraitId.Tir, summary.TirPercent, 0)],
            _ =>
                [(WrappedTraitId.Cv, summary.CvPercent, 1), (WrappedTraitId.Tir, summary.TirPercent, 0), (WrappedTraitId.Gmi, summary.GmiPercent, 1)],
        };
        return [.. candidates
            .Where(c => c.Value.HasValue)
            .Take(MaxTraits)
            .Select(c => new WrappedTrait(c.Id, ScaledRounding.Round(c.Value!.Value, c.Digits, MidpointRounding.AwayFromZero)))];
    }
}
