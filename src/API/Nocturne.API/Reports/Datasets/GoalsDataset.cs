using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;

namespace Nocturne.API.Reports.Datasets;

[Description(
    "goals: the person's goals as steps over time, one row per step: when it came into force, when it ended (the start of "
    + "the next step, or when it was retired), its value under its fact's field in the display unit, its comparison, its due "
    + "date and when it was reached. Times are cut to the range. A proposed goal is not drawn until it is accepted, and a "
    + "declined goal never is.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GoalsParameters : ReportDatasetParameters
{
    public const string Name = "goals";

    [Description("Only the goals of one fact: its dataset and field, as the goal facts list names them. Optional; every goal when missing. With 'goal', the fact of that goal, which names the field a chart layer draws.")]
    [DisplayName("Fact")]
    public GoalFactParameter? Fact { get; init; }

    [Description("Only one goal, by its id, and the steps it follows. Optional; every goal when missing. A chart layer of one goal also sends its 'fact', or the field to draw in 'y'.")]
    [DisplayName("Goal")]
    public string? Goal { get; init; }
}

[Description("A fact a goal compares: a period fact of a dataset.")]
[DisplayName("Fact")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record GoalFactParameter
{
    [Description("The dataset of the fact, such as glucose_statistics.")]
    [JsonRequired]
    public string Dataset { get; init; } = "";

    [Description("The fact: a period fact of the dataset, such as timeInRangePercent.")]
    [JsonRequired]
    public string Field { get; init; } = "";
}

/// <summary>
/// The person's goals as steps over time, read as <c>GET /api/v4/goals</c> reads them: one row per step that came into
/// force. A step's value is held under its fact's own field (<see cref="FactFields"/>), so a step shares the axis of the
/// measure it is a goal for. A reached date, and whether a replaced step was reached, are hidden from a reader the scopes
/// or the 24-hour limit keep from the step's fact (<see cref="GoalJudging.ShowsRecord"/>, <see cref="GoalViews.StateOf"/>),
/// as the goals API hides them. A step has no met state: met is the goals API's judgement.
/// </summary>
internal sealed class GoalsDataset : ReportDataset<GoalsParameters>
{
    public override string Label => "Goals";

    public override string Description => "The person's goals as steps: each value from when it came into force to when it ended, and when it was reached.";

    public override string RequiredScope => Scope.ReportsRead;

    internal const string StartField = "start";
    internal const string EndField = "end";
    internal const string ReachedField = "reached";
    internal const string DueField = "due";
    internal const string ComparisonField = "comparison";
    internal const string GoalField = "goal";
    internal const string FactField = "fact";
    internal const string DaysField = "days";
    internal const string StateField = "state";

    /// <summary>
    /// The datasets whose period facts a goal may name: those <c>rolling_figures</c> follows, which draws a goal's
    /// trajectory. <c>GoalsDatasetTests</c> holds it equal to the registry's datasets with period facts.
    /// </summary>
    internal static IReadOnlyList<IReportDataset> FactSources => RollingFiguresDataset.SourceDatasets;

    /// <summary>
    /// Each period fact a goal may name, by dataset and field, as the goals field its steps' values are held in: the
    /// fact's name, label, unit and colour, and no scope, since a goal's value is not the person's data.
    /// </summary>
    internal static readonly IReadOnlyDictionary<(string Dataset, string Field), ReportField> FactFields =
        FactSources.SelectMany(dataset => FlagFacts.Of(dataset)
                .Where(f => f.FlagFact!.Kind == ReportFlagFactKind.Period)
                .Select(f => (Key: (dataset.Name, f.Name), Field: new ReportField(
                    f.Name, f.Label, f.Kind, f.Unit, $"The goal's value of {f.Label}, for a goal of that fact.", Color: f.Color,
                    Aggregate: ReportAggregate.Last))))
            .ToDictionary(x => x.Key, x => x.Field);

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new(StartField, "Start", ReportFieldKind.Time, null,
            "When the step came into force: when an owner set it or accepted it. The start of the range for a step in force before it."),
        new(EndField, "End", ReportFieldKind.Time, null,
            "When the step ended: the start of the next step, or when it was retired. The end of the range for a step still in force after it."),
        .. FactFields.Values,
        new(ReachedField, "Reached", ReportFieldKind.Time, null,
            "When the daily check first found the step met. Empty when it never was, when it was outside the range, or when your access does not reach its fact."),
        new(DueField, "Due", ReportFieldKind.Time, null,
            "The start of the step's due date, local time. Empty for a step with no due date, or one outside the range."),
        new(ComparisonField, "Comparison", ReportFieldKind.Category, null, "at_least or at_most: how the figure is compared with the value."),
        new(FactField, "Fact", ReportFieldKind.Category, null, "The fact the goal compares, in words."),
        new(DaysField, "Days", ReportFieldKind.Number, null, "The last N days the goal's figure covers.", Aggregate: ReportAggregate.Last),
        new(StateField, "State", ReportFieldKind.Category, null,
            "active, reached (replaced after it was reached), retired, or replaced: a goal a next step replaced, when your access does not reach its fact."),
        new(GoalField, "Goal", ReportFieldKind.Category, null, "The goal's id."),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Steps, ReportMark.Points];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => DefaultBindings(mark, new GoalsParameters());

    /// <summary>
    /// Steps of the goals' values, reached steps marked; or the due dates as points. A layer that reads one fact draws
    /// that fact's field. A layer with no fact has no y: no fact's values are the goals' values.
    /// </summary>
    public override ReportLayerBindings? DefaultBindings(ReportMark mark, GoalsParameters parameters)
    {
        string[]? y = parameters.Fact is { } fact && FactFields.TryGetValue((fact.Dataset, fact.Field), out var field)
            ? [field.Name]
            : null;
        return mark switch
        {
            ReportMark.Steps => new ReportLayerBindings { Start = StartField, End = EndField, Y = y, Reached = ReachedField },
            ReportMark.Points => new ReportLayerBindings { X = DueField, Y = y },
            _ => null,
        };
    }

    /// <summary>
    /// A layer draws the value of its goals' fact, which only <c>fact</c> or the layer's own <c>y</c> can name: the spec is
    /// checked without reading the goals.
    /// </summary>
    public override IEnumerable<(string Field, string Message)> ValidateLayer(GoalsParameters parameters, ReportMark mark, IReadOnlySet<string> sentBindings)
    {
        if (parameters.Fact is null && !sentBindings.Contains("y"))
            yield return ("fact", parameters.Goal is not null
                ? "Send the fact of the goal with its id, or send the field to draw in 'y'."
                : "Send the fact whose goals the layer draws, or send the field to draw in 'y'.");
    }

    /// <summary>A layer that reads one fact's goals holds the goals' values only under that fact's field.</summary>
    public override IEnumerable<(string Field, string Message)> ValidateBindings(ReportLayerBindings bindings, GoalsParameters parameters)
    {
        if (parameters.Fact is not { } fact || !FactFields.TryGetValue((fact.Dataset, fact.Field), out var chosen))
            yield break;
        var factNames = FactFields.Values.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var others = (bindings.Y ?? []).Where(name => name != chosen.Name && factNames.Contains(name)).ToList();
        if (others.Count > 0)
            yield return ("y", $"This layer reads only the goals of {chosen.Label}. Their values are in '{chosen.Name}', not in "
                + $"{string.Join(", ", others.Select(name => $"'{name}'"))}. Send [\"{chosen.Name}\"].");
    }

    public override TimeSpan DefaultRange => TimeSpan.FromDays(V4ReadLimits.MaxAnalyticsSpanDays);

    /// <summary>
    /// The longest range a goals layer reads: the range of <c>rolling_figures</c>, so one chart panel holds a goal's steps
    /// over its rolling figure. The dataset reads the goals alone, no time series.
    /// </summary>
    internal const int MaxRangeDays = 183;

    public override TimeSpan MaxRange => TimeSpan.FromDays(MaxRangeDays);

    public override int PointBudget => 500;

    public override IEnumerable<(string Field, string Message)> Validate(GoalsParameters goals)
    {
        if (goals.Goal is { } goal && !Guid.TryParse(goal, out _))
            yield return ("goal", $"'{Shorten(goal)}' is not a goal id. Send the id of a goal, as the goals list gives it.");
        if (goals.Fact is not { } fact)
            yield break;

        if (FactSources.FirstOrDefault(d => d.Name == fact.Dataset) is not { } dataset)
        {
            yield return ("fact.dataset", $"'{Shorten(fact.Dataset)}' has no facts a goal can name. Send one of: {string.Join(", ", FactSources.Select(d => d.Name))}.");
            yield break;
        }
        if (!FactFields.ContainsKey((fact.Dataset, fact.Field)))
            yield return ("fact.field", $"'{Shorten(fact.Field)}' is not a fact of {dataset.Label} that a goal can name. "
                + $"Send one of: {string.Join(", ", FactFields.Keys.Where(k => k.Dataset == dataset.Name).Select(k => k.Field))}.");
    }

    private static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "...";

    public override async Task<ReportDatasetOutput> RunAsync(GoalsParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var services = request.Services;
        var all = await services.GetRequiredService<IGoalRepository>().GetAllAsync(cancellationToken);
        var zone = request.Zone ?? (await services.GetRequiredService<TenantClockResolver>().ResolveAsync(cancellationToken)).Zone ?? TimeZoneInfo.Utc;
        var clock = new ReportClock(zone, request.Hour12, request.Region);

        var from = request.From.ToUnixTimeMilliseconds();
        var to = request.To.ToUnixTimeMilliseconds();
        var steps = Steps(all, parameters, from, to);
        var judge = services.GetRequiredService<GoalJudge>();
        var reader = new GoalReader(request.GrantedScopes, request.HistoryClamped);

        var rows = new List<IReadOnlyDictionary<string, object?>>(steps.Count);
        var lines = new List<string>(steps.Count);
        foreach (var step in steps)
        {
            var goal = step.Goal;
            var fact = FactFields[(goal.Dataset, goal.Field)];
            var field = fact.ResolveUnit(request.UseMmol);
            var value = fact.InGlucoseUnit ? ReportGlucose.Scale(goal.Value, request.UseMmol) : goal.Value;
            var showsRecord = judge.Gate(goal, reader).ShowsRecord;
            long? reached = showsRecord && goal.ReachedAt is { } at ? Mills(at) : null;
            long? due = goal.DueOn is { } day ? LocalSlotBinning.DayStartMills(day, zone) : null;
            rows.Add(new Dictionary<string, object?>
            {
                [StartField] = Math.Max(step.Start, from),
                [EndField] = Math.Min(step.End ?? to, to),
                [field.Name] = value,
                [ReachedField] = Within(reached, from, to),
                [DueField] = Within(due, from, to),
                [ComparisonField] = ComparisonWire(goal.Comparison),
                [FactField] = field.Label,
                [DaysField] = goal.Days,
                [StateField] = StateWire(GoalViews.StateOf(goal, showsRecord)),
                [GoalField] = goal.Id.ToString(),
            });
            lines.Add(Sentence(goal, field, value, step, reached, clock));
        }

        var goalCount = steps.Select(s => s.Goal.Id).Distinct().Count();
        var heading = OnOtherFact(all, parameters) is { } other
            ? $"Goals: the goal with this id is a goal of {other.Label}, not of {FactFields[(parameters.Fact!.Dataset, parameters.Fact.Field)].Label}. The layer draws no steps."
            : parameters.Goal is not null && goalCount == 0
                ? "Goals: no goal with this id came into force in the range."
                : $"Goals: {ReportFacts.Plural(rows.Count, "step")} in the range.";
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = lines.Count == 0 ? heading : $"{heading}\n{string.Join('\n', lines)}",
            Context = $"{clock.Date(request.From)} to {clock.Date(request.To)}. {ReportFacts.Plural(rows.Count, "step")}.",
        };
    }

    /// <summary>One step of a goal: the goal, when it came into force and when it ended (null while in force), Unix milliseconds.</summary>
    internal sealed record GoalStepSpan(Goal Goal, long Start, long? End);

    /// <summary>
    /// The steps the parameters name that came into force and cross <paramref name="from"/> to <paramref name="to"/>, by
    /// start. A goal still in force has no end, past its due date too. A proposed goal has not come into force, and a
    /// declined one never does; a goal on a fact the dataset has no field for is not drawn. The rows cut each step, its
    /// reached time and its due date to the range, as <see cref="LaneDataset.Clip"/> cuts a span, so a chart draws none
    /// of them outside its plot.
    /// </summary>
    internal static IReadOnlyList<GoalStepSpan> Steps(IReadOnlyList<Goal> all, GoalsParameters parameters, long from, long to)
    {
        var chosen = Chosen(all, parameters);
        return
        [
            .. chosen
                .Where(g => g.State is GoalState.Active or GoalState.Reached or GoalState.Retired && FactFields.ContainsKey((g.Dataset, g.Field)))
                .Select(g => g.AgreedAt is { } agreed ? new GoalStepSpan(g, Mills(agreed), EndOf(g)) : null)
                .OfType<GoalStepSpan>()
                .Where(s => s.Start < to && (s.End ?? long.MaxValue) > from)
                .OrderBy(s => s.Start),
        ];
    }

    private static long? Within(long? at, long from, long to) => at >= from && at <= to ? at : null;

    /// <summary>The goals of one fact, or one goal and the steps it follows; with both, the steps of the goal on that fact.</summary>
    private static IEnumerable<Goal> Chosen(IReadOnlyList<Goal> all, GoalsParameters parameters)
    {
        var chosen = Chain(all, parameters) ?? all;
        return parameters.Fact is { } fact ? chosen.Where(g => g.Dataset == fact.Dataset && g.Field == fact.Field) : chosen;
    }

    private static IReadOnlyList<Goal>? Chain(IReadOnlyList<Goal> all, GoalsParameters parameters)
    {
        if (parameters.Goal is null || !Guid.TryParse(parameters.Goal, out var id))
            return null;

        var byId = all.ToDictionary(g => g.Id);
        var chain = new List<Goal>();
        for (var step = byId.GetValueOrDefault(id); step is not null && !chain.Contains(step);
             step = step.PreviousGoalId is { } previous ? byId.GetValueOrDefault(previous) : null)
            chain.Add(step);
        return chain;
    }

    /// <summary>The fact of the goal the parameters name, when it is not the fact they name.</summary>
    private static ReportField? OnOtherFact(IReadOnlyList<Goal> all, GoalsParameters parameters) =>
        parameters.Fact is { } fact && Chain(all, parameters) is [var goal, ..]
            && (goal.Dataset, goal.Field) != (fact.Dataset, fact.Field) && FactFields.TryGetValue((goal.Dataset, goal.Field), out var field)
            ? field
            : null;

    private static long? EndOf(Goal goal) => goal.State != GoalState.Active && goal.EndedAt is { } ended ? Mills(ended) : null;

    private static long Mills(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    internal static string ComparisonWire(GoalComparison comparison) => comparison switch
    {
        GoalComparison.AtLeast => "at_least",
        GoalComparison.AtMost => "at_most",
        _ => throw new ArgumentOutOfRangeException(nameof(comparison), comparison, null),
    };

    internal static string StateWire(GoalState state) => state switch
    {
        GoalState.Active => "active",
        GoalState.Reached => "reached",
        GoalState.Retired => "retired",
        GoalState.Replaced => "replaced",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Only a goal that came into force is a step."),
    };

    /// <summary>
    /// The step as it is, not cut to the range: "Time in consensus range at least 70 %, over 14 days, from 2026-09-19 to
    /// 2026-10-19. Due 2026-10-15. Reached 2026-10-10." A step still in force is "since" its start.
    /// </summary>
    private static string Sentence(Goal goal, ReportField field, double value, GoalStepSpan step, long? reached, ReportClock clock)
    {
        var comparison = goal.Comparison == GoalComparison.AtLeast ? "at least" : "at most";
        var amount = value.ToString("0.##", CultureInfo.InvariantCulture);
        var start = clock.Date(DateTimeOffset.FromUnixTimeMilliseconds(step.Start));
        var words = $"{field.Label} {comparison} {amount}{(field.Unit is { } unit ? $" {unit}" : "")}, over {ReportFacts.Plural(goal.Days, "day")}, "
            + (step.End is { } end ? $"from {start} to {clock.Date(DateTimeOffset.FromUnixTimeMilliseconds(end))}." : $"since {start}.");
        if (goal.DueOn is { } due)
            words += $" Due {clock.Date(due)}.";
        return reached is { } at ? $"{words} Reached {clock.Date(DateTimeOffset.FromUnixTimeMilliseconds(at))}." : words;
    }
}
