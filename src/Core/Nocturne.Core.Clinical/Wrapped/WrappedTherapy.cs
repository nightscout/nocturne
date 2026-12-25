using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>Steps a step record counted, at its instant.</summary>
/// <param name="IsDayTotal">Whether the instant only names the day the steps are of (<see cref="DailyStepTotals"/>).</param>
public readonly record struct WrappedStepSample(long Mills, double Steps, bool IsDayTotal = false);

/// <summary>The records the therapy and meal facts of a year in review are computed from, over <c>[From, To)</c>.</summary>
public sealed record WrappedTherapyInputs
{
    public required TimeZoneInfo Zone { get; init; }

    public required long From { get; init; }

    public required long To { get; init; }

    /// <summary>
    /// Canonical readings in any order, read to <see cref="WrappedMeals.AfterMealMs"/> past <see cref="To"/> so a meal at
    /// the end has its three hours.
    /// </summary>
    public IReadOnlyList<GlucoseSample> Glucose { get; init; } = [];

    /// <summary>Carb entries (<see cref="WrappedTherapyRecords.CarbOf"/>).</summary>
    public IReadOnlyList<CarbEvent> Carbs { get; init; } = [];

    /// <summary>Boluses (<see cref="WrappedTherapyRecords.DoseOf"/>), read from <see cref="EventAnchors.BolusBeforeMealMs"/> before <see cref="From"/>.</summary>
    public IReadOnlyList<InsulinDose> Doses { get; init; } = [];

    /// <summary>Long-acting injections, counted only in the year's total insulin.</summary>
    public IReadOnlyList<InsulinDose> BasalInjections { get; init; } = [];

    /// <summary>The temp basal records the pump or the AID system uploaded, as stored.</summary>
    public IReadOnlyList<TempBasal> TempBasals { get; init; } = [];

    /// <summary>The pump's suspensions, read as no delivery wherever no temp basal covers them.</summary>
    public PumpSuspensions Suspensions { get; init; } = PumpSuspensions.None;

    /// <summary>
    /// Whether <see cref="TempBasals"/> and <see cref="BasalInjections"/> hold all the basal delivered: false when the
    /// schedule over the time the records leave to it is not known. Shared work is then left out rather than split
    /// wrongly, as it is when <see cref="WrappedLoop.AlgorithmTempsMissing"/>. The teacup is kept: it totals the insulin
    /// that is known, and is a playful figure, not a split between the person and the loop.
    /// </summary>
    public bool BasalComplete { get; init; } = true;

    /// <summary>
    /// Device events, read from <see cref="EventAnchors.SensorSessionMergeMs"/> before <see cref="From"/>, so a new sensor
    /// is merged with the record of it just before the window.
    /// </summary>
    public IReadOnlyList<DeviceEvent> DeviceEvents { get; init; } = [];

    /// <summary>Step records (<see cref="WrappedTherapyRecords.StepsOf"/>).</summary>
    public IReadOnlyList<WrappedStepSample> Steps { get; init; } = [];
}

/// <summary>Turns stored records into the inputs of <see cref="WrappedTherapy"/>, classified as Loop Analysis classifies them.</summary>
public static class WrappedTherapyRecords
{
    /// <summary>A bolus is automatic when the algorithm gave it (<see cref="BolusKind.Algorithm"/>).</summary>
    public static InsulinDose DoseOf(Bolus bolus) =>
        new(bolus.Mills, bolus.Insulin, bolus.Kind == BolusKind.Algorithm, bolus.CorrelationId);

    public static CarbEvent CarbOf(CarbIntake carbs) => new(carbs.Mills, carbs.Carbs, carbs.CorrelationId);

    /// <summary>
    /// The step records with steps, without those that may be a running counter, which the steps report leaves out
    /// (<see cref="StepCount.IsPossibleRunningTotal"/>).
    /// </summary>
    public static IEnumerable<WrappedStepSample> StepsOf(IReadOnlyCollection<StepCount> records, TimeZoneInfo zone)
    {
        var dayTotals = DailyStepTotals.Of(records, zone);
        return records
            .Where(r => r.Metric > 0 && !r.IsPossibleRunningTotal())
            .Select(r => new WrappedStepSample(r.Mills, r.Metric, dayTotals.Contains(r)));
    }
}

/// <summary>Every therapy and meal fact of a year in review; null where the person does not qualify.</summary>
public sealed record WrappedTherapyResults(
    WrappedKitResult? Kit,
    WrappedDecisionsResult? Decisions,
    WrappedLoopResult? Loop,
    WrappedSharedWorkResult? SharedWork,
    WrappedBusyNightResult? BusyNight,
    WrappedSteadyMealsResult? SteadyMeals,
    WrappedPreBolusResult? PreBolus,
    WrappedWalksResult? Walks,
    WrappedCarbNumberResult? CarbNumber,
    WrappedSignatureBolusResult? SignatureBolus,
    WrappedTeacupResult? Teacup,
    WrappedMealSummary Meals);

/// <summary>Runs every therapy and meal calculator over one set of inputs.</summary>
public static class WrappedTherapy
{
    public static WrappedTherapyResults Calculate(WrappedTherapyInputs inputs)
    {
        var insulin = WrappedInsulin.Build(inputs.TempBasals, inputs.Doses, inputs.To, inputs.Suspensions);
        var meals = WrappedMeals.Analyse(inputs.Glucose, inputs.Carbs, inputs.Doses, inputs.Steps, inputs.Zone, inputs.From, inputs.To);
        var basalComplete = inputs.BasalComplete
            && !WrappedLoop.AlgorithmTempsMissing(inputs.TempBasals, inputs.Doses, inputs.From, inputs.To);
        return new WrappedTherapyResults(
            WrappedKit.Calculate(inputs.DeviceEvents, inputs.From, inputs.To),
            WrappedTherapyCounts.Decisions(inputs.Doses, inputs.Carbs, inputs.From, inputs.To),
            WrappedLoop.Loop(inputs.TempBasals, insulin, inputs.Glucose, inputs.Carbs, inputs.From, inputs.To),
            basalComplete ? WrappedLoop.SharedWork(insulin, inputs.Zone, inputs.From, inputs.To) : null,
            WrappedLoop.BusyNight(inputs.TempBasals, inputs.Doses, inputs.Glucose, inputs.Zone, inputs.From, inputs.To),
            WrappedMeals.SteadyMeals(meals),
            WrappedMeals.PreBolus(meals),
            WrappedMeals.Walks(meals),
            WrappedTherapyCounts.CarbNumber(inputs.Carbs, inputs.From, inputs.To),
            WrappedTherapyCounts.SignatureBolus(inputs.Doses, inputs.From, inputs.To),
            WrappedTherapyCounts.Teacup(insulin, inputs.BasalInjections, inputs.From, inputs.To),
            meals.Summary);
    }
}

/// <summary>Arithmetic the therapy calculators share.</summary>
internal static class WrappedTherapyMath
{
    /// <summary>How far from a trace's point a reading may be and still stand for it.</summary>
    public const long SampleToleranceMs = 5 * LocalSlotBinning.MinuteMs;

    public const long TraceStepMs = 5 * LocalSlotBinning.MinuteMs;

    /// <summary>The readings with a value, in time order.</summary>
    public static GlucoseSample[] Readings(IEnumerable<GlucoseSample> glucose) =>
        [.. glucose.Where(g => GlucoseStatistics.IsReading(g.Mgdl)).OrderBy(g => g.Mills)];

    /// <summary>
    /// <paramref name="count"/> points <see cref="TraceStepMs"/> apart from <paramref name="start"/>: each the reading
    /// nearest it within <see cref="SampleToleranceMs"/>, else null.
    /// </summary>
    public static double?[] Trace(IReadOnlyList<GlucoseSample> sorted, long start, int count)
    {
        var trace = new double?[count];
        for (var i = 0; i < count; i++)
            trace[i] = Nearest(sorted, start + i * TraceStepMs, SampleToleranceMs);
        return trace;
    }

    /// <summary>The value of the reading nearest <paramref name="at"/> within <paramref name="toleranceMs"/>, the earlier on a tie.</summary>
    public static double? Nearest(IReadOnlyList<GlucoseSample> sorted, long at, long toleranceMs)
    {
        var i = SortedSearch.FirstEndingAfter(sorted, at - toleranceMs - 1, static g => g.Mills);
        GlucoseSample? best = null;
        for (; i < sorted.Count && sorted[i].Mills <= at + toleranceMs; i++)
        {
            if (best is not { } b || Math.Abs(sorted[i].Mills - at) < Math.Abs(b.Mills - at))
                best = sorted[i];
        }
        return best?.Mgdl;
    }

    public static double Coverage(IReadOnlyList<double?> trace) =>
        trace.Count == 0 ? 0 : trace.Count(v => v.HasValue) / (double)trace.Count;

    public static double? Median(IEnumerable<double> values)
    {
        var sorted = GlucoseStatistics.Ascending(values);
        return sorted.Length == 0 ? null : GlucoseStatistics.Median(sorted);
    }

    /// <summary><paramref name="part"/> as a percent of <paramref name="whole"/> to one place; null for no whole.</summary>
    public static double? Percent(double part, double whole) =>
        whole > 0 ? ScaledRounding.Round(part * 100 / whole, 1) : null;

    /// <summary>At most <paramref name="max"/> of <paramref name="items"/>, evenly spaced through them, in their order.</summary>
    public static IReadOnlyList<T> Capped<T>(IReadOnlyList<T> items, int max)
    {
        if (items.Count <= max)
            return items;
        var kept = new T[max];
        for (var i = 0; i < max; i++)
            kept[i] = items[(int)((long)i * items.Count / max)];
        return kept;
    }

    /// <summary>The most common of <paramref name="values"/> and how often it comes; the smaller on a tie; null for none.</summary>
    public static (double Value, int Times)? Mode(IEnumerable<double> values)
    {
        (double Value, int Times)? best = null;
        foreach (var group in values.GroupBy(v => v))
        {
            var times = group.Count();
            if (best is not { } b || times > b.Times || (times == b.Times && group.Key < b.Value))
                best = (group.Key, times);
        }
        return best;
    }
}
