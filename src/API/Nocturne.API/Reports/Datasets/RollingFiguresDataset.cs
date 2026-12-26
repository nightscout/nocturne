using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Reports.Datasets;

/// <summary>A dataset whose stat tiles row has period facts, which <c>rolling_figures</c> gives over a rolling window.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportRollingSource>))]
internal enum ReportRollingSource
{
    [Description("Glucose statistics")]
    [EnumMember(Value = GlucoseStatisticsParameters.Name), JsonStringEnumMemberName(GlucoseStatisticsParameters.Name)]
    GlucoseStatistics,

    [Description("AID use")]
    [EnumMember(Value = AidUseParameters.Name), JsonStringEnumMemberName(AidUseParameters.Name)]
    AidUse,

    [Description("Device alarms")]
    [EnumMember(Value = SystemEventsParameters.Name), JsonStringEnumMemberName(SystemEventsParameters.Name)]
    SystemEvents,

    [Description("Steps")]
    [EnumMember(Value = StepsParameters.Name), JsonStringEnumMemberName(StepsParameters.Name)]
    Steps,

    [Description("Sleep")]
    [EnumMember(Value = SleepParameters.Name), JsonStringEnumMemberName(SleepParameters.Name)]
    Sleep,

    [Description("Meter readings")]
    [EnumMember(Value = MeterGlucoseParameters.Name), JsonStringEnumMemberName(MeterGlucoseParameters.Name)]
    MeterGlucose,

    [Description("Nocturne alerts")]
    [EnumMember(Value = AlertInstancesParameters.Name), JsonStringEnumMemberName(AlertInstancesParameters.Name)]
    AlertInstances,

    [Description("Compression lows")]
    [EnumMember(Value = CompressionLowsParameters.Name), JsonStringEnumMemberName(CompressionLowsParameters.Name)]
    CompressionLows,

    [Description("Heart rate")]
    [EnumMember(Value = HeartRateParameters.Name), JsonStringEnumMemberName(HeartRateParameters.Name)]
    HeartRate,

    [Description("Meal habits")]
    [EnumMember(Value = MealHabitsParameters.Name), JsonStringEnumMemberName(MealHabitsParameters.Name)]
    MealHabits,

    [Description("Fluid intake")]
    [EnumMember(Value = FluidIntakeParameters.Name), JsonStringEnumMemberName(FluidIntakeParameters.Name)]
    FluidIntake,
}

/// <summary>How far apart the steps of a <c>rolling_figures</c> series are, on the tenant's local calendar.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportRollingStep>))]
internal enum ReportRollingStep
{
    [Description("Each day")]
    [EnumMember(Value = "day"), JsonStringEnumMemberName("day")]
    Day,

    [Description("Each week")]
    [EnumMember(Value = "week"), JsonStringEnumMemberName("week")]
    Week,

    [Description("Each month")]
    [EnumMember(Value = "month"), JsonStringEnumMemberName("month")]
    Month,
}

[Description(
    "rolling_figures: the figures of another dataset for the 'windowDays' days before each point of the range. Each row is "
    + "one point: its time ('time') and each figure of the source. The last point is at the end of the range. The points "
    + "before it are one 'every' (day, week or month) apart. There are at most 60 points.")]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record RollingFiguresParameters : ReportDatasetParameters
{
    public const string Name = "rolling_figures";

    /// <summary>The longest range a series covers: half a year of steps, the longest range of any dataset.</summary>
    public const int MaxRangeDays = 183;

    /// <summary>The longest window a step's figures cover: the longest range the source reads.</summary>
    public const int MaxWindowDays = V4ReadLimits.MaxAnalyticsSpanDays;

    [Description("The dataset that gives the figures.")]
    public ReportRollingSource Source { get; init; } = ReportRollingSource.GlucoseStatistics;

    [Description("The number of days before each point that its figures are for. 1 to 90.")]
    [Range(1, MaxWindowDays)]
    public int WindowDays { get; init; } = 14;

    [Description("The time between two points: day, week or month.")]
    public ReportRollingStep Every { get; init; } = ReportRollingStep.Week;
}

/// <summary>
/// The figures of another dataset over a rolling window, at each step of the range: one row per step, with the step's
/// end and each period fact of the source's stat tiles row (<see cref="ReportField.FlagFact"/>) over the window that
/// ends there, as a read of the source over that window gives it. It is the trajectory of a goal.
/// </summary>
/// <remarks>
/// <para>
/// The steps count back from the range's end by whole local days, weeks or months in the tenant's zone, at the range
/// end's local time of day; at most <see cref="MaxSteps"/>, the latest kept. A step's window is the
/// <see cref="RollingFiguresParameters.WindowDays"/> days of 24 hours before its end, as
/// <see cref="FlagFactEvaluator.ReadAsync"/> reads the last N days, so the last row is the figure a goal is judged on now.
/// </para>
/// <para>
/// The span every window covers is read once through the run's cache (<see cref="ReportRunCache"/>), which reads a span
/// past one read's limit in pieces, and each window's read is then a slice of it. The span is at most the range,
/// <see cref="RollingFiguresParameters.MaxRangeDays"/> days, plus one window of at most
/// <see cref="RollingFiguresParameters.MaxWindowDays"/>.
/// </para>
/// </remarks>
internal sealed class RollingFiguresDataset : ReportDataset<RollingFiguresParameters>
{
    /// <summary>The most steps one series holds.</summary>
    public const int MaxSteps = 60;

    /// <summary>The row field holding the step's end.</summary>
    public const string TimeField = "time";

    /// <summary>A source: the dataset, the parameters each window reads it with, and the reads that cover a span of windows.</summary>
    private sealed record Source(
        IReportDataset Dataset, ReportDatasetParameters Parameters, Func<ReportDatasetRequest, CancellationToken, Task> ReadSpanAsync);

    private static readonly Source GlucoseStatistics = new(
        new GlucoseStatisticsDataset(),
        new GlucoseStatisticsParameters(),
        async (span, cancellationToken) =>
        {
            await span.Cache.GlucoseAsync(span, cancellationToken);
            if (span.HasScope(Scope.TreatmentsRead) && GlucoseStatisticsDataset.WantsInsulin(span.Fields))
            {
                await span.Cache.InsulinAsync(span, cancellationToken);
                if (span.HasScope(Scope.TherapyRead))
                    await span.Cache.BasalScheduleAsync(span, cancellationToken);
            }
        });

    private static readonly Source MealHabits = new(
        new MealHabitsDataset(),
        new MealHabitsParameters(),
        async (span, cancellationToken) =>
        {
            await span.Cache.InsulinAsync(span, cancellationToken);
            if (span.HasScope(Scope.GlucoseRead))
                await span.Cache.GlucoseAsync(span, cancellationToken);
        });

    /// <summary>A source the run's cache holds no read of: each window reads its own range.</summary>
    private static Source Unshared(IReportDataset dataset, ReportDatasetParameters parameters) =>
        new(dataset, parameters, (_, _) => Task.CompletedTask);

    private static readonly IReadOnlyDictionary<ReportRollingSource, Source> Sources = new Dictionary<ReportRollingSource, Source>
    {
        [ReportRollingSource.GlucoseStatistics] = GlucoseStatistics,
        [ReportRollingSource.AidUse] = Unshared(new AidUseDataset(), new AidUseParameters()),
        [ReportRollingSource.SystemEvents] = Unshared(new SystemEventsDataset(), new SystemEventsParameters()),
        [ReportRollingSource.Steps] = Unshared(new StepsDataset(), new StepsParameters()),
        [ReportRollingSource.Sleep] = Unshared(new SleepDataset(), new SleepParameters()),
        [ReportRollingSource.MeterGlucose] = Unshared(new MeterGlucoseDataset(), new MeterGlucoseParameters()),
        [ReportRollingSource.AlertInstances] = Unshared(new AlertInstancesDataset(), new AlertInstancesParameters()),
        [ReportRollingSource.CompressionLows] = Unshared(new CompressionLowsDataset(), new CompressionLowsParameters()),
        [ReportRollingSource.HeartRate] = Unshared(new HeartRateDataset(), new HeartRateParameters()),
        [ReportRollingSource.MealHabits] = MealHabits,
        [ReportRollingSource.FluidIntake] = Unshared(new FluidIntakeDataset(), new FluidIntakeParameters()),
    };

    /// <summary>The datasets a series can follow, in the order of <see cref="ReportRollingSource"/>: those with period facts.</summary>
    internal static IReadOnlyList<IReportDataset> SourceDatasets { get; } =
        [.. Enum.GetValues<ReportRollingSource>().Select(s => Sources[s].Dataset)];

    private static Source SourceOf(ReportRollingSource source) =>
        Sources.TryGetValue(source, out var found) ? found : throw new ArgumentOutOfRangeException(nameof(source), source, null);

    private static IEnumerable<ReportField> PeriodFacts(IReportDataset dataset) =>
        dataset.FieldsFor(ReportPanelKind.StatTiles).Where(f => f.FlagFact?.Kind == ReportFlagFactKind.Period);

    /// <summary>
    /// Every source's period facts as fields of a series: the same name, words, unit and colour, judged by nothing. A
    /// field takes its source's scope where it has none of its own and the source needs another than glucose statistics.
    /// A grid folds the steps in one slot to their mean and carries none into a slot without one.
    /// </summary>
    private static readonly IReadOnlyList<ReportField> ValueFields =
    [
        .. SourceDatasets.SelectMany(dataset => PeriodFacts(dataset).Select(f => f with
        {
            FlagFact = null,
            Aggregate = ReportAggregate.Mean,
            Scope = f.Scope ?? (dataset.RequiredScope == GlucoseStatistics.Dataset.RequiredScope ? null : dataset.RequiredScope),
        })),
    ];

    /// <summary>The fields of a point beside its time: <see cref="ValueFields"/>, and what says their basal is not exact.</summary>
    private static readonly IReadOnlyList<ReportField> RowFigures =
    [
        .. ValueFields,
        GlucoseStatisticsDataset.BasalEstimatedField,
        GlucoseStatisticsDataset.BasalScheduleMissingField with { Aggregate = ReportAggregate.Mean },
    ];

    public override string Label => "Rolling figures";

    public override string Description => "The figures of another dataset for a number of days before each point.";

    public override string RequiredScope => GlucoseStatistics.Dataset.RequiredScope;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new(TimeField, "Time", ReportFieldKind.Time, null, "The time of the point, in Unix milliseconds. The figures in the row are for the days before this time."),
        .. RowFigures,
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Line, ReportMark.Points, ReportMark.Bars];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        new() { X = TimeField, Y = ["timeInRangePercent"] };

    /// <summary>The source's first period fact.</summary>
    public override ReportLayerBindings? DefaultBindings(ReportMark mark, RollingFiguresParameters parameters) =>
        Sources.TryGetValue(parameters.Source, out var source)
            ? new() { X = TimeField, Y = [PeriodFacts(source.Dataset).First().Name] }
            : DefaultBindings(mark);

    public override TimeSpan DefaultRange => TimeSpan.FromDays(V4ReadLimits.MaxAnalyticsSpanDays);

    public override TimeSpan MaxRange => TimeSpan.FromDays(RollingFiguresParameters.MaxRangeDays);

    public override int PointBudget => MaxSteps;

    /// <summary>Each panel analyses up to <see cref="MaxSteps"/> windows, so a report holds at most two.</summary>
    public override int MaxPanelsPerReport => 2;

    public override ReportReadShape PanelShape(IReadOnlyList<string> columns) => GlucoseStatistics.Dataset.PanelShape(columns);

    public override string? ReadVariant(ReportReadShape shape) => GlucoseStatistics.Dataset.ReadVariant(shape);

    public override IEnumerable<(string Field, string Message)> Validate(RollingFiguresParameters p)
    {
        if (!Enum.IsDefined(p.Source))
            yield return ("source", $"Send one of: {string.Join(", ", EnumWireNames.Names(typeof(ReportRollingSource)))}.");
        if (p.WindowDays is < 1 or > RollingFiguresParameters.MaxWindowDays)
            yield return ("windowDays", $"Send a whole number of days, 1 to {RollingFiguresParameters.MaxWindowDays}.");
        if (!Enum.IsDefined(p.Every))
            yield return ("every", $"Send one of: {string.Join(", ", EnumWireNames.Names(typeof(ReportRollingStep)))}.");
    }

    public override async Task<ReportDatasetOutput> RunAsync(RollingFiguresParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var source = SourceOf(parameters.Source);
        var heading = Heading(source, parameters);

        if (!request.HasScope(source.Dataset.RequiredScope))
        {
            var refused = $"Not shown: the token does not hold the '{source.Dataset.RequiredScope}' scope that {source.Dataset.Name} needs.";
            return new ReportDatasetOutput { Rows = [], Summary = $"{heading}.\n{refused}", Sentence = refused };
        }

        if (request.HistoryClamped)
            return new ReportDatasetOutput
            {
                Rows = [],
                Summary = $"{heading}.\n{HistoryLimitedNote}",
                Sentence = HistoryLimitedNote,
            };

        var zone = (await request.Cache.ClockAsync(request, cancellationToken)).Zone ?? TimeZoneInfo.Utc;
        var (ends, cut) = StepEnds(request.From, request.To, parameters.Every, zone);
        var window = TimeSpan.FromDays(parameters.WindowDays);
        ReportDatasetRequest Over(DateTimeOffset from, DateTimeOffset to) =>
            request with { Parameters = source.Parameters, Kind = ReportPanelKind.StatTiles, From = from, To = to, X = null, Whole = false };

        await source.ReadSpanAsync(Over(ends[0] - window, ends[^1]), cancellationToken);

        var rows = new List<IReadOnlyDictionary<string, object?>>(ends.Count);
        IReadOnlyList<ReportOmittedField> omitted = [];
        foreach (var end in ends)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var output = await source.Dataset.RunAsync(Over(end - window, end), cancellationToken);
            var figures = output.Rows.Count > 0 ? output.Rows[0] : new Dictionary<string, object?>();
            var row = new Dictionary<string, object?> { [TimeField] = end.ToUnixTimeMilliseconds() };
            foreach (var field in RowFigures.Where(f => figures.ContainsKey(f.Name)))
            {
                row[field.Name] = figures[field.Name];
                if (field.WordField is { } word)
                    row[word] = figures.GetValueOrDefault(word);
            }
            rows.Add(row);
            omitted = [.. output.Omitted.Where(o => RowFigures.Any(f => f.Name == o.Field))];
        }

        var clock = request.Clock;
        var cutNote = cut
            ? $"This shows only the last {MaxSteps} points, from {ReportFacts.Instant(ends[0], clock)}."
            : null;
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = Summarise(heading, rows, omitted, request.UseMmol, clock, cutNote, request.Fields),
            Sentence = $"Each point shows the figures for {Days(parameters.WindowDays)} before it.",
            Context = $"{ReportFacts.Window(ends[0] - window, ends[^1], clock)}. {ReportFacts.Plural(rows.Count, "point")}.",
            Omitted = omitted,
            CompleteFrom = cut ? ends[0].ToUnixTimeMilliseconds() : null,
            CutNote = cutNote,
        };
    }

    internal const string HistoryLimitedNote =
        "Not shown: this token can read only the last 24 hours. The figures for each point need more days of data.";

    private static string Heading(Source source, RollingFiguresParameters parameters) =>
        $"{source.Dataset.Label} for {Days(parameters.WindowDays)} before each point, one point each {EnumWireNames<ReportRollingStep>.Of(parameters.Every)}";

    /// <summary>"the day" or "the 14 days".</summary>
    private static string Days(int days) => days == 1 ? "the day" : $"the {ReportFacts.Plural(days, "day")}";

    /// <summary>
    /// The ends of the steps from <paramref name="from"/> to <paramref name="to"/>, oldest first: <paramref name="to"/>,
    /// and each whole local day, week or month before it at its local time of day, while not before <paramref name="from"/>.
    /// At most <see cref="MaxSteps"/>, the latest; <c>Cut</c> says an earlier step was left out.
    /// </summary>
    /// <remarks>
    /// A local time that a change to summer time skips is taken an hour later; one a change back repeats is taken in
    /// standard time, as <see cref="TimeZoneInfo.ConvertTimeToUtc(DateTime, TimeZoneInfo)"/> resolves it.
    /// </remarks>
    internal static (IReadOnlyList<DateTimeOffset> Ends, bool Cut) StepEnds(
        DateTimeOffset from, DateTimeOffset to, ReportRollingStep every, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(to, zone).DateTime;
        var ends = new List<DateTimeOffset> { to };
        for (var k = 1; ; k++)
        {
            var wall = every switch
            {
                ReportRollingStep.Day => local.AddDays(-k),
                ReportRollingStep.Week => local.AddDays(-7 * k),
                _ => local.AddMonths(-k),
            };
            var end = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(wall) ? wall.AddHours(1) : wall, zone), TimeSpan.Zero);
            if (end < from)
                break;
            if (ends.Count == MaxSteps)
            {
                ends.Reverse();
                return (ends, true);
            }
            ends.Add(end);
        }
        ends.Reverse();
        return (ends, false);
    }

    /// <summary>Each point's figures: those a panel shows by default, and the <see cref="ReportField.OnRequest"/> ones <paramref name="asked"/> names.</summary>
    private static string Summarise(
        string heading,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<ReportOmittedField> omitted,
        bool useMmol,
        ReportClock clock,
        string? cutNote,
        IReadOnlyList<string>? asked)
    {
        var lines = new List<string> { $"{heading}. Each row is one point, with the figures for the days before it." };
        foreach (var row in rows)
        {
            var figures = ValueFields
                .Where(f => !f.OnRequest || asked?.Contains(f.Name) == true)
                .Where(f => row.GetValueOrDefault(f.Name) is double)
                .Select(f => (Field: f.ResolveUnit(useMmol), Format: useMmol && f.InGlucoseUnit ? "0.0" : "0.#"))
                .Select(f => f.Field.WordField is { } name && row.GetValueOrDefault(name) is string word ? $"{f.Field.Label} {word}" : $"{f.Field.Label} {((double)row[f.Field.Name]!).ToString(f.Format, CultureInfo.InvariantCulture)}"
                    + f.Field.Unit switch { null or "" => "", "%" => "%", var unit => $" {unit}" })
                .ToList();
            var at = ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds((long)row[TimeField]!), clock);
            lines.Add($"{at}: {(figures.Count == 0 ? "no data" : string.Join(", ", figures))}.");
        }
        if (cutNote is not null)
            lines.Add(cutNote);
        if (omitted.Count > 0)
            lines.Add($"Fields omitted: {string.Join(", ", omitted.Select(o => o.Field))} (scope not granted).");
        return string.Join('\n', lines);
    }
}
