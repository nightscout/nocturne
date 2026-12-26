using System.Globalization;
using System.Text;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.API.Reports.Datasets.LoopAnalysisDatasetRun;

namespace Nocturne.API.Reports.Datasets;

/// <summary>
/// The Meals &amp; events page (<c>GET /api/v4/loop-analysis/event-response</c>) as a dataset: the
/// cohorts become the endpoint's <see cref="EventResponseQuery"/>, so the definition, its narrowing
/// for the caller and the calculation are the endpoint's own. Drawn as <c>range_bands</c> its rows
/// are each cohort's five-minute slots from the event; drawn as <c>table</c>, each event.
/// </summary>
internal sealed class EventResponseDataset : ReportDataset<EventResponseParameters>
{
    /// <summary>The most events a table carries; the summary counts every one.</summary>
    public const int MaxEvents = 2000;

    /// <summary>
    /// Each group's hue, by its number from 1, in the order the event curves draw groups in (the
    /// charts' cohort hues), so a group reads the same in every chart of it. The palette has five chart
    /// hues, so group 6 takes group 1's.
    /// </summary>
    internal static readonly IReadOnlyList<ChartColor> GroupHues =
        [ChartColor.Profile, ChartColor.Chart3, ChartColor.Override, ChartColor.Chart4, ChartColor.Chart5];

    internal static ChartColor GroupHue(int group) => GroupHues[(group - 1) % GroupHues.Count];

    public override string Label => "Meals and events";

    public override string Description => "Glucose after meals and other events, in up to six groups that you filter.";

    public override string RequiredScope => Scope.GlucoseRead;

    private static readonly IReadOnlyList<ReportField> SlotFields =
    [
        new("series", "Series", ReportFieldKind.Category, null, "The cohort and range the row belongs to, as a label."),
        new("cohort", "Cohort", ReportFieldKind.Number, null, "The cohort's number, 1 to 6, in the order the cohorts were sent.", Companion: true),
        new("range", "Range", ReportFieldKind.Category, null, "primary, or comparison for the comparison range.", Companion: true),
        new("minute", "Minutes from event", ReportFieldKind.Offset, "min", "Start of the five-minute slot, minutes from the event; negative before it."),
        new("glucoseP10", "Glucose P10", ReportFieldKind.Number, ReportField.GlucoseUnit, "10th percentile of glucose across the cohort's events in the slot.", WordField: ReportField.SensorRangeWordOf("glucoseP10"), Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("glucoseP25", "Glucose P25", ReportFieldKind.Number, ReportField.GlucoseUnit, "25th percentile of glucose.", WordField: ReportField.SensorRangeWordOf("glucoseP25"), Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("glucoseP50", "Glucose median", ReportFieldKind.Number, ReportField.GlucoseUnit, "Median glucose.", WordField: ReportField.SensorRangeWordOf("glucoseP50"), Color: ChartColor.GlucoseInRange, GlucoseScale: true, Aggregate: ReportAggregate.Mean),
        new("glucoseP75", "Glucose P75", ReportFieldKind.Number, ReportField.GlucoseUnit, "75th percentile of glucose.", WordField: ReportField.SensorRangeWordOf("glucoseP75"), Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("glucoseP90", "Glucose P90", ReportFieldKind.Number, ReportField.GlucoseUnit, "90th percentile of glucose.", WordField: ReportField.SensorRangeWordOf("glucoseP90"), Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("deltaP10", "Change P10", ReportFieldKind.Number, ReportField.GlucoseUnit, "10th percentile of glucose minus the glucose at the event. The changes are estimates in events in which the sensor showed LOW or HIGH.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("deltaP25", "Change P25", ReportFieldKind.Number, ReportField.GlucoseUnit, "25th percentile of the change from the event.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("deltaP50", "Change median", ReportFieldKind.Number, ReportField.GlucoseUnit, "Median change from the event.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("deltaP75", "Change P75", ReportFieldKind.Number, ReportField.GlucoseUnit, "75th percentile of the change from the event.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("deltaP90", "Change P90", ReportFieldKind.Number, ReportField.GlucoseUnit, "90th percentile of the change from the event.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("iobP50", "IOB median", ReportFieldKind.Number, "U", "Median insulin on board.", Scope.TreatmentsRead, ChartColor.InsulinBolus, Aggregate: ReportAggregate.Mean),
        new("cobP50", "COB median", ReportFieldKind.Number, "g", "Median carbs on board.", Scope.TreatmentsRead, ChartColor.Carbs, Aggregate: ReportAggregate.Mean),
        new("netLoopCorrectionP50", "Net loop correction median", ReportFieldKind.Number, "U/h",
            "Median of the algorithm's temp basal above schedule plus its automatic boluses.", Scope.TreatmentsRead, ChartColor.InsulinBasal, Aggregate: ReportAggregate.Mean,
            Setting: ReportSetting.ProfileRelative),
        new("events", "Events", ReportFieldKind.Number, null, "Events with a glucose value in the slot.", Aggregate: ReportAggregate.Sum),
        new(ReportField.SentenceField, "Sentence", ReportFieldKind.Category, null,
            "One sentence that states the slot's glucose figures for its cohort; the chart shows it for the slot under the pointer.", Companion: true),
    ];

    private static readonly IReadOnlyList<ReportField> EventFields =
    [
        new("at", "Time", ReportFieldKind.Time, null, "When the event was, Unix milliseconds."),
        new("anchor", "Event", ReportFieldKind.Category, null, "The event kind: Meal, CorrectionBolus, SensorStart, and so on."),
        new("grams", "Carbs", ReportFieldKind.Number, "g", "A meal's carbs."),
        new("cohorts", "Cohorts", ReportFieldKind.Category, null, "The cohorts that counted the event, by number."),
        new("startGlucose", "Start glucose", ReportFieldKind.Number, ReportField.GlucoseUnit, "The reading nearest the event, within 5 minutes.", WordField: ReportField.SensorRangeWordOf("startGlucose")),
        new("peakRise", "Peak rise", ReportFieldKind.Number, ReportField.GlucoseUnit, "Rise events: the highest reading after the event minus the start. An estimate when the sensor showed LOW or HIGH at either; the summary then says about."),
        new("minutesToPeak", "Time to peak", ReportFieldKind.Number, "min", "Rise events: minutes from the event to the peak."),
        new("minutesBackToStart", "Back to start", ReportFieldKind.Number, "min",
            "Rise events: minutes until glucose came back near the start; empty when it had not by the window's end."),
        new("drop", "Drop", ReportFieldKind.Number, ReportField.GlucoseUnit, "Fall events: the start minus the reading at the window's end. An estimate when the sensor showed LOW or HIGH at either; the summary then says about."),
        new("nadir", "Lowest", ReportFieldKind.Number, ReportField.GlucoseUnit, "Fall events: the lowest reading after the event.", WordField: ReportField.SensorRangeWordOf("nadir")),
        new("minutesToNadir", "Time to lowest", ReportFieldKind.Number, "min", "Fall events: minutes from the event to the lowest reading."),
        new("netInsulin", "Net insulin", ReportFieldKind.Number, "U", "Insulin above the basal schedule over the window.", Scope.TreatmentsRead,
            Setting: ReportSetting.ProfileRelative),
        new("gramsPerUnit", "Carbs per unit", ReportFieldKind.Number, "g/U",
            "An isolated meal's carbs over its net insulin.", Scope.TreatmentsRead, Setting: ReportSetting.ProfileRelative),
        new("summary", "Summary", ReportFieldKind.Category, null, "One sentence that states what the event's figures show."),
    ];

    public override IReadOnlyList<ReportField> Fields { get; } = [.. SlotFields, .. EventFields];

    public override IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) =>
        kind == ReportPanelKind.Table ? EventFields : SlotFields;

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark switch
    {
        ReportMark.Band => new ReportLayerBindings
        {
            X = "minute",
            Y = ["glucoseP50"],
            Edges = ["glucoseP10", "glucoseP25", "glucoseP75", "glucoseP90"],
            Series = "series",
        },
        ReportMark.Line => new ReportLayerBindings { X = "minute", Y = ["glucoseP50"], Series = "series" },
        _ => null,
    };

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override int SeriesCount(EventResponseParameters parameters) => parameters.AppliedCohorts.Count;

    public override string? SeriesField => "cohort";

    public override string? SeriesParameter => "cohorts";

    public override IEnumerable<IReadOnlyDictionary<string, object?>> SeriesRows(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, int series) =>
        rows.Where(r => Equals(r.GetValueOrDefault("cohort"), series) && Equals(r.GetValueOrDefault("range"), "primary"));

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Band, ReportMark.Line];

    public override TimeSpan DefaultRange => TimeSpan.FromDays(30);

    public override TimeSpan MaxRange => LoopAnalysisDatasetRun.MaxRange;

    public override int PointBudget => MaxEvents;

    public override IEnumerable<(string Field, string Message)> Validate(EventResponseParameters p)
    {
        if (p.Cohorts is { Count: 0 or > EventResponseParameters.MaxGroups })
            yield return ("cohorts", $"Use 1 to {EventResponseParameters.MaxGroups} groups, or none for every meal.");
        if (!EventResponseDefinition.MinutesBeforeChoices.Contains(p.MinutesBefore))
            yield return ("minutesBefore", $"Send one of: {string.Join(", ", EventResponseDefinition.MinutesBeforeChoices)}.");
        if (!EventResponseDefinition.MinutesAfterChoices.Contains(p.MinutesAfter))
            yield return ("minutesAfter", $"Send one of: {string.Join(", ", EventResponseDefinition.MinutesAfterChoices)}.");
        if (p.ProfileName is { Length: > LoopAnalysisDatasetParameters.MaxProfileNameLength })
            yield return ("profileName", $"Use {LoopAnalysisDatasetParameters.MaxProfileNameLength} characters or fewer.");
        if (p.ComparisonRange is { } comparison)
        {
            if (comparison.To < comparison.From)
                yield return ("comparisonRange.to", "The last day must not be before the first day.");
            if (comparison.From.Year < 2000 || comparison.To.Year > 2999)
                yield return ("comparisonRange", "Send dates from 2000 on.");
        }

        var cohorts = p.Cohorts ?? [];
        if (cohorts.Where(c => c.Others).GroupBy(c => c.Anchor).Any(g => g.Count() > 1))
            yield return ("cohorts", "Only one group of each event can be all others. Turn off all others in the other groups of that event.");
        for (var i = 0; i < cohorts.Count && i < EventResponseParameters.MaxGroups; i++)
        {
            var c = cohorts[i];
            var at = $"cohorts[{i}]";
            var meal = c.Anchor == EventAnchorKind.Meal;
            if (!Enum.IsDefined(c.Anchor))
                yield return ($"{at}.anchor", $"Send one of: {string.Join(", ", Enum.GetNames<EventAnchorKind>())}.");
            if (c.Others && c.IsNarrowed)
                yield return ($"{at}.others", "A group of all others takes no filter or condition of its own. Remove them, or turn off all others.");
            if (c.Others && !cohorts.Where((o, j) => j != i && !o.Others && o.Anchor == c.Anchor).Any())
                yield return ($"{at}.others", "A group of all others needs another group of the same event. Add one, or turn off all others.");
            foreach (var error in Conditions(c, at))
                yield return error;
            if (c.TimeOfDay is { } window && (window.FromMinute is < 0 or > 1439 || window.ToMinute is < 0 or > 1439))
                yield return ($"{at}.timeOfDay", "Send minutes after midnight, 0 to 1439.");
            else if (c.TimeOfDay is { } empty && empty.FromMinute == empty.ToMinute)
                yield return ($"{at}.timeOfDay", "The window starts and ends at the same time, so it holds no events. Use a different end time.");
            if (c.Grams is { } grams)
            {
                if (!meal)
                    yield return ($"{at}.grams", "Only a group of meals has a meal size. Remove the meal size.");
                else if (grams.Min is < 0 or > EventResponseDefinition.MaxGrams || grams.Max is < 0 or > EventResponseDefinition.MaxGrams)
                    yield return ($"{at}.grams", $"Send grams from 0 to {EventResponseDefinition.MaxGrams}.");
            }
            if (c.HasFoodFilter && !meal)
                yield return ($"{at}.foods", "Only a group of meals has foods or a food category. Remove them.");
            if (c.Foods is { Count: 0 or > EventResponseDefinition.MaxFoods })
                yield return ($"{at}.foods", $"Pick 1 to {EventResponseDefinition.MaxFoods} foods, or none for every food.");
            if (c.FoodCategory is { Length: > EventResponseDefinition.MaxFoodCategoryLength })
                yield return ($"{at}.foodCategory", $"Use {EventResponseDefinition.MaxFoodCategoryLength} characters or fewer.");
            if (c.DayOfWeek is { Count: 0 })
                yield return ($"{at}.dayOfWeek", "Pick at least one weekday, or none for every day.");
            if (c.DayOfWeek is { } days && days.Any(d => !Enum.IsDefined(d)))
                yield return ($"{at}.dayOfWeek", "Send weekdays as Mon, Tue, Wed, Thu, Fri, Sat or Sun.");
        }
    }

    /// <summary>The errors in a cohort's conditions on the state at the event.</summary>
    private static IEnumerable<(string Field, string Message)> Conditions(ReportEventCohort c, string at)
    {
        const string order = "Send a lowest that is not above the highest.";
        static bool Outside(double? value, double low, double high) => value is { } v && (v < low || v > high);

        if (c.MinutesSinceMeal is { } since)
        {
            if (Outside(since.Min, 1, EventResponseDefinition.MaxMinutesSinceMeal) || Outside(since.Max, 1, EventResponseDefinition.MaxMinutesSinceMeal))
                yield return ($"{at}.minutesSinceMeal", $"Send minutes from 1 to {EventResponseDefinition.MaxMinutesSinceMeal}.");
            else if (since.Min > since.Max)
                yield return ($"{at}.minutesSinceMeal", order);
        }
        if (c.StartGlucose is { } glucose)
        {
            if (Outside(glucose.Min, 0, ReportStartGlucose.MaxMgdl) || Outside(glucose.Max, 0, ReportStartGlucose.MaxMgdl))
                yield return ($"{at}.startGlucose", $"Send glucose in mg/dL, from 0 to {ReportStartGlucose.MaxMgdl}.");
            else if (glucose.Min > glucose.Max)
                yield return ($"{at}.startGlucose", order);
        }
        if (c.InsulinOnBoard is { } iob)
        {
            if (Outside(iob.Min, ReportInsulinOnBoard.Lowest, ReportInsulinOnBoard.Highest) || Outside(iob.Max, ReportInsulinOnBoard.Lowest, ReportInsulinOnBoard.Highest))
                yield return ($"{at}.insulinOnBoard", string.Create(CultureInfo.InvariantCulture, $"Send units from {ReportInsulinOnBoard.Lowest} to {ReportInsulinOnBoard.Highest}."));
            else if (iob.Min > iob.Max)
                yield return ($"{at}.insulinOnBoard", order);
        }
    }

    /// <summary>
    /// The event groups as computed for a request: the report narrowed for the caller, each shown
    /// group's label and its number as asked, and the notes on the groups left out. <paramref name="Cohorts"/> holds every
    /// asked group with its label, and why it is not shown where it is not.
    /// </summary>
    internal sealed record EventRun(
        EventResponseReport Report,
        IReadOnlyDictionary<int, string> Labels,
        IReadOnlyDictionary<int, int> Number,
        List<string> Notes,
        IReadOnlyList<string> AskedLabels,
        IReadOnlyList<ReportCohort>? Cohorts = null,
        IReadOnlyList<CohortWords>? AskedWords = null)
    {
        /// <summary>The name of a layer of one group: its label, where the layer draws one group (<paramref name="group"/>) or only one was asked.</summary>
        public string? NameOf(int? group) =>
            group is { } n && n >= 1 && n <= AskedLabels.Count ? AskedLabels[n - 1]
            : AskedLabels.Count == 1 ? AskedLabels[0]
            : null;

        /// <summary>The words for the one group <see cref="NameOf"/> names, or null.</summary>
        public CohortWords? WordsOf(int? group) =>
            AskedWords is not { } words ? null
            : group is { } n && n >= 1 && n <= words.Count ? words[n - 1]
            : words.Count == 1 ? words[0]
            : null;

        /// <summary>How the dates of the read are written.</summary>
        public ReportClock Clock { get; init; } = ReportClock.Utc;
    }

    /// <summary>
    /// A group in words: its heading ("Lows that start from 12:00 AM to 6:00 AM"), and the sentence that says none
    /// was found ("No lows started from 12:00 AM to 6:00 AM"), to which the range is added.
    /// </summary>
    internal sealed record CohortWords(string Heading, string None);

    private static readonly System.Text.Json.JsonSerializerOptions SharedKeyOptions = new() { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };

    /// <summary>
    /// The event analysis the parameters ask for, whichever event dataset reads it: the groups, window and
    /// masks of <see cref="EventResponseParameters"/>, without what a dataset only draws differently
    /// (a group to draw, a figure to count).
    /// </summary>
    internal static string SharedReadKey(EventResponseParameters parameters) =>
        "events|" + System.Text.Json.JsonSerializer.Serialize(parameters, typeof(EventResponseParameters), SharedKeyOptions);

    public override string? SharedRead(EventResponseParameters parameters) => SharedReadKey(parameters);

    /// <summary>
    /// Every event-group dataset's read: the groups the caller may see, as the endpoint computes them,
    /// with their labels, its read recorded in the audit. Computed once per run for the same groups and
    /// range (<see cref="ReportRunCache.EventsAsync"/>).
    /// </summary>
    internal static Task<EventRun> ComputeAsync(ReportDatasetRequest request, EventResponseParameters parameters, CancellationToken cancellationToken) =>
        request.Cache.EventsAsync(
            $"{SharedReadKey(parameters)}|{request.From.ToUnixTimeMilliseconds()}|{request.To.ToUnixTimeMilliseconds()}",
            () => ComputeOnceAsync(request, parameters, cancellationToken));

    private static async Task<EventRun> ComputeOnceAsync(ReportDatasetRequest request, EventResponseParameters parameters, CancellationToken cancellationToken)
    {
        var services = request.Services;
        var useMmol = request.UseMmol;

        // A filter or condition the token cannot read would otherwise widen the cohort; the cohort is
        // left out instead, and so is an all-others cohort that would take in a left-out one's events.
        var foodRead = request.HasScope(Scope.FoodRead);
        var treatmentsRead = request.HasScope(Scope.TreatmentsRead);
        var asked = parameters.AppliedCohorts;
        var kept = new List<(ReportEventCohort Cohort, int Number)>();
        var notes = new List<string>();
        var omitted = new Dictionary<int, ReportCohortOmission>();
        for (var i = 0; i < asked.Count; i++)
        {
            if (asked[i].HasFoodFilter && !foodRead)
            {
                notes.Add($"Cohort {i + 1} is not shown: its food filter needs the food.read scope, which this token does not hold.");
                omitted[i + 1] = new(ReportCohortOmission.ScopeReason, Scope.FoodRead);
            }
            else if (asked[i].ReadsTreatments && !treatmentsRead)
            {
                notes.Add($"Cohort {i + 1} is not shown: its condition on carbs or IOB needs the treatments.read scope, which this token does not hold.");
                omitted[i + 1] = new(ReportCohortOmission.ScopeReason, Scope.TreatmentsRead);
            }
            else
                kept.Add((asked[i], i + 1));
        }
        foreach (var others in kept.Where(k => k.Cohort.Others).ToList())
        {
            var missing = Enumerable.Range(0, asked.Count)
                .FirstOrDefault(j => !asked[j].Others && asked[j].Anchor == others.Cohort.Anchor && kept.All(k => k.Number != j + 1), -1);
            if (missing < 0)
                continue;
            kept.Remove(others);
            notes.Add($"Cohort {others.Number} is not shown: it holds the events no other group takes in, and cohort {missing + 1} is not shown.");
            omitted[others.Number] = new(ReportCohortOmission.SiblingReason, Group: missing + 1);
        }

        // With every cohort left out there is nothing to read; an empty query would mean every meal.
        var definition = kept.Count > 0
            ? parameters.ToDefinition([.. kept.Select(k => k.Cohort)])
            : new EventResponseDefinition
            {
                MinutesBefore = parameters.MinutesBefore,
                MinutesAfter = parameters.MinutesAfter,
                IsolatedOnly = parameters.IsolatedOnly,
                RequireCorroboration = parameters.RequireCorroboration,
            };
        var number = definition.Cohorts.ToDictionary(c => c.Cohort, c => kept[c.Cohort - 1].Number);
        var ignored = LoopAnalysisReadScopeGuard.NarrowEvents(definition, request.GrantedScopes)
            .Select(name => name.StartsWith("anchor", StringComparison.Ordinal) && int.TryParse(name[6..], out var n) && number.TryGetValue(n, out var original)
                ? $"cohorts[{original - 1}] ({asked[original - 1].Anchor})"
                : name)
            .ToList();

        var resolved = await ResolveAsync(request, parameters, parameters.ComparisonRange, cancellationToken);
        var report = await CallServiceAsync(
            request,
            resolved,
            (filter, zone) => services.GetRequiredService<ILoopAnalysisService>().GetEventResponseAsync(filter, definition, zone, cancellationToken),
            () => new EventResponseReport(),
            when: definition.Cohorts.Count > 0);
        report.Definition = definition;
        report = Serve(resolved, report, request);
        report.IgnoredFilters.AddRange(ignored);

        var askedDefinition = parameters.ToDefinition(asked);
        var foodNames = await FoodNamesAsync(services, askedDefinition, foodRead, cancellationToken);
        var askedLabels = askedDefinition.Cohorts.Select(c => CohortLabel(c, foodNames, foodRead, useMmol)).ToList();
        var labels = definition.Cohorts.ToDictionary(c => c.Cohort, c => askedLabels[number[c.Cohort] - 1]);
        RecordReads(request.ReadLog, report, ran: definition.Cohorts.Count > 0 && resolved.Filter is not null,
            readFoodNames: foodNames.Count > 0);
        var anchorScopes = LoopAnalysisReadScopeGuard.UnavailableAnchors(request.GrantedScopes).ToDictionary(a => a.Anchor, a => a.RequiredScope);
        var shown = definition.Cohorts.Select(c => number[c.Cohort]).ToHashSet();
        foreach (var k in kept.Where(k => !shown.Contains(k.Number)))
            omitted.TryAdd(k.Number, anchorScopes.TryGetValue(k.Cohort.Anchor, out var scope)
                ? new(ReportCohortOmission.ScopeReason, scope)
                : new(ReportCohortOmission.SiblingReason, Group: asked.Select((c, j) => (c, j)).FirstOrDefault(x => x.c.Anchor == k.Cohort.Anchor && !x.c.Others).j + 1));
        IReadOnlyList<ReportCohort> cohorts = [.. askedLabels.Select((label, i) => new ReportCohort(i + 1, label, omitted.GetValueOrDefault(i + 1)))];
        var askedWords = askedDefinition.Cohorts.Select(c => Words(c, foodNames, foodRead, useMmol, request.Hour12 ?? true)).ToList();
        return new EventRun(report, labels, number, notes, askedLabels, cohorts, askedWords) { Clock = request.Clock };
    }

    public override async Task<ReportDatasetOutput> RunAsync(EventResponseParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var useMmol = request.UseMmol;
        var run = await ComputeAsync(request, parameters, cancellationToken);
        var (report, labels, number, shared, _, _, _) = run;
        var notes = new List<string>(shared);
        var slotMinutes = EventResponseCalculator.SlotMinutes(report.Definition);
        var events = report.Primary.Events;

        var rows = request.Kind == ReportPanelKind.Table
            ? EventRows(events.Take(MaxEvents), labels, number, useMmol)
            : SlotRows(report, slotMinutes, labels, number, useMmol);

        var fieldSeries = new Dictionary<string, LoopAnalysisSeries>
        {
            ["iobP50"] = LoopAnalysisSeries.EventIob,
            ["cobP50"] = LoopAnalysisSeries.EventCob,
            ["netLoopCorrectionP50"] = LoopAnalysisSeries.EventNetInsulin,
            ["netInsulin"] = LoopAnalysisSeries.EventNetInsulin,
            ["gramsPerUnit"] = LoopAnalysisSeries.EventNetInsulin,
        };
        if (request.Kind == ReportPanelKind.Table)
            foreach (var field in EventFields)
                fieldSeries.TryAdd(field.Name, LoopAnalysisSeries.EventList);

        if (request.Kind == ReportPanelKind.Table && events.Count > MaxEvents)
            notes.Add($"The table shows the first {MaxEvents} of {events.Count} events.");

        var counted = report.WithheldSeries.Contains(LoopAnalysisSeries.EventList)
            ? report.Primary.Cohorts.Sum(c => c.Events)
            : report.Primary.Events.Count;
        var sentence = NoTimeZone(report, "Meals & events")
            ?? (counted == 0 && report.Definition.Cohorts.Count > 0 && !report.RangeOutsideHistory
                ? run.Cohorts!.Any(c => c.Omitted is not null)
                    ? LeftOutSentence(run.Cohorts!, RangeWords(request))
                    : NoneSentence(run.WordsOf(null), RangeWords(request))
                : WindowSentence(report.Definition) + (EstimateNote(report) is { } note ? " " + note : ""));
        var anchors = report.Definition.Cohorts.Select(c => c.Anchor).Distinct().ToList();

        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = Summarise(report, labels, number, notes, useMmol),
            Facts = FactsOf(report, labels, useMmol),
            Sentence = sentence,
            Context = ContextLine(report, ReportFacts.Plural(counted, "event"), request.Clock),
            Omitted = Omitted(report, fieldSeries),
            Window = Window(report),
            Cohorts = run.Cohorts!,
            Name = run.NameOf(null),
            Heading = run.WordsOf(null)?.Heading,
            FieldLabels = new Dictionary<string, string>
            {
                ["minute"] = $"Minutes from the {(anchors.Count == 1 ? AnchorNoun(anchors[0]) : "event")}",
            },
        };
    }

    /// <summary>"No lows started from 12:00 AM to 6:00 AM in the last 90 days.", or for several groups "No group had an event in ...".</summary>
    internal static string NoneSentence(CohortWords? words, string range) =>
        words is null ? $"No group had an event {range}." : $"{words.None} {range}.";

    /// <summary>
    /// The sentence for groups read that had no event when some asked groups were not read: what was read had none, and
    /// what was not read and why. "No group had an event" would also speak for the groups that were not read.
    /// </summary>
    internal static string LeftOutSentence(IReadOnlyList<ReportCohort> cohorts, string range)
    {
        var left = cohorts.Where(c => c.Omitted is not null).ToList();
        var head = cohorts.Count - left.Count == 1 ? $"The group read had no event {range}." : $"No group read had an event {range}.";
        return $"{head} Not read: {string.Join("; ", left.Select(c => $"{c.Label} ({OmissionWords(c.Omitted!)})"))}.";
    }

    private static string OmissionWords(ReportCohortOmission omission) =>
        omission.Reason == ReportCohortOmission.ScopeReason && omission.Scope is { } scope
            ? $"it needs the {ScopeNoun(scope)} permission"
            : omission.Group is { } group ? $"group {group} is not read" : "not read";

    private static string ScopeNoun(string scope) => scope switch
    {
        Scope.GlucoseRead => "glucose",
        Scope.HeartRateRead => "heart rate",
        Scope.StepCountRead => "step count",
        Scope.SleepRead => "sleep",
        Scope.AlertsRead => "alerts",
        Scope.TreatmentsRead or Scope.DevicesRead or Scope.TherapyRead or Scope.FoodRead => ReportNeedsScopeAttribute.Noun(scope),
        _ => scope,
    };

    /// <summary>
    /// The range as words: "in the last 90 days" for a range that ends now, else its first and last local days, the end
    /// being exclusive.
    /// </summary>
    internal static string RangeWords(ReportDatasetRequest request)
    {
        if (request.Now is { } now && (now - request.To).Duration() < TimeSpan.FromMinutes(2))
            return $"in the last {ReportSpecValidator.Describe(request.To - request.From)}";
        return $"from {request.Clock.Date(request.From)} to {request.Clock.Date(request.To.AddTicks(-1))}";
    }

    /// <summary>The event as the object of "from the": "low", "meal", "start of exercise".</summary>
    internal static string AnchorNoun(EventAnchorKind anchor) => anchor switch
    {
        EventAnchorKind.LowStart => "low",
        EventAnchorKind.HighStart => "high",
        EventAnchorKind.ExerciseStart => "start of exercise",
        EventAnchorKind.OverrideStart => "start of the override",
        EventAnchorKind.TemporaryTargetStart => "start of the temporary target",
        EventAnchorKind.SleepStart => "start of sleep",
        EventAnchorKind.Wake => "wake-up",
        _ => AnchorWords(anchor).ToLowerInvariant(),
    };

    /// <summary>
    /// The events of an anchor as a plural noun, and whether each is the start of something, which a time window
    /// then qualifies with "that start".
    /// </summary>
    private static (string Plural, bool Starts) AnchorPlural(EventAnchorKind anchor) => anchor switch
    {
        EventAnchorKind.Meal => ("meals", false),
        EventAnchorKind.CorrectionBolus => ("correction boluses", false),
        EventAnchorKind.SensorStart => ("sensor starts", false),
        EventAnchorKind.ExerciseStart => ("exercise sessions", true),
        EventAnchorKind.OverrideStart => ("overrides", true),
        EventAnchorKind.TemporaryTargetStart => ("temporary targets", true),
        EventAnchorKind.UnannouncedRise => ("unannounced rises", true),
        EventAnchorKind.LowStart => ("lows", true),
        EventAnchorKind.HighStart => ("highs", true),
        EventAnchorKind.SiteChange => ("site changes", false),
        EventAnchorKind.SleepStart => ("sleep periods", true),
        EventAnchorKind.Wake => ("wake-ups", false),
        EventAnchorKind.LowTreatment => ("low treatments", false),
        EventAnchorKind.AnyBolus => ("boluses", false),
        _ => (anchor.ToString().ToLowerInvariant(), false),
    };

    /// <summary>A local time of day on the tenant's clock: "6:00 AM" on a 12-hour clock, "06:00" on a 24-hour one.</summary>
    internal static string ClockWords(int minuteOfDay, bool hour12)
    {
        var at = DateTime.MinValue.AddMinutes(((minuteOfDay % 1440) + 1440) % 1440);
        return at.ToString(hour12 ? "h:mm tt" : "HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// A group in words: "Lows that start from 12:00 AM to 6:00 AM", "Meals from 6:00 AM to 10:00 AM with Penne or Rice",
    /// "All other meals"; and the sentence that none was found: "No lows started from 12:00 AM to 6:00 AM".
    /// </summary>
    internal static CohortWords Words(
        EventCohortDefinition cohort, IReadOnlyDictionary<Guid, string> foodNames, bool foodRead, bool useMmol, bool hour12)
    {
        var (plural, starts) = AnchorPlural(cohort.Anchor);
        if (cohort.Others)
            return new CohortWords($"All other {plural}", $"No other {plural}");
        var window = cohort.FromMinute is not null || cohort.ToMinute is not null
            ? $"from {ClockWords(cohort.FromMinute ?? 0, hour12)} to {ClockWords(cohort.ToMinute ?? 0, hour12)}"
            : null;
        var parts = FilterParts(cohort, foodNames, foodRead, useMmol, time: false);
        var days = cohort.DaysOfWeek is { Count: > 0 } weekdays
            ? $" on {string.Join(", ", weekdays.Select(d => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(d)))}"
            : "";
        var rest = (parts.Count == 0 ? "" : $" with {string.Join(", ", parts)}") + days;
        var head = char.ToUpperInvariant(plural[0]) + plural[1..];
        if (window is null)
            return new CohortWords($"{head}{rest}", $"No {plural}{rest}");
        return starts
            ? new CohortWords($"{head} that start {window}{rest}", $"No {plural} started {window}{rest}")
            : new CohortWords($"{head} {window}{rest}", $"No {plural} {window}{rest}");
    }

    /// <summary>The category each anchor's events are records of, as the read audit names it.</summary>
    internal static string AnchorCategory(EventAnchorKind anchor) => anchor switch
    {
        EventAnchorKind.SensorStart or EventAnchorKind.SiteChange => ReportReadCategory.DeviceEvents,
        EventAnchorKind.SleepStart or EventAnchorKind.Wake => ReportReadCategory.SleepSession,
        EventAnchorKind.LowStart or EventAnchorKind.HighStart => ReportReadCategory.Glucose,
        _ => ReportReadCategory.Treatments,
    };

    /// <summary>
    /// The read-audit categories of what the panel read: glucose (readings, not counted here, nor the
    /// starts of lows and highs read off them), each other cohort anchor's category with the events
    /// it read, treatments for the insulin and carb series where they were served or a condition
    /// read carbs or IOB, and foods where a food filter ran or names were read.
    /// </summary>
    internal static void RecordReads(ReportReadLog log, EventResponseReport report, bool ran, bool readFoodNames)
    {
        if (readFoodNames)
            log.Record(ReportReadCategory.Foods, 0);
        if (!ran)
            return;
        log.Record(ReportReadCategory.Glucose, 0);
        var events = report.Primary.Events.Concat(report.Comparison?.Events ?? []).ToList();
        foreach (var anchor in report.Definition.Cohorts.Select(c => c.Anchor).Distinct())
        {
            var category = AnchorCategory(anchor);
            log.Record(category, category == ReportReadCategory.Glucose ? 0 : events.Count(e => e.Anchor == anchor));
        }
        if (events.Count > 0 && new[] { LoopAnalysisSeries.EventIob, LoopAnalysisSeries.EventCob, LoopAnalysisSeries.EventNetInsulin }
                .Any(s => !report.WithheldSeries.Contains(s))
            || report.Definition.Cohorts.Any(c => c.HasMinutesSinceMeal || c.HasIob))
            log.Record(ReportReadCategory.Treatments, 0);
        if (report.Definition.Cohorts.Any(c => c.HasFoodFilter))
            log.Record(ReportReadCategory.Foods, 0);
    }

    /// <summary>The names of the foods the cohorts filter on, by id, in one read, where the token reads foods.</summary>
    private static async Task<IReadOnlyDictionary<Guid, string>> FoodNamesAsync(
        IServiceProvider services, EventResponseDefinition definition, bool foodRead, CancellationToken ct)
    {
        var ids = definition.Cohorts.SelectMany(c => c.FoodIds ?? []).Distinct().ToList();
        if (!foodRead || ids.Count == 0)
            return new Dictionary<Guid, string>();
        var foods = await services.GetRequiredService<IFoodRepository>().GetFoodsByIdsAsync(ids, ct);
        return foods.ToDictionary(f => f.Key, f => f.Value.Name);
    }

    /// <summary>
    /// A cohort's kind and the filter that sets it apart: "Meal: Penne or Rice, 06:00-10:00, Mon Tue",
    /// "Exercise start: no carbs in the 4 hours before", "Meal: all others", or "Meal: all" with no
    /// filter, so two cohorts of one kind never read the same. Without <paramref name="foodRead"/>, the token's
    /// right to read foods, a food filter is named, not its foods.
    /// </summary>
    internal static string CohortLabel(
        EventCohortDefinition cohort, IReadOnlyDictionary<Guid, string> foodNames, bool foodRead = true, bool useMmol = false)
    {
        if (cohort.Others)
            return $"{AnchorWords(cohort.Anchor)}: all others";
        var parts = FilterParts(cohort, foodNames, foodRead, useMmol, time: true);
        return $"{AnchorWords(cohort.Anchor)}: {(parts.Count == 0 ? "all" : string.Join(", ", parts))}";
    }

    /// <summary>The filters of a group in the order <see cref="CohortLabel"/> writes them; its time window and weekdays only where <paramref name="time"/>.</summary>
    private static List<string> FilterParts(
        EventCohortDefinition cohort, IReadOnlyDictionary<Guid, string> foodNames, bool foodRead, bool useMmol, bool time)
    {
        var parts = new List<string>();
        if (cohort.HasFoodFilter && !foodRead)
            parts.Add("a food filter");
        else
        {
            if (cohort.FoodIds is { Count: > 0 } ids)
                parts.Add(string.Join(" or ", ids.Select(id => foodNames.GetValueOrDefault(id, id.ToString()))));
            if (cohort.FoodCategory is { } category && !string.IsNullOrWhiteSpace(category))
                parts.Add($"category {category.Trim()}");
        }
        if (time && (cohort.FromMinute is not null || cohort.ToMinute is not null))
            parts.Add($"{Clock(cohort.FromMinute ?? 0)}-{Clock(cohort.ToMinute ?? 0)}");
        if (cohort.MinGrams is not null || cohort.MaxGrams is not null)
            parts.Add(cohort.MinGrams is { } min && cohort.MaxGrams is { } max ? $"{Number(min)}-{Number(max)} g"
                : cohort.MinGrams is { } atLeast ? $"at least {Number(atLeast)} g" : $"at most {Number(cohort.MaxGrams!.Value)} g");
        if (time && cohort.DaysOfWeek is { Count: > 0 } days)
            parts.Add(string.Join(' ', days.Select(d => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(d))));
        if (MinutesSinceMealWords(cohort.MinMinutesSinceMeal, cohort.MaxMinutesSinceMeal) is { } since)
            parts.Add(since);
        if (cohort.HasStartGlucose)
        {
            var unit = useMmol ? "mmol/L" : "mg/dL";
            string G(double mgdl) => GlucoseSummary.Format(mgdl, useMmol);
            parts.Add("glucose at the event " + Bounds(cohort.MinStartGlucose, cohort.MaxStartGlucose, G, unit));
        }
        if (cohort.HasIob)
            parts.Add("IOB " + Bounds(cohort.MinIob, cohort.MaxIob, v => Number(v), "U"));
        return parts;
    }

    /// <summary>"70 to 180 mg/dL", "at least 180 mg/dL" or "at most 0.5 U".</summary>
    private static string Bounds(double? min, double? max, Func<double, string> format, string unit) =>
        min is { } low && max is { } high ? $"{format(low)} to {format(high)} {unit}"
            : min is { } atLeast ? $"at least {format(atLeast)} {unit}"
            : $"at most {format(max!.Value)} {unit}";

    /// <summary>
    /// A minutes-since-meal condition in words: "no carbs in the 4 hours before" (a lowest),
    /// "carbs in the 90 minutes before" (a highest), "last carbs 2 to 4 hours before" (both).
    /// </summary>
    internal static string? MinutesSinceMealWords(int? min, int? max)
    {
        static string Span(int minutes) => minutes % 60 == 0
            ? minutes == 60 ? "1 hour" : $"{minutes / 60} hours"
            : minutes == 1 ? "1 minute" : $"{minutes} minutes";
        static string The(int minutes) => minutes switch
        {
            1 => "the minute",
            60 => "the hour",
            _ => $"the {Span(minutes)}",
        };
        return (min, max) switch
        {
            ({ } low, { } high) => $"last carbs {Span(low)} to {Span(high)} before",
            ({ } low, null) => $"no carbs in {The(low)} before",
            (null, { } high) => $"carbs in {The(high)} before",
            _ => null,
        };
    }

    /// <summary>The anchor as the start of a sentence or label: "Meal", "Correction bolus".</summary>
    internal static string AnchorWords(EventAnchorKind anchor) => anchor switch
    {
        EventAnchorKind.Meal => "Meal",
        EventAnchorKind.CorrectionBolus => "Correction bolus",
        EventAnchorKind.SensorStart => "Sensor start",
        EventAnchorKind.ExerciseStart => "Exercise start",
        EventAnchorKind.OverrideStart => "Override start",
        EventAnchorKind.TemporaryTargetStart => "Temporary target start",
        EventAnchorKind.UnannouncedRise => "Unannounced rise",
        EventAnchorKind.LowStart => "Low start",
        EventAnchorKind.HighStart => "High start",
        EventAnchorKind.SiteChange => "Site change",
        EventAnchorKind.SleepStart => "Sleep start",
        EventAnchorKind.Wake => "Wake-up",
        EventAnchorKind.LowTreatment => "Low treatment",
        EventAnchorKind.AnyBolus => "Bolus",
        _ => anchor.ToString(),
    };

    /// <summary>
    /// The sentence for one cohort's slot: where it is from the event, and its glucose median, middle
    /// half and count of events.
    /// </summary>
    internal static string SlotSentence(string label, EventAnchorKind anchor, int minute, bool comparison, LoopAnalysisAggregate? glucose, bool useMmol)
    {
        var noun = AnchorWords(anchor).ToLowerInvariant();
        var when = minute switch
        {
            0 => $"at the {noun}",
            > 0 => $"{minute} minutes after the {noun}",
            _ => $"{-minute} minutes before the {noun}",
        };
        var who = comparison ? $"{label} (comparison range)" : label;
        return $"{who}, {when}: {GlucoseSpread(glucose, glucose?.N ?? 0, "event", useMmol)}";
    }

    /// <summary>"median 175 mg/dL, middle half 140 to 210 mg/dL, 32 events.", or "no readings." for an empty slot.</summary>
    internal static string GlucoseSpread(LoopAnalysisAggregate? glucose, int n, string noun, bool useMmol)
    {
        if (glucose is null || n == 0)
            return "no readings.";
        var sides = glucose.OutsideSensorRange;
        var middle = About(glucose.PercentilesAreEstimates && sides?.P50 is null);
        var half = About(glucose.PercentilesAreEstimates && (sides?.P25 is null || sides?.P75 is null));
        return $"median {middle}{GlucoseSummary.WithUnit(glucose.P50, sides?.P50, useMmol)}, "
            + $"middle half {half}{GlucoseSummary.Between(glucose.P25, sides?.P25, glucose.P75, sides?.P75, useMmol)}, {n} {(n == 1 ? noun : noun + "s")}.";
    }

    private static List<IReadOnlyDictionary<string, object?>> SlotRows(
        EventResponseReport report,
        IReadOnlyList<int> slotMinutes,
        IReadOnlyDictionary<int, string> labels,
        IReadOnlyDictionary<int, int> number,
        bool useMmol)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        void Add(EventResponseRange? range, string name)
        {
            if (range is null)
                return;
            foreach (var cohort in range.Cohorts)
            {
                if (!labels.TryGetValue(cohort.Cohort, out var label))
                    continue;
                var series = name == "primary" ? label : label + " (comparison)";
                var anchor = report.Definition.Cohorts.FirstOrDefault(c => c.Cohort == cohort.Cohort)?.Anchor ?? EventAnchorKind.Meal;
                for (var k = 0; k < cohort.Slots.Count && k < slotMinutes.Count; k++)
                {
                    var slot = cohort.Slots[k];
                    var row = new Dictionary<string, object?>
                    {
                        ["series"] = series,
                        ["cohort"] = number[cohort.Cohort],
                        ["range"] = name,
                        ["minute"] = slotMinutes[k],
                        ["glucoseP10"] = Glucose(slot.Glucose?.P10, useMmol),
                        ["glucoseP25"] = Glucose(slot.Glucose?.P25, useMmol),
                        ["glucoseP50"] = Glucose(slot.Glucose?.P50, useMmol),
                        ["glucoseP75"] = Glucose(slot.Glucose?.P75, useMmol),
                        ["glucoseP90"] = Glucose(slot.Glucose?.P90, useMmol),
                        ["deltaP10"] = Glucose(slot.GlucoseChange?.P10, useMmol),
                        ["deltaP25"] = Glucose(slot.GlucoseChange?.P25, useMmol),
                        ["deltaP50"] = Glucose(slot.GlucoseChange?.P50, useMmol),
                        ["deltaP75"] = Glucose(slot.GlucoseChange?.P75, useMmol),
                        ["deltaP90"] = Glucose(slot.GlucoseChange?.P90, useMmol),
                        ["iobP50"] = Round(slot.Iob?.P50),
                        ["cobP50"] = Round(slot.Cob?.P50, 1),
                        ["netLoopCorrectionP50"] = Round(slot.NetLoopCorrection?.P50, 3),
                        ["events"] = slot.Glucose?.N ?? 0,
                        [ReportField.SentenceField] = SlotSentence(label, anchor, slotMinutes[k], name == "comparison", slot.Glucose, useMmol),
                    };
                    GlucoseSummary.PutPercentileWords(row, slot.Glucose?.OutsideSensorRange);
                    rows.Add(row);
                }
            }
        }
        Add(report.Primary, "primary");
        Add(report.Comparison, "comparison");
        return rows;
    }

    private static List<IReadOnlyDictionary<string, object?>> EventRows(
        IEnumerable<EventResponseEvent> events,
        IReadOnlyDictionary<int, string> labels,
        IReadOnlyDictionary<int, int> number,
        bool useMmol) =>
    [
        .. events.Select(e => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["at"] = ReportTime.Mills(e.At),
            ["anchor"] = e.Anchor.ToString(),
            ["grams"] = e.Grams,
            ["cohorts"] = string.Join(", ", e.Cohorts.Select(c => number.GetValueOrDefault(c, c))),
            ["startGlucose"] = Glucose(e.Metrics.StartGlucose, useMmol),
            [ReportField.SensorRangeWordOf("startGlucose")] = e.Metrics.StartOutsideSensorRange?.ToShownText(),
            ["peakRise"] = Glucose(e.Metrics.PeakRise, useMmol),
            ["minutesToPeak"] = e.Metrics.MinutesToPeak,
            ["minutesBackToStart"] = e.Metrics.MinutesBackToStart,
            ["drop"] = Glucose(e.Metrics.Drop, useMmol),
            ["nadir"] = Glucose(e.Metrics.Nadir, useMmol),
            [ReportField.SensorRangeWordOf("nadir")] = e.Metrics.NadirOutsideSensorRange?.ToShownText(),
            ["minutesToNadir"] = e.Metrics.MinutesToNadir,
            ["netInsulin"] = Round(e.Metrics.NetInsulin),
            ["gramsPerUnit"] = Round(e.Metrics.GramsPerUnit, 1),
            ["summary"] = EventSentence(e, useMmol),
        }),
    ];

    /// <summary>
    /// One event's sentence: what its figures show, in the display unit, with nothing the figures
    /// do not say.
    /// </summary>
    internal static string EventSentence(EventResponseEvent e, bool useMmol)
    {
        var unit = useMmol ? "mmol/L" : "mg/dL";
        string G(double mgdl) => Number(Glucose(mgdl, useMmol)!.Value, useMmol ? "0.0" : "0");
        string M(double minutes) => Number(minutes, "0");
        var m = e.Metrics;

        var text = new StringBuilder();
        text.Append(e.Anchor == EventAnchorKind.Meal && e.Grams is { } grams ? $"Meal of {Number(grams)} g" : AnchorWords(e.Anchor));
        text.Append($" on {e.Date} at {e.Time}");

        var clauses = new List<string>();
        if (m.StartGlucose is { } start)
            clauses.Add($"started at {GlucoseSummary.WithUnit(start, m.StartOutsideSensorRange, useMmol)}");
        var (aboutRise, aboutDrop) = (About(m.PeakRiseIsEstimate), About(m.DropIsEstimate));
        if (e.Response == EventResponseKind.Rise)
        {
            if (m.PeakRise is { } rise && m.MinutesToPeak is { } toPeak)
                clauses.Add(rise >= 0
                    ? $"rose {aboutRise}{G(rise)} {unit} to its peak {M(toPeak)} minutes later"
                    : $"did not rise above the start (highest {aboutRise}{G(-rise)} {unit} under it)");
            clauses.Add(m.MinutesBackToStart is { } back
                ? back == 0 ? "stayed near the start" : $"was back near the start after {M(back)} minutes"
                : "was not back near the start by the end of the window");
        }
        else
        {
            if (m.Drop is { } drop)
                clauses.Add(drop >= 0 ? $"fell {aboutDrop}{G(drop)} {unit} by the end of the window" : $"was {aboutDrop}{G(-drop)} {unit} higher at the end of the window");
            if (m.Nadir is { } nadir && m.MinutesToNadir is { } toNadir)
                clauses.Add($"was lowest at {GlucoseSummary.WithUnit(nadir, m.NadirOutsideSensorRange, useMmol)} after {M(toNadir)} minutes");
            if (m.WentBelowRange == true)
                clauses.Add("went below range");
        }
        if (clauses.Count > 0)
            text.Append(": ").Append(Join(clauses));
        text.Append('.');
        if (m.NetInsulin is { } net)
            text.Append($" Insulin above the basal schedule: {Number(net, "0.0#")} U.");
        return text.ToString();
    }

    private static string Join(IReadOnlyList<string> clauses) =>
        clauses.Count == 1 ? clauses[0] : string.Join(", ", clauses.Take(clauses.Count - 1)) + ", and " + clauses[^1];

    internal static string Summarise(
        EventResponseReport report,
        IReadOnlyDictionary<int, string> labels,
        IReadOnlyDictionary<int, int> number,
        IReadOnlyList<string> notes,
        bool useMmol)
    {
        const string what = "Meals & events";
        if (NoTimeZone(report, what) is { } noZone)
            return string.Join('\n', [noZone, .. notes]);

        var lines = new List<string>(Context(report, what))
        {
            $"Window: {report.Definition.MinutesBefore} minutes before to {report.Definition.MinutesAfter} minutes after each event."
                + (report.Definition.IsolatedOnly ? " Isolated events only." : ""),
        };
        lines.AddRange(notes);
        if (EstimateNote(report) is { } estimates)
            lines.Add(estimates);
        if (report.Definition.Cohorts.Count == 0)
        {
            lines.Add("This token's scopes show no cohort.");
            return string.Join('\n', lines);
        }

        var unit = useMmol ? "mmol/L" : "mg/dL";
        string G(double mgdl) => Number(Glucose(mgdl, useMmol)!.Value, useMmol ? "0.0" : "0");
        string Signed(double mgdl) => (mgdl >= 0 ? "+" : "-") + G(Math.Abs(mgdl));

        foreach (var cohort in report.Definition.Cohorts)
        {
            var result = report.Primary.Cohorts.FirstOrDefault(c => c.Cohort == cohort.Cohort);
            var label = $"Cohort {number.GetValueOrDefault(cohort.Cohort, cohort.Cohort)} ({labels[cohort.Cohort]})";
            if (result is null)
            {
                lines.Add($"{label}: no data.");
                continue;
            }

            lines.Add($"{label}: {Plural(result.Events, "event")}.");
            if (cohort.Others)
                lines.Add("  " + OthersSentence(cohort, report.Definition, number));
            var dropped = new List<string>();
            if (result.NotIsolated > 0) dropped.Add($"{result.NotIsolated} with another event in the window");
            if (result.MissingAnchorGlucose > 0) dropped.Add($"{result.MissingAnchorGlucose} without a reading at the time");
            if (result.MissingAnchorIob > 0) dropped.Add($"{result.MissingAnchorIob} without an IOB value at the time");
            if (result.BeforeVisibleHistory > 0) dropped.Add($"{result.BeforeVisibleHistory} that reach back before the history this token reads");
            if (dropped.Count > 0)
                lines.Add($"  Not counted: {string.Join("; ", dropped)}.");

            if (cohort.HasFoodFilter)
                lines.Add(
                    $"  Food filter: {Plural(result.MealsWithFoodRecord, "meal")} carried a food record, and {result.Anchors} of them matched it. "
                    + $"{Plural(result.MealsWithoutFoodRecord, "meal")} had only carbs, with no food record, so the filter could not apply to "
                    + $"{(result.MealsWithoutFoodRecord == 1 ? "it" : "them")} and {(result.MealsWithoutFoodRecord == 1 ? "it is" : "they are")} not counted.");

            var metrics = result.Metrics;
            if (result.Events == 0)
                continue;
            if (result.Response == EventResponseKind.Rise)
            {
                if (metrics.PeakRise is { } rise && metrics.MinutesToPeak is { } toPeak)
                    lines.Add($"  Median peak rise {About(rise.PercentilesAreEstimates)}{Signed(rise.P50)} {unit}, {Number(toPeak.P50, "0")} minutes after the event "
                        + $"(middle half {Signed(rise.P25)} to {Signed(rise.P75)} {unit}).");
                var back = metrics.MinutesBackToStart?.N ?? 0;
                lines.Add($"  Back near the start within the window: {back} of {result.Events}"
                    + $" ({Number(100.0 * back / result.Events, "0")}%).");
            }
            else
            {
                if (metrics.Drop is { } drop)
                    lines.Add($"  Median drop {About(drop.PercentilesAreEstimates)}{G(drop.P50)} {unit} by the end of the window (middle half {G(drop.P25)} to {G(drop.P75)} {unit}).");
                if (metrics.Nadir is { } nadir && metrics.MinutesToNadir is { } toNadir)
                    lines.Add($"  Median lowest reading {GlucoseSummary.WithUnit(nadir.P50, nadir.OutsideSensorRange?.P50, useMmol)}, {Number(toNadir.P50, "0")} minutes after the event.");
                if (result.WentBelowRangeObserved > 0)
                    lines.Add($"  Went below range: {result.WentBelowRange} of {result.WentBelowRangeObserved} with readings after the event.");
            }

            if (report.Comparison?.Cohorts.FirstOrDefault(c => c.Cohort == cohort.Cohort) is { } compared)
            {
                var peak = compared.Metrics.PeakRise is { } r && compared.Response == EventResponseKind.Rise
                    ? $", median peak rise {About(r.PercentilesAreEstimates)}{Signed(r.P50)} {unit}"
                    : compared.Metrics.Drop is { } d ? $", median drop {About(d.PercentilesAreEstimates)}{G(d.P50)} {unit}" : "";
                lines.Add($"  Comparison range: {Plural(compared.Events, "event")}{peak}.");
            }
        }
        return string.Join('\n', lines);
    }

    /// <summary>
    /// What an all-others cohort holds: "Every meal event in the range that cohort 1 does not take in,
    /// meals with carbs only included." The last clause where a sibling's food filter could not apply to them.
    /// </summary>
    internal static string OthersSentence(EventCohortDefinition others, EventResponseDefinition definition, IReadOnlyDictionary<int, int> number)
    {
        var siblings = definition.Cohorts.Where(c => c != others && !c.Others && c.Anchor == others.Anchor).ToList();
        var names = siblings.Select(c => number.GetValueOrDefault(c.Cohort, c.Cohort).ToString(CultureInfo.InvariantCulture)).ToList();
        var who = names.Count == 1 ? $"cohort {names[0]} does" : $"cohorts {string.Join(" and ", names)} do";
        var carbsOnly = others.Anchor == EventAnchorKind.Meal && siblings.Any(c => c.HasFoodFilter)
            ? ", meals with carbs only included"
            : "";
        return $"Every {AnchorWords(others.Anchor).ToLowerInvariant()} event in the range that {who} not take in{carbsOnly}.";
    }

    /// <summary>Each cohort's events, with its median peak rise (or drop) as the note.</summary>
    internal static IReadOnlyList<ReportFact> FactsOf(EventResponseReport report, IReadOnlyDictionary<int, string> labels, bool useMmol)
    {
        if (report.TimeZoneUnavailableReason is not null)
            return [];
        var unit = ReportFacts.GlucoseUnit(useMmol);
        return
        [
            .. report.Definition.Cohorts.Select(cohort =>
            {
                var result = report.Primary.Cohorts.FirstOrDefault(c => c.Cohort == cohort.Cohort);
                var events = result?.Events ?? 0;
                ReportText? note = null;
                if (result is { Events: > 0 } && result.Response == EventResponseKind.Rise && result.Metrics.PeakRise is { } rise
                    && result.Metrics.MinutesToPeak is { } toPeak)
                    note = $"median rise {About(rise.PercentilesAreEstimates)}{ReportFacts.GlucoseNumber(rise.P50, useMmol, signed: true)} {unit} at {new ReportNumber(toPeak.P50, "0")} min";
                else if (result is { Events: > 0 } && result.Metrics.Drop is { } drop)
                    note = $"median drop {About(drop.PercentilesAreEstimates)}{ReportFacts.GlucoseNumber(drop.P50, useMmol)} {unit}";
                return ReportFacts.Count(labels[cohort.Cohort], events, events == 1 ? "event" : "events", note).Of(GlucoseFields);
            }),
        ];
    }

    /// <summary>The fields of an event group's glucose at a minute: a percentile of the reading or of its change.</summary>
    private const string GlucoseFields =
        "glucoseP10|glucoseP25|glucoseP50|glucoseP75|glucoseP90|deltaP10|deltaP25|deltaP50|deltaP75|deltaP90";

    public override IReadOnlyList<string>? RowSentenceAbout => [GlucoseFields];

    /// <summary>That changes in glucose are estimates, when one of them starts or ends at a reading past the sensor's range; else null.</summary>
    internal static string? EstimateNote(EventResponseReport report) =>
        report.Primary.Cohorts.Concat(report.Comparison?.Cohorts ?? []).Any(c =>
            c.Slots.Exists(s => s.GlucoseChange is { PercentilesAreEstimates: true })
            || c.Metrics.PeakRise is { PercentilesAreEstimates: true } || c.Metrics.Drop is { PercentilesAreEstimates: true })
            ? "The sensor showed LOW or HIGH in some events, so changes in glucose from them are estimates."
            : null;

    /// <summary>The word before a figure that is an estimate.</summary>
    internal static string About(bool isEstimate) => isEstimate ? "about " : "";

    internal static string WindowSentence(EventResponseDefinition definition) =>
        $"Each event from {definition.MinutesBefore} minutes before to {definition.MinutesAfter} minutes after it"
        + (definition.IsolatedOnly ? ", isolated events only." : ".");

    private static string Plural(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";
}
