using System.Text.Json.Serialization;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MealHabitsParameters : ReportDatasetParameters
{
    public const string Name = "meal_habits";
}

/// <summary>
/// How the range's meals went: the share that stayed steady, the share pre-bolused and the share followed by a walk, as
/// the year in review counts them (<see cref="WrappedMeals.Analyse"/>). A meal is a carb entry, those at one instant one
/// meal.
/// </summary>
/// <remarks>
/// Each share needs its own records: steady meals the glucose readings (<see cref="Scope.GlucoseRead"/>), walks the
/// steps (<see cref="Scope.StepCountRead"/>). Without the scope the share is left out and nothing is read for it. The
/// readings, boluses and carbs are read through the run's cache over the range itself, so a meal in the last three hours
/// of the range has too few readings to be judged, and a bolus before the range pairs with no meal.
/// </remarks>
internal sealed class MealHabitsDataset : ReportDataset<MealHabitsParameters>
{
    /// <summary>The coverage of every meal share: a day with no carb entry has no meal to judge.</summary>
    internal const string CoverageField = "mealDaysPercent";

    internal const string SteadyField = "steadyMealPercent";

    internal const string PreBolusField = "preBolusPercent";

    internal const string LeadField = "preBolusLeadMinutes";

    internal const string WalkField = "postMealWalkPercent";

    private static readonly ReportFlagFact MealFact = new(ReportFlagFactKind.Period, ReportRangeFamily.None, CoverageField);

    public override string Label => "Meal habits";

    public override string Description => "How meals went: steady glucose after them, a bolus before them and a walk after them.";

    public override string RequiredScope => Scope.TreatmentsRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("meals", "Meals", ReportFieldKind.Number, "meals",
            "The meals in the range: carb entries, with the entries at one time counted as one meal."),
        new(CoverageField, "Days with meals", ReportFieldKind.Percent, "%",
            "The local days with a carb entry, as a percent of the range's length in days, at most 100.")
            { FlagFact = ReportFlagFact.Period },
        new(SteadyField, "Steady meals", ReportFieldKind.Percent, "%",
            "Of the meals with readings for at least 80% of the 3 hours after them, the percent whose glucose stayed "
            + "from 70 to 180 mg/dL for all 3 hours.", Scope.GlucoseRead)
            { FlagFact = MealFact },
        new(PreBolusField, "Pre-bolused meals", ReportFieldKind.Percent, "%",
            "Of the meals with a bolus, the percent whose first bolus came 5 to 60 minutes before the carbs.")
            { FlagFact = MealFact },
        new(LeadField, "Pre-bolus lead", ReportFieldKind.Number, "min",
            "The median time from the bolus to the carbs, over the pre-bolused meals."),
        new(WalkField, "Meals with a walk after", ReportFieldKind.Percent, "%",
            "Of the meals on a local day with steps recorded through the day, the percent followed by 1,000 steps or more in "
            + "the 90 minutes after them. A total for the whole day does not count.", Scope.StepCountRead)
            { FlagFact = MealFact },
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [];

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    public override int PointBudget => 1;

    public override async Task<ReportDatasetOutput> RunAsync(MealHabitsParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var omitted = ReportOmittedField.Of(Fields, request);
        IReadOnlyList<SensorGlucose> glucose = request.HasScope(Scope.GlucoseRead) ? await request.Cache.GlucoseAsync(request, cancellationToken) : [];
        var records = await request.Cache.InsulinAsync(request, cancellationToken);
        var placed = await HealthDays.ZoneAsync(request, cancellationToken);
        var zone = placed ?? TimeZoneInfo.Utc;
        IReadOnlyList<WrappedStepSample> steps = [];
        if (request.HasScope(Scope.StepCountRead))
        {
            var read = (await request.Services.GetRequiredService<IStepCountService>().GetStepCountsByDateRangeAsync(
                request.From.UtcDateTime, request.To.UtcDateTime, cancellationToken: cancellationToken)).ToList();
            if (read.Count > 0)
                request.ReadLog.Record(ReportReadCategory.StepCount, read.Count);
            steps = [.. WrappedTherapyRecords.StepsOf(read, zone)];
        }

        var analysis = WrappedMeals.Analyse(
            glucose.Select(g => new GlucoseSample(g.Mills, g.Mgdl)),
            records.Carbs.Select(WrappedTherapyRecords.CarbOf),
            records.Insulin.ManualBoluses.Select(WrappedTherapyRecords.DoseOf),
            steps,
            zone,
            request.From.ToUnixTimeMilliseconds(),
            request.To.ToUnixTimeMilliseconds());

        var row = Row(analysis, zone, request);
        foreach (var field in omitted)
            row[field.Field] = null;

        var window = ReportFacts.Window(request.From, request.To, request.Clock);
        return new ReportDatasetOutput
        {
            Rows = [row],
            Summary = Summarise(row, window, placed is null, omitted, request.UseMmol),
            Facts = FactsOf(row),
            Sentence = analysis.Meals.Count == 0
                ? "No meals in this period."
                : "How the meals went: steady glucose after them, a bolus before them and a walk after them.",
            Context = $"{window}. {ReportFacts.Plural(analysis.Meals.Count, "meal")}.",
            Omitted = omitted,
        };
    }

    internal static Dictionary<string, object?> Row(WrappedMealAnalysis analysis, TimeZoneInfo zone, ReportDatasetRequest request)
    {
        var summary = analysis.Summary;
        var days = analysis.Meals.Select(m => LocalSlotBinning.LocalDay(m.Mills, zone)).Distinct().Count();
        return new Dictionary<string, object?>
        {
            ["meals"] = (double)summary.Meals,
            [CoverageField] = days == 0 ? null : HealthDays.Percent(days, HealthDays.Of(request)),
            [SteadyField] = summary.SteadyPercent,
            [PreBolusField] = summary.PreBolusPercent,
            [LeadField] = summary.TypicalLeadMinutes is { } lead ? (double)lead : null,
            [WalkField] = summary.PostMealWalkPercent,
        };
    }

    private static IReadOnlyList<ReportFact> FactsOf(IReadOnlyDictionary<string, object?> row)
    {
        var facts = new List<ReportFact>();
        if (row[SteadyField] is double steady)
            facts.Add(ReportFacts.Percent("Steady meals", steady).Of(SteadyField));
        if (row[PreBolusField] is double preBolus)
            facts.Add(ReportFacts.Percent("Pre-bolused meals", preBolus, row[LeadField] is double lead ? ReportText.Of($"typical lead {new ReportNumber(lead)} min") : null)
                .Of(PreBolusField));
        if (row[WalkField] is double walk)
            facts.Add(ReportFacts.Percent("Meals with a walk after", walk).Of(WalkField));
        return facts;
    }

    internal static string Summarise(IReadOnlyDictionary<string, object?> row, string window, bool utcDays, IReadOnlyList<ReportOmittedField> omitted, bool useMmol)
    {
        var lines = new List<string> { $"Meal habits from {window}." };
        if (row["meals"] is not double meals || meals == 0)
        {
            lines.Add("No meals in this period.");
            return string.Join('\n', lines);
        }

        lines.Add(row[CoverageField] is double days
            ? $"{ReportFacts.Plural((int)meals, "meal")}, on {ReportFacts.Number(days)}% of the days."
            : $"{ReportFacts.Plural((int)meals, "meal")}.");
        if (row[SteadyField] is double steady)
            lines.Add($"Steady meals: {ReportFacts.Number(steady)}% stayed from {GlucoseSummary.Format(WrappedMeals.SteadyLowMgdl, useMmol)} to {GlucoseSummary.Format(WrappedMeals.SteadyHighMgdl, useMmol)} {ReportFacts.GlucoseUnit(useMmol)} for 3 hours.");
        if (row[PreBolusField] is double preBolus)
            lines.Add(row[LeadField] is double lead
                ? $"Pre-bolused meals: {ReportFacts.Number(preBolus)}% of the meals with a bolus, typically {ReportFacts.Number(lead)} minutes before."
                : $"Pre-bolused meals: {ReportFacts.Number(preBolus)}% of the meals with a bolus.");
        if (row[WalkField] is double walk)
            lines.Add($"Meals with a walk after: {ReportFacts.Number(walk)}% of the meals on a day with steps recorded through the day.");
        if (utcDays)
            lines.Add(HealthDays.UtcDaysLine);
        if (omitted.Count > 0)
            lines.Add(ReportOmittedField.Line(omitted.Select(o => o.Field)));
        return string.Join('\n', lines);
    }
}
