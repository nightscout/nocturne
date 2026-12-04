using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;

namespace Nocturne.Core.Clinical.Wrapped;

/// <param name="Doses">Manual boluses.</param>
/// <param name="Meals">Meals: carb entries, those at one instant counted once (<see cref="EventAnchors.Meals"/>).</param>
public sealed record WrappedDecisionsResult(int Doses, int Meals);

/// <param name="Grams">The carb amount entered most often, whole grams.</param>
/// <param name="Times">How many entries were that amount.</param>
/// <param name="Amounts">Every entry's amount in whole grams, in time order, at most <see cref="WrappedTherapyCounts.MaxHabitValues"/>.</param>
/// <param name="Total">The entries <paramref name="Amounts"/> was thinned from.</param>
public sealed record WrappedCarbNumberResult(double Grams, int Times, IReadOnlyList<double> Amounts, int Total);

/// <param name="Units">The manual bolus size given most often, rounded as <see cref="WrappedTherapyCounts.BolusStepsPerUnit"/> says.</param>
/// <param name="Times">How many manual boluses were that size.</param>
/// <param name="Sizes">Every manual bolus size, rounded the same, in time order, at most <see cref="WrappedTherapyCounts.MaxHabitValues"/>.</param>
/// <param name="Total">The manual boluses <paramref name="Sizes"/> was thinned from.</param>
public sealed record WrappedSignatureBolusResult(double Units, int Times, IReadOnlyList<double> Sizes, int Total);

/// <param name="Units">All insulin delivered in the window, whole units.</param>
/// <param name="Millilitres">That insulin as U-100 liquid.</param>
public sealed record WrappedTeacupResult(double Units, double Millilitres);

/// <summary>Counts of what the person did: doses, meals, their usual carb amount and bolus size, and all the insulin of the year.</summary>
public static class WrappedTherapyCounts
{
    public const int MinimumDoses = 50;

    public const int MinimumHabitTimes = 20;

    public const int MaxHabitValues = 1500;

    /// <summary>
    /// A bolus size is rounded to one over this, 0.05 U, the finest step most pumps deliver, so 2.48 U and 2.5 U are one
    /// habit.
    /// </summary>
    public const int BolusStepsPerUnit = 20;

    public const int MinimumTeacupUnits = 100;

    /// <summary>Units of U-100 insulin in one millilitre.</summary>
    public const double UnitsPerMillilitre = 100;

    /// <summary>Null with fewer than <see cref="MinimumDoses"/> manual boluses.</summary>
    public static WrappedDecisionsResult? Decisions(IEnumerable<InsulinDose> doses, IEnumerable<CarbEvent> carbs, long from, long to)
    {
        var manual = doses.Count(d => !d.Automatic && d.Units > 0 && d.Mills >= from && d.Mills < to);
        var meals = EventAnchors.Meals(carbs).Count(m => m.Mills >= from && m.Mills < to);
        return manual >= MinimumDoses ? new WrappedDecisionsResult(manual, meals) : null;
    }

    /// <summary>Each carb entry's amount, whole grams; null when the commonest comes fewer than <see cref="MinimumHabitTimes"/> times.</summary>
    public static WrappedCarbNumberResult? CarbNumber(IEnumerable<CarbEvent> carbs, long from, long to)
    {
        List<double> amounts =
        [
            .. carbs.Where(c => c.Grams > 0 && c.Mills >= from && c.Mills < to)
                .OrderBy(c => c.Mills)
                .Select(c => Math.Round(c.Grams, MidpointRounding.AwayFromZero)),
        ];
        return WrappedTherapyMath.Mode(amounts) is { } mode && mode.Times >= MinimumHabitTimes
            ? new WrappedCarbNumberResult(mode.Value, mode.Times, WrappedTherapyMath.Capped(amounts, MaxHabitValues), amounts.Count)
            : null;
    }

    /// <summary>Each manual bolus rounded as <see cref="BolusStepsPerUnit"/> says; null when the commonest comes fewer than <see cref="MinimumHabitTimes"/> times.</summary>
    public static WrappedSignatureBolusResult? SignatureBolus(IEnumerable<InsulinDose> doses, long from, long to)
    {
        List<double> sizes =
        [
            .. doses.Where(d => !d.Automatic && d.Units > 0 && d.Mills >= from && d.Mills < to)
                .OrderBy(d => d.Mills)
                .Select(d => Math.Round(d.Units * BolusStepsPerUnit, MidpointRounding.AwayFromZero) / BolusStepsPerUnit)
                .Where(u => u > 0),
        ];
        return WrappedTherapyMath.Mode(sizes) is { } mode && mode.Times >= MinimumHabitTimes
            ? new WrappedSignatureBolusResult(mode.Value, mode.Times, WrappedTherapyMath.Capped(sizes, MaxHabitValues), sizes.Count)
            : null;
    }

    /// <summary>
    /// Basal delivered where it is known (<see cref="BasalPiece.Delivered"/>), every bolus and every long-acting injection
    /// in <c>[from, to)</c>. Null under <see cref="MinimumTeacupUnits"/>.
    /// </summary>
    public static WrappedTeacupResult? Teacup(NetInsulinAboveSchedule insulin, IEnumerable<InsulinDose> basalInjections, long from, long to)
    {
        double units = 0;
        foreach (var piece in insulin.Pieces)
        {
            var ms = Math.Min(to, piece.End) - Math.Max(from, piece.Start);
            if (ms > 0 && piece.Delivered is { } rate)
                units += rate * ms / LocalSlotBinning.HourMs;
        }
        units += insulin.Doses.Concat(basalInjections).Where(d => d.Units > 0 && d.Mills >= from && d.Mills < to).Sum(d => d.Units);
        if (units < MinimumTeacupUnits)
            return null;
        return new WrappedTeacupResult(ScaledRounding.Round(units, 0), ScaledRounding.Round(units / UnitsPerMillilitre, 1));
    }
}
