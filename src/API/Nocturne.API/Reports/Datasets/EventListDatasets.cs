using System.ComponentModel;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.API.Reports.Derived;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using static Nocturne.API.Reports.Datasets.EventListDataset;
using static Nocturne.API.Reports.Datasets.LoopAnalysisDatasetRun;

namespace Nocturne.API.Reports.Datasets;

/// <summary>
/// One figure of each event: its field, words and unit, and how it is read off the event in the display unit. A reading
/// has the side of the sensor's range it was past (<see cref="SideOf"/>), and a change in glucose whether it starts or
/// ends at such a reading (<see cref="EstimateOf"/>).
/// </summary>
internal sealed record EventOutcomeInfo(EventOutcome Outcome, string Label, string Unit, string Description, Func<EventMetrics, double?> Get, bool Insulin = false,
    Func<EventMetrics, SensorRangeSide?>? SideOf = null, Func<EventMetrics, bool>? EstimateOf = null)
{
    public string Name => EnumWireNames<EventOutcome>.Of(Outcome);

    public bool IsGlucose => Unit == ReportField.GlucoseUnit;

    public double? Value(EventResponseEvent e, bool useMmol) =>
        Get(e.Metrics) is { } v ? IsGlucose ? Glucose(v, useMmol) : v : null;

    /// <summary>The figure is, or is taken from, a reading past the sensor's range.</summary>
    public bool IsEstimate(EventResponseEvent e) => Get(e.Metrics) is not null
        && (SideOf?.Invoke(e.Metrics) is not null || EstimateOf?.Invoke(e.Metrics) == true);

    /// <summary>The spread of the figure over <paramref name="events"/>, in the display unit; null when none has it.</summary>
    public LoopAnalysisAggregate? Spread(IEnumerable<EventResponseEvent> events, bool useMmol)
    {
        var known = events.Where(e => Get(e.Metrics) is not null).ToList();
        return SideOf is { } side
                ? SlotSummary.OfGlucose([.. known.Select(e => GlucoseFigure.Of(Value(e, useMmol)!.Value, side(e.Metrics)))], known.Count)
            : EstimateOf is { } estimate ? SlotSummary.OfChanges([.. known.Select(e => (Value(e, useMmol)!.Value, estimate(e.Metrics)))])
            : SlotSummary.Of([.. known.Select(e => Value(e, useMmol)!.Value)]);
    }

    public string UnitIn(bool useMmol) => IsGlucose ? ReportFacts.GlucoseUnit(useMmol) : Unit;

    public string Format(double value, bool useMmol) =>
        Number(value, NumberFormat(useMmol));

    public string NumberFormat(bool useMmol) => IsGlucose ? ReportFacts.GlucoseFormat(useMmol) : "0.##";

    public static readonly IReadOnlyList<EventOutcomeInfo> All =
    [
        new(EventOutcome.PeakRise, "Peak rise", ReportField.GlucoseUnit, "The highest reading after the event minus the glucose at the event.", m => m.PeakRise, EstimateOf: m => m.PeakRiseIsEstimate),
        new(EventOutcome.MinutesToPeak, "Time to peak", "min", "Minutes from the event to the highest reading.", m => m.MinutesToPeak),
        new(EventOutcome.MinutesBackToStart, "Back to start", "min",
            "Minutes until glucose came back near the start; empty when it had not by the window's end.", m => m.MinutesBackToStart),
        new(EventOutcome.Drop, "Drop", ReportField.GlucoseUnit, "The glucose at the event minus the reading at the window's end.", m => m.Drop, EstimateOf: m => m.DropIsEstimate),
        new(EventOutcome.Nadir, "Lowest", ReportField.GlucoseUnit, "The lowest reading after the event.", m => m.Nadir, SideOf: m => m.NadirOutsideSensorRange),
        new(EventOutcome.MinutesToNadir, "Time to lowest", "min", "Minutes from the event to the lowest reading.", m => m.MinutesToNadir),
        new(EventOutcome.GlucoseAt2Hours, "Glucose at 2 hours", ReportField.GlucoseUnit, "The reading nearest two hours after the event.", m => m.GlucoseAt2Hours, SideOf: m => m.At2HoursOutsideSensorRange),
        new(EventOutcome.StartGlucose, "Glucose at the event", ReportField.GlucoseUnit, "The reading nearest the event, within 5 minutes.", m => m.StartGlucose, SideOf: m => m.StartOutsideSensorRange),
        new(EventOutcome.NetInsulin, "Net insulin", "U", "Insulin above the basal schedule over the window.", m => m.NetInsulin, Insulin: true),
        new(EventOutcome.GramsPerUnit, "Carbs per unit", "g/U", "An isolated meal's carbs over its net insulin.", m => m.GramsPerUnit, Insulin: true),
    ];

    public static EventOutcomeInfo Of(EventOutcome outcome) => All.Single(o => o.Outcome == outcome);
}

/// <summary>
/// Which events each per-event figure is worked out for, as the catalogue states it
/// (<c>x-eventFigures</c> on every event dataset's parameters), so a builder reads it rather than
/// copying the engine's rules: the rise figures for a rise anchor and the fall figures for a fall
/// one (<see cref="EventAnchors.ResponseOf"/>), a meal's grams and its carbs per unit for meals only.
/// </summary>
internal static class EventFigures
{
    private static readonly IReadOnlyDictionary<string, Func<EventAnchorKind, bool>> AppliesTo =
        new Dictionary<string, Func<EventAnchorKind, bool>>
        {
            ["peakRise"] = Rise, ["minutesToPeak"] = Rise, ["minutesBackToStart"] = Rise,
            ["drop"] = Fall, ["nadir"] = Fall, ["minutesToNadir"] = Fall,
            ["glucoseAt2Hours"] = Any, ["startGlucose"] = Any, ["netInsulin"] = Any,
            ["gramsPerUnit"] = Meal, ["grams"] = Meal,
            ["minutesSinceMeal"] = Any, ["iobAtEvent"] = Any, ["timeOfDay"] = Any,
        };

    private static bool Rise(EventAnchorKind a) => EventAnchors.ResponseOf(a) == EventResponseKind.Rise;
    private static bool Fall(EventAnchorKind a) => EventAnchors.ResponseOf(a) == EventResponseKind.Fall;
    private static bool Any(EventAnchorKind a) => true;
    private static bool Meal(EventAnchorKind a) => a == EventAnchorKind.Meal;

    /// <summary>The rule the starts of lows and highs are found by: the glucose statistics' episodes.</summary>
    internal const string EpisodeRule =
        "A low starts after at least 15 minutes of readings below 70 mg/dL (3.9 mmol/L), a high after at least 15 minutes "
        + "above 180 mg/dL (10.0 mmol/L), and each ends after at least 15 minutes back in range or at a gap in the readings. "
        + "These limits are the same for everyone, not the profile's target.";

    /// <summary>Each anchor in one line, as the engine finds it.</summary>
    internal static string Description(EventAnchorKind anchor) => anchor switch
    {
        EventAnchorKind.Meal => "A carb entry; entries at the same instant are one meal.",
        EventAnchorKind.CorrectionBolus => "A manual bolus with no carbs logged from 30 minutes before it to an hour after it.",
        EventAnchorKind.SensorStart => "A CGM sensor start or change; records within two hours are one new sensor.",
        EventAnchorKind.ExerciseStart => "The start of an exercise span, or of a temporary target or override marked as exercise.",
        EventAnchorKind.OverrideStart => "The start of an override.",
        EventAnchorKind.TemporaryTargetStart => "The start of a temporary target.",
        EventAnchorKind.UnannouncedRise => "A meal-like glucose rise with no carbs logged near it.",
        EventAnchorKind.LowStart => "The first reading of a low.",
        EventAnchorKind.HighStart => "The first reading of a high.",
        EventAnchorKind.SiteChange => "An infusion site, cannula or pod change, or a pod activated; records within two hours are one change.",
        EventAnchorKind.SleepStart => "The start of a sleep session, naps included.",
        EventAnchorKind.Wake => "The end of a sleep session.",
        EventAnchorKind.LowTreatment => "The first carbs logged during a low.",
        EventAnchorKind.AnyBolus => "Every manual bolus, for a meal or not; automatic boluses are not.",
        _ => throw new ArgumentOutOfRangeException(nameof(anchor), anchor, null),
    };

    /// <summary>Each anchor's <c>description</c>, and the <c>rule</c> it is found by where one sentence does not say it.</summary>
    public static System.Text.Json.Nodes.JsonObject AnchorsNode() => new(Enum.GetValues<EventAnchorKind>().Select(a =>
        KeyValuePair.Create(a.ToString(), (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject
        {
            ["description"] = Description(a),
            ["rule"] = a is EventAnchorKind.LowStart or EventAnchorKind.HighStart or EventAnchorKind.LowTreatment ? EpisodeRule : null,
        })));

    /// <summary>
    /// <c>responses</c>: each anchor's kind, <c>rise</c> or <c>fall</c>; <c>figures</c>: each figure's
    /// field name (and <see cref="EventOutcome"/> wire name) with the anchors it is worked out for.
    /// </summary>
    public static System.Text.Json.Nodes.JsonObject Node()
    {
        var anchors = Enum.GetValues<EventAnchorKind>();
        return new System.Text.Json.Nodes.JsonObject
        {
            ["responses"] = new System.Text.Json.Nodes.JsonObject(anchors.Select(a =>
                KeyValuePair.Create(a.ToString(), (System.Text.Json.Nodes.JsonNode?)(Rise(a) ? "rise" : "fall")))),
            ["figures"] = new System.Text.Json.Nodes.JsonObject(AppliesTo.Select(f =>
                KeyValuePair.Create(f.Key, (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonArray(
                    [.. anchors.Where(f.Value).Select(a => (System.Text.Json.Nodes.JsonNode?)a.ToString())])))),
        };
    }
}

/// <summary>
/// A dataset that draws the events of the Meals and events groups one by one, from the event list
/// (<see cref="EventResponseDataset.ComputeAsync"/>). The list places meals, boluses and starts in
/// time, so the endpoint lists it only with <c>treatments.read</c>; without it these datasets draw nothing.
/// The comparison range's events are not listed, so it takes none.
/// </summary>
internal abstract class EventListDataset<TParameters> : ReportDataset<TParameters>
    where TParameters : EventListParameters
{
    public override string RequiredScope => Scope.GlucoseRead;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [];

    public override string? SharedRead(TParameters parameters) => EventResponseDataset.SharedReadKey(parameters);

    public override TimeSpan DefaultRange => TimeSpan.FromDays(30);

    public override TimeSpan MaxRange => LoopAnalysisDatasetRun.MaxRange;

    public override int PointBudget => EventResponseDataset.MaxEvents;

    public override IEnumerable<(string Field, string Message)> Validate(TParameters p)
    {
        foreach (var error in new EventResponseDataset().Validate(p))
            yield return error;
        if (p.ComparisonRange is not null)
            yield return ("comparisonRange", $"{Label} shows the events of the range only. Remove the comparison range, or draw it with Meals and events.");
        if (p.Group is { } group && (group < 1 || group > p.AppliedCohorts.Count))
            yield return ("group", p.AppliedCohorts.Count == 1
                ? "There is one group. Send 1, or remove the group."
                : $"Send a group number from 1 to {p.AppliedCohorts.Count}.");
    }
}

/// <summary>What the event list datasets share, whatever their parameters (<see cref="EventListDataset{TParameters}"/>).</summary>
internal static class EventListDataset
{
    /// <summary>A count of the events of group <paramref name="group"/> (1 to the most groups), as a bar field.</summary>
    internal static string EventsField(int group) => $"events{group}";

    internal static IEnumerable<ReportField> EventCountFields(string what) =>
        Enumerable.Range(1, EventResponseParameters.MaxGroups).Select(n => new ReportField(
            EventsField(n), $"Group {n}", ReportFieldKind.Number, null, $"Events of group {n} {what}; empty for a group not asked for.",
            Scope.TreatmentsRead, EventResponseDataset.GroupHue(n), Aggregate: ReportAggregate.Sum));

    /// <summary>The groups drawn, by their number as asked: every group shown, or the one <see cref="EventListParameters.Group"/> names.</summary>
    internal static IReadOnlyList<int> Shown(EventResponseDataset.EventRun run, EventListParameters parameters) =>
        [.. run.Number.Values.Order().Where(n => parameters.Group is not { } only || n == only)];

    /// <summary>The events of the groups drawn, each once, and the groups that counted each, by their number as asked.</summary>
    internal static List<(EventResponseEvent Event, IReadOnlyList<int> Groups)> Events(EventResponseDataset.EventRun run, IReadOnlyList<int> shown) =>
    [
        .. run.Report.Primary.Events
            .Select(e => (Event: e, Groups: (IReadOnlyList<int>)[.. e.Cohorts.Select(c => run.Number.GetValueOrDefault(c, c)).Where(shown.Contains).Order()]))
            .Where(e => e.Groups.Count > 0),
    ];

    /// <summary>The note for an event list the caller's scopes withheld, or null.</summary>
    internal static string? Withheld(EventResponseReport report) =>
        report.WithheldSeries.Contains(LoopAnalysisSeries.EventList) && report.Definition.Cohorts.Count > 0
            ? "Not shown: the events are drawn one by one only with the treatments.read scope, which this token does not hold."
            : null;

    /// <summary>The panel's full text: the groups as Meals and events states them, then the notes of this view.</summary>
    internal static string Summary(EventResponseDataset.EventRun run, bool useMmol, IEnumerable<string> lines) =>
        string.Join('\n', new[] { EventResponseDataset.Summarise(run.Report, run.Labels, run.Number, run.Notes, useMmol) }.Concat(lines));

    /// <remarks>
    /// With the event list withheld the output is not shown, with the reason: no rows and no figures, never a count
    /// of 0 events where the groups have events the caller cannot see one by one.
    /// </remarks>
    internal static ReportDatasetOutput Output(
        EventResponseDataset.EventRun run, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, string summary,
        IReadOnlyList<ReportFact> facts, string sentence, IReadOnlyList<ReportField> fields, int counted) =>
        Withheld(run.Report) is { } withheld ? NotShown(run, withheld, fields) : Shown(run, rows, summary, facts, sentence, fields, counted);

    private static ReportDatasetOutput NotShown(EventResponseDataset.EventRun run, string reason, IReadOnlyList<ReportField> fields) => new()
    {
        Rows = [],
        Summary = reason,
        Sentence = reason,
        Omitted = [.. fields.Where(f => f.Scope == Scope.TreatmentsRead).Select(f => new ReportOmittedField(f.Name, Scope.TreatmentsRead))],
        Window = Window(run.Report),
        Cohorts = run.Cohorts!,
    };

    private static ReportDatasetOutput Shown(
        EventResponseDataset.EventRun run, IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, string summary,
        IReadOnlyList<ReportFact> facts, string sentence, IReadOnlyList<ReportField> fields, int counted) => new()
    {
        Rows = rows,
        Summary = summary,
        Facts = facts,
        Sentence = NoTimeZone(run.Report, "Meals & events") ?? sentence,
        Context = ContextLine(run.Report, ReportFacts.Plural(counted, "event"), run.Clock),
        Omitted = run.Report.WithheldSeries.Contains(LoopAnalysisSeries.EventList)
            ? [.. fields.Where(f => f.Scope == Scope.TreatmentsRead).Select(f => new ReportOmittedField(f.Name, Scope.TreatmentsRead))]
            : [],
        Window = Window(run.Report),
        Cohorts = run.Cohorts!,
        FieldLabels = Enumerable.Range(1, run.AskedLabels.Count).ToDictionary(EventsField, n => run.AskedLabels[n - 1]),
    };
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record EventOutcomesParameters : EventListParameters
{
    public new const string Name = "event_outcomes";
}

/// <summary>
/// Each event as a point: one figure up against the state at the event along the axis, the
/// least-squares line of the figure on that state with it, for one group or every group.
/// </summary>
/// <remarks>
/// A dataset of its own rather than more axes on <see cref="EventResponseDataset"/>: its rows are
/// events, not five-minute slots from them, so its fields, marks and default bindings differ, and a
/// derived source of Meals and events keeps reading slots.
/// </remarks>
internal sealed class EventOutcomesDataset : EventListDataset<EventOutcomesParameters>
{
    public override string Label => "Each event";

    public override string Description =>
        "Each event of the Meals and events groups as a point: a figure such as the peak rise against the glucose, carbs, IOB, "
        + "minutes since the last carbs or time of day at the event, with a least-squares line.";

    /// <summary>The outcomes a point may show; the glucose at the event lies along the axis instead.</summary>
    internal static readonly IReadOnlyList<EventOutcomeInfo> Outcomes = [.. EventOutcomeInfo.All.Where(o => o.Outcome != EventOutcome.StartGlucose)];

    internal static string FitField(EventOutcomeInfo outcome) => outcome.Name + "Fit";

    /// <summary>The axis no straight line is fitted along: the time of day starts again at midnight, so 23:50 and 00:10 lie far apart on it.</summary>
    internal const string WrappingAxis = "timeOfDay";

    public override IEnumerable<(string Field, string Message)> ValidateBindings(ReportLayerBindings bindings)
    {
        if (bindings.X == WrappingAxis && bindings.Fit is not null)
            yield return ("fit", "A straight line does not fit along the time of day, which starts again at midnight. "
                + "Remove the line, or lie the points along another value.");
        else if (bindings.Fit is { } fit && bindings.Y is [var drawn, ..] && Outcomes.Any(o => o.Name == drawn) && fit != drawn + "Fit")
            yield return ("fit", $"'{fit}' is the line of another figure. Send {drawn}Fit, or remove the line.");
    }

    /// <summary>The figure the layer draws, which its sentence and facts state; the axis is in the read key already.</summary>
    public override string? ReadVariant(ReportReadShape shape) =>
        Outcomes.FirstOrDefault(o => shape.Fields?.Contains(o.Name) == true)?.Name;

    internal static readonly IReadOnlyList<ReportField> AxisFields =
    [
        new("startGlucose", "Glucose at the event", ReportFieldKind.Value, ReportField.GlucoseUnit, "The reading nearest the event, within 5 minutes.", Scope.TreatmentsRead,
            WordField: ReportField.SensorRangeWordOf("startGlucose")),
        new("grams", "Carbs", ReportFieldKind.Value, "g", "A meal's carbs; empty for other events.", Scope.TreatmentsRead),
        new("minutesSinceMeal", "Minutes since carbs", ReportFieldKind.Value, "min",
            "Minutes from the last carbs logged before the event; empty where none were read.", Scope.TreatmentsRead),
        new("iobAtEvent", "IOB at the event", ReportFieldKind.Value, "U", "Insulin on board at the event; empty where no IOB value stood.", Scope.TreatmentsRead),
        new("timeOfDay", "Time of day", ReportFieldKind.TimeOfDay, "min", "The event's local time, minutes after midnight.", Scope.TreatmentsRead),
    ];

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        .. AxisFields,
        .. Outcomes.Select(o => new ReportField(o.Name, o.Label, ReportFieldKind.Number, o.Unit, o.Description, Scope.TreatmentsRead,
            o.Insulin ? ChartColor.InsulinBolus : null,
            WordField: o.SideOf is null ? null : ReportField.SensorRangeWordOf(o.Name), Aggregate: ReportAggregate.Mean,
            Setting: o.Insulin ? ReportSetting.ProfileRelative : ReportSetting.None)),
        .. Outcomes.Select(o => new ReportField(FitField(o), $"{o.Label}: least-squares line", ReportFieldKind.Number, o.Unit,
            $"The least-squares line of {o.Label.ToLowerInvariant()} on the value the chart lies along, at the event; none along the time of day, "
            + "which starts again at midnight.", Scope.TreatmentsRead,
            ChartColor.MutedForeground, Aggregate: ReportAggregate.Mean,
            Setting: o.Insulin ? ReportSetting.ProfileRelative : ReportSetting.None)),
        new("groups", "Groups", ReportFieldKind.Category, null, "The groups that count the event, by number.", Scope.TreatmentsRead, Companion: true),
        new(ReportField.SentenceField, "Sentence", ReportFieldKind.Category, null, "One sentence that states the event's figures.", Companion: true),
    ];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Points];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark == ReportMark.Points ? new ReportLayerBindings { X = "startGlucose", Y = ["peakRise"], Fit = "peakRiseFit" } : null;

    public override async Task<ReportDatasetOutput> RunAsync(EventOutcomesParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var useMmol = request.UseMmol;
        var run = await EventResponseDataset.ComputeAsync(request, parameters, cancellationToken);
        var shown = Shown(run, parameters);
        var events = Events(run, shown);
        var lines = new List<string>();
        if (Withheld(run.Report) is { } withheld)
            lines.Add(withheld);

        var rows = events.Take(EventResponseDataset.MaxEvents).Select(e => Row(e.Event, e.Groups, useMmol)).ToList();
        var x = AxisFields.FirstOrDefault(f => f.Name == request.X);
        var bound = Outcomes.FirstOrDefault(o => request.Fields?.Contains(o.Name) ?? o.Outcome == EventOutcome.PeakRise) ?? Outcomes[0];
        string? fitSentence = null;
        var facts = new List<ReportFact>();
        if (x is not null)
        {
            var missing = rows.Count(r => r[x.Name] is null);
            rows = [.. rows.Where(r => r[x.Name] is not null).OrderBy(r => SourceNumber.Of(r[x.Name]))];
            if (missing > 0)
                lines.Add(MissingNote(x, missing, run.Report.HistoryClamped));
            foreach (var outcome in x.Name == WrappingAxis ? [] : Outcomes)
            {
                var line = Fit(rows, x.Name, outcome, out var pairs, out var r);
                foreach (var row in rows)
                    row[FitField(outcome)] = line is not null && SourceNumber.Of(row[x.Name]) is { } at ? ScaledRounding.Round(line.At(at), 4) : null;
                if (outcome == bound)
                {
                    fitSentence = FitSentence(outcome, x.ResolveUnit(useMmol), line, r, pairs, useMmol, facts);
                    facts = [.. facts.Select(f => f.Of(outcome.Name, x.Name))];
                    lines.Add(fitSentence);
                }
            }
        }

        var estimates = events.Any(e => bound.IsEstimate(e.Event) || (x?.Name == "startGlucose" && e.Event.Metrics.StartOutsideSensorRange is not null))
            ? $"The sensor showed LOW or HIGH in some events, so {(x is null ? "some points" : "some points and the line")} are estimates."
            : null;
        if (estimates is not null)
            lines.Add(estimates);

        foreach (var group in shown.Take(ReportFacts.Max - facts.Count))
            facts.Add(ReportFacts.Count(run.AskedLabels[group - 1], events.Count(e => e.Groups.Contains(group)), "events")
                .Of(string.Join('|', Outcomes.Select(o => o.Name))));
        if (events.Count > EventResponseDataset.MaxEvents)
            lines.Add($"The chart shows the first {EventResponseDataset.MaxEvents} of {events.Count} events.");

        return Output(run, [.. rows], Summary(run, useMmol, lines), facts,
            (fitSentence ?? $"{ReportFacts.Plural(events.Count, "event")}, each drawn as a point.") + (estimates is null ? "" : " " + estimates), Fields, events.Count) with
        {
            Color = parameters.Group is { } only ? EventResponseDataset.GroupHue(only) : null,
            Name = run.NameOf(parameters.Group),
            Heading = run.WordsOf(parameters.Group)?.Heading,
        };
    }

    private static Dictionary<string, object?> Row(EventResponseEvent e, IReadOnlyList<int> groups, bool useMmol)
    {
        var row = new Dictionary<string, object?>
        {
            ["startGlucose"] = Round(Glucose(e.Metrics.StartGlucose, useMmol), 1),
            ["grams"] = e.Grams,
            ["minutesSinceMeal"] = e.MinutesSinceMeal,
            ["iobAtEvent"] = Round(e.Metrics.IobAtAnchor),
            ["timeOfDay"] = TimeOnly.TryParseExact(e.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at.Hour * 60 + at.Minute : null,
            ["groups"] = string.Join(", ", groups),
            [ReportField.SentenceField] = EventResponseDataset.EventSentence(e, useMmol),
        };
        foreach (var outcome in Outcomes)
            row[outcome.Name] = Round(outcome.Value(e, useMmol), 2);
        foreach (var reading in EventOutcomeInfo.All.Where(o => o.SideOf is not null))
            row[ReportField.SensorRangeWordOf(reading.Name)] = reading.SideOf!(e.Metrics)?.ToShownText();
        return row;
    }

    internal static DerivedMath.Line? Fit(
        IEnumerable<Dictionary<string, object?>> rows, string x, EventOutcomeInfo outcome, out int pairs, out double? r)
    {
        List<(double X, double Y)> points =
        [
            .. from row in rows
               let across = SourceNumber.Of(row[x])
               let up = SourceNumber.Of(row[outcome.Name])
               where across is not null && up is not null
               select (across.Value, up.Value),
        ];
        pairs = points.Count;
        r = DerivedMath.Pearson(points);
        return DerivedMath.LeastSquares(points);
    }

    /// <summary>
    /// Why events are not drawn along <paramref name="x"/>. With minutes since carbs, none means no carbs were read
    /// before the event: for a history-clamped token that can be carbs it does not read, so the note says which.
    /// </summary>
    internal static string MissingNote(ReportField x, int missing, bool clamped)
    {
        var (it, isAre) = missing == 1 ? ("it", "is") : ("them", "are");
        return x.Name == "minutesSinceMeal"
            ? $"{ReportFacts.Plural(missing, "event")} with no carbs read before {it} {isAre} not drawn: "
                + (clamped
                    ? "this token reads only the last 24 hours, so carbs logged before that are not read."
                    : $"no carbs were logged before {it} in the range read.")
            : $"{ReportFacts.Plural(missing, "event")} with no value of {Lower(x.Label)} {isAre} not drawn.";
    }

    /// <summary>A label inside a sentence: "Time of day" as "time of day", "IOB at the event" kept.</summary>
    internal static string Lower(string label) =>
        label.Length > 1 && char.IsLower(label[1]) ? char.ToLowerInvariant(label[0]) + label[1..] : label;

    /// <summary>The scatter op's sentence (<see cref="ScatterOp"/>), for an outcome against the state at the event.</summary>
    internal static string FitSentence(
        EventOutcomeInfo outcome, ReportField x, DerivedMath.Line? line, double? r, int pairs, bool useMmol, List<ReportFact> facts)
    {
        var unit = outcome.UnitIn(useMmol);
        var words = $"{outcome.Label} against {Lower(x.Label)}";
        facts.Add(ReportFacts.Count("Events with both", pairs));
        if (r is not { } rValue || line is null)
            return $"{words}: a line needs at least {DerivedMath.MinPairs} events that vary; there {(pairs == 1 ? "is" : "are")} {ReportFacts.Plural(pairs, "event")} with both.";
        var slopeUnit = ReportDerivedOps.RatioUnit(unit, x.Unit);
        facts.Insert(0, ReportFacts.Figure("r", rValue, format: "0.00"));
        facts.Add(ReportFacts.Figure("Slope", line.Slope, slopeUnit, "0.###"));
        return $"{words}: r = {ReportDerivedOps.N(rValue, "0.00")} over {ReportFacts.Plural(pairs, "event")}. "
            + $"The least-squares line has a slope of {ReportDerivedOps.WithUnit(line.Slope, slopeUnit, "0.###")} "
            + $"and an intercept of {ReportDerivedOps.WithUnit(line.Intercept, unit)}.";
    }
}

/// <summary>A figure of each event, as the spread of a group counts it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EventOutcome>))]
internal enum EventOutcome
{
    [EnumMember(Value = "peakRise"), JsonStringEnumMemberName("peakRise")] PeakRise,
    [EnumMember(Value = "minutesToPeak"), JsonStringEnumMemberName("minutesToPeak")] MinutesToPeak,
    [EnumMember(Value = "minutesBackToStart"), JsonStringEnumMemberName("minutesBackToStart")] MinutesBackToStart,
    [EnumMember(Value = "drop"), JsonStringEnumMemberName("drop")] Drop,
    [EnumMember(Value = "nadir"), JsonStringEnumMemberName("nadir")] [Description("Lowest reading")] Nadir,
    [EnumMember(Value = "minutesToNadir"), JsonStringEnumMemberName("minutesToNadir")] [Description("Minutes to lowest")] MinutesToNadir,
    [EnumMember(Value = "glucoseAt2Hours"), JsonStringEnumMemberName("glucoseAt2Hours")] [Description("Glucose 2 hours after")] GlucoseAt2Hours,
    [EnumMember(Value = "startGlucose"), JsonStringEnumMemberName("startGlucose")] [Description("Glucose at the event")] StartGlucose,
    [EnumMember(Value = "netInsulin"), JsonStringEnumMemberName("netInsulin")] NetInsulin,
    [EnumMember(Value = "gramsPerUnit"), JsonStringEnumMemberName("gramsPerUnit")] [Description("Carbs per unit")] GramsPerUnit,
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record EventOutcomeSpreadParameters : EventListParameters
{
    public new const string Name = "event_outcome_spread";

    [Description(
        "The figure to count. Peak rise, minutes to peak and minutes back to the start are figures of meals, unannounced "
        + "rises, sensor starts and high starts; drop, lowest reading and minutes to lowest of the other events.")]
    [DisplayName("Figure")]
    public EventOutcome Outcome { get; init; } = EventOutcome.PeakRise;
}

/// <summary>
/// The spread of one figure in each group: the events counted in equal ranges of the figure, a bar
/// per group in each range, with each group's median and middle half as its figures.
/// </summary>
internal sealed class EventOutcomeSpreadDataset : EventListDataset<EventOutcomeSpreadParameters>
{
    /// <summary>The most ranges the figure is cut into; the width is a round number that keeps them under it.</summary>
    public const int MaxBins = 12;

    public override string Label => "Event outcome spread";

    public override string Description =>
        "How one figure of each event, such as the peak rise, is spread in each Meals and events group: events counted in ranges of the figure.";

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("range", "Range", ReportFieldKind.Category, null, "A range of the figure, from its lower end up to its upper end.", Scope.TreatmentsRead),
        .. EventCountFields("whose figure is in the range"),
        new(ReportField.SentenceField, "Sentence", ReportFieldKind.Category, null, "One sentence that states the range's counts.", Companion: true),
    ];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Bars];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark == ReportMark.Bars
            ? new ReportLayerBindings { X = "range", Y = [.. Enumerable.Range(1, EventResponseParameters.MaxGroups).Select(EventsField)] }
            : null;

    public override async Task<ReportDatasetOutput> RunAsync(EventOutcomeSpreadParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var useMmol = request.UseMmol;
        var outcome = EventOutcomeInfo.Of(parameters.Outcome);
        var run = await EventResponseDataset.ComputeAsync(request, parameters, cancellationToken);
        var shown = Shown(run, parameters);
        var events = Events(run, shown);
        var lines = new List<string>();
        if (Withheld(run.Report) is { } withheld)
            lines.Add(withheld);

        var values = shown.ToDictionary(g => g, g => events
            .Where(e => e.Groups.Contains(g)).Select(e => outcome.Value(e.Event, useMmol)).OfType<double>().ToList());
        var unit = outcome.UnitIn(useMmol);
        var rows = Rows(values, outcome, unit, run.AskedLabels, useMmol);

        var facts = new List<ReportFact>();
        var sentences = new List<string>();
        foreach (var group in shown.Take(ReportFacts.Max))
        {
            var label = run.AskedLabels[group - 1];
            if (outcome.Spread(events.Where(e => e.Groups.Contains(group)).Select(e => e.Event), useMmol) is not { } spread)
            {
                facts.Add(ReportFacts.Count(label, 0, "events").Of(EventsField(group)));
                sentences.Add($"{label}: no event with a {outcome.Label.ToLowerInvariant()}.");
                continue;
            }
            var format = outcome.NumberFormat(useMmol);
            var sides = spread.OutsideSensorRange;
            var about = EventResponseDataset.About(spread.PercentilesAreEstimates);
            ReportText End(double value, SensorRangeSide? side) =>
                side is { } past ? ReportText.Words(past.ToShownText()) : ReportText.Of($"{new ReportNumber(value, format)}");
            var words = sides?.P25 is not null || sides?.P75 is not null;
            ReportText middle = words
                ? ReportText.Of($"{End(spread.P25, sides?.P25)}{(sides?.P25 is null ? " " + unit : "")} to {End(spread.P75, sides?.P75)}{(sides?.P75 is null ? " " + unit : "")}")
                : ReportText.Of($"{new ReportNumber(spread.P25, format)} to {new ReportNumber(spread.P75, format)} {unit}");
            ReportText note = $"middle half {about}{middle}, {ReportFacts.Counted(spread.N, "event")}";
            facts.Add((sides?.P50 is { } median
                ? new ReportFact(label, ReportText.Words(median.ToShownText()), null, $"median, {note}")
                : ReportFacts.Figure(label, spread.P50, unit, format, $"median{(about.Length > 0 ? " (estimate)" : "")}, {note}")).Of(EventsField(group)));
            sentences.Add($"{label}: median {about}{sides?.P50?.ToShownText() ?? $"{outcome.Format(spread.P50, useMmol)} {unit}"}, {note}.");
        }
        var sentence = $"{outcome.Label} of each event. {string.Join(' ', sentences)}";
        lines.Add(sentence);
        lines.Add("Each range holds its lower end and not its upper end.");
        var missing = events.Count - values.Values.SelectMany(v => v).Count();
        if (shown.Count == 1 && missing > 0)
            lines.Add($"{ReportFacts.Plural(missing, "event")} have no {outcome.Label.ToLowerInvariant()} and are not counted.");

        return Output(run, rows, Summary(run, useMmol, lines), facts, sentence, Fields, events.Count) with { Name = run.NameOf(parameters.Group), Heading = run.WordsOf(parameters.Group)?.Heading };
    }

    /// <summary>The ranges, lowest first, every one between the lowest and highest value, so an empty range shows as one.</summary>
    internal static List<IReadOnlyDictionary<string, object?>> Rows(
        IReadOnlyDictionary<int, List<double>> values, EventOutcomeInfo outcome, string unit, IReadOnlyList<string> labels, bool useMmol)
    {
        var all = values.Values.SelectMany(v => v).ToList();
        if (all.Count == 0)
            return [];
        var width = Width(all.Min(), all.Max());
        var first = Index(all.Min(), width);
        var count = (int)(Index(all.Max(), width) - first) + 1;
        string F(double v) => Number(ScaledRounding.Round(v, 6), outcome.IsGlucose && useMmol ? "0.0" : "0.##");
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        for (var i = 0; i < count; i++)
        {
            var low = (first + i) * width;
            var high = low + width;
            var row = new Dictionary<string, object?> { ["range"] = $"{F(low)} to {F(high)} {unit}" };
            var counts = new List<string>();
            foreach (var (group, list) in values)
            {
                var n = list.Count(v => Index(v, width) == first + i);
                row[EventsField(group)] = n;
                counts.Add($"{labels[group - 1]} {ReportFacts.Plural(n, "event")}");
            }
            row[ReportField.SentenceField] = $"{outcome.Label} from {F(low)} up to {F(high)} {unit}: {string.Join(", ", counts)}.";
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>
    /// The range a value falls in, counted in widths from 0. The tolerance keeps a value on an edge, 1.4 in ranges of
    /// 0.2 say, in the range it starts rather than the one before it, which binary fractions would put it in.
    /// </summary>
    private static long Index(double value, double width) => (long)Math.Floor(value / width + 1e-9);

    /// <summary>The finest round width (1, 2 or 5 times a power of ten) that cuts the values into at most <see cref="MaxBins"/> ranges.</summary>
    internal static double Width(double min, double max)
    {
        var span = max - min;
        var power = Math.Pow(10, Math.Floor(Math.Log10(span > 0 ? span / (MaxBins - 1) : Math.Max(Math.Abs(max), 1) / 10)));
        foreach (var width in new[] { 1, 2, 5, 10, 20, 50, 100 }.Select(m => m * power))
            if (Index(max, width) - Index(min, width) + 1 <= MaxBins)
                return width;
        return 100 * power;
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record EventOccurrenceParameters : EventListParameters
{
    public new const string Name = "event_occurrence";
}

/// <summary>When the events of each group happen: counted by local hour of the day or, along the weekday, by local weekday.</summary>
internal sealed class EventOccurrenceDataset : EventListDataset<EventOccurrenceParameters>
{
    public override string Label => "When events happen";

    public override string Description => "The events of each Meals and events group counted by local hour of the day, or by local weekday.";

    private static readonly string[] Weekdays = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("hour", "Hour of the day", ReportFieldKind.TimeOfDay, "min", "Start of the local hour, minutes after midnight.", Scope.TreatmentsRead),
        new("weekday", "Weekday", ReportFieldKind.Category, null, "The local weekday, Mon to Sun.", Scope.TreatmentsRead),
        .. EventCountFields("in the hour or on the weekday"),
        new(ReportField.SentenceField, "Sentence", ReportFieldKind.Category, null, "One sentence that states the hour's or weekday's counts.", Companion: true),
    ];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Bars];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark == ReportMark.Bars
            ? new ReportLayerBindings { X = "hour", Y = [.. Enumerable.Range(1, EventResponseParameters.MaxGroups).Select(EventsField)] }
            : null;

    public override async Task<ReportDatasetOutput> RunAsync(EventOccurrenceParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var run = await EventResponseDataset.ComputeAsync(request, parameters, cancellationToken);
        var shown = Shown(run, parameters);
        var events = Events(run, shown);
        var byWeekday = request.X == "weekday";
        var lines = new List<string>();
        if (Withheld(run.Report) is { } withheld)
            lines.Add(withheld);

        var keys = events.Select(e => (e.Groups, Key: byWeekday ? WeekdayOf(e.Event) : HourOf(e.Event))).Where(e => e.Key is not null).ToList();
        var slots = byWeekday ? 7 : 24;
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        for (var slot = 0; slot < slots; slot++)
        {
            var words = byWeekday ? $"On {Weekdays[slot]}" : $"From {Clock(slot * 60)} to {Clock((slot + 1) * 60 % 1440)}";
            var row = new Dictionary<string, object?> { ["hour"] = byWeekday ? null : slot * 60, ["weekday"] = byWeekday ? Weekdays[slot] : null };
            var counts = new List<string>();
            foreach (var group in shown)
            {
                var n = keys.Count(k => k.Key == slot && k.Groups.Contains(group));
                row[EventsField(group)] = n;
                counts.Add($"{run.AskedLabels[group - 1]} {ReportFacts.Plural(n, "event")}");
            }
            row[ReportField.SentenceField] = $"{words}: {string.Join(", ", counts)}.";
            rows.Add(row);
        }

        var facts = new List<ReportFact>();
        var sentences = new List<string>();
        foreach (var group in shown.Take(ReportFacts.Max))
        {
            var label = run.AskedLabels[group - 1];
            var mine = keys.Where(k => k.Groups.Contains(group)).GroupBy(k => k.Key!.Value).Select(g => (Slot: g.Key, N: g.Count())).ToList();
            var total = mine.Sum(m => m.N);
            if (total == 0)
            {
                facts.Add(ReportFacts.Count(label, 0, "events").Of(EventsField(group)));
                sentences.Add($"{label}: no events.");
                continue;
            }
            var most = mine.Max(m => m.N);
            var where = string.Join(", ", mine.Where(m => m.N == most).OrderBy(m => m.Slot)
                .Select(m => byWeekday ? Weekdays[m.Slot] : $"{Clock(m.Slot * 60)}-{Clock((m.Slot + 1) * 60 % 1440)}"));
            facts.Add(ReportFacts.Count(label, total, "events", $"most {(byWeekday ? "on" : "in")} {where} ({most})").Of(EventsField(group)));
            sentences.Add($"{label}: {ReportFacts.Plural(total, "event")}, most {(byWeekday ? "on" : "in")} {where} ({most}).");
        }
        var sentence = string.Join(' ', sentences);
        lines.Add((byWeekday ? "By local weekday. " : "By local hour. ") + sentence);

        return Output(run, rows, Summary(run, request.UseMmol, lines), facts, sentence, Fields, events.Count) with { Name = run.NameOf(parameters.Group), Heading = run.WordsOf(parameters.Group)?.Heading };
    }

    private static int? HourOf(EventResponseEvent e) =>
        TimeOnly.TryParseExact(e.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at.Hour : null;

    /// <summary>Monday 0 to Sunday 6.</summary>
    private static int? WeekdayOf(EventResponseEvent e) =>
        DateOnly.TryParseExact(e.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? ((int)day.DayOfWeek + 6) % 7
            : null;
}
