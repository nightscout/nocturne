using System.Globalization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Reports.Datasets;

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
internal sealed class RollingFiguresDataset : IReportDataset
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
                await span.Cache.InsulinAsync(span, cancellationToken);
        });

    private static Source SourceOf(ReportRollingSource source) => source switch
    {
        ReportRollingSource.GlucoseStatistics => GlucoseStatistics,
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null),
    };

    /// <summary>
    /// The source's period facts as fields of a series: the same name, words, unit, colour and scope, judged by nothing.
    /// A grid folds the steps in one slot to their mean and carries none into a slot without one.
    /// </summary>
    private static readonly IReadOnlyList<ReportField> ValueFields =
    [
        .. GlucoseStatistics.Dataset.FieldsFor(ReportPanelKind.StatTiles)
            .Where(f => f.FlagFact?.Kind == ReportFlagFactKind.Period)
            .Select(f => f with { FlagFact = null, Aggregate = ReportAggregate.Mean }),
    ];

    public string Name => RollingFiguresParameters.Name;

    public string Label => "Rolling figures";

    public string Description => "The figures of another dataset for a number of days before each point.";

    public Type ParametersType => typeof(RollingFiguresParameters);

    public string RequiredScope => GlucoseStatistics.Dataset.RequiredScope;

    public IReadOnlyList<ReportField> Fields { get; } =
    [
        new(TimeField, "Time", ReportFieldKind.Time, null, "The time of the point, in Unix milliseconds. The figures in the row are for the days before this time."),
        .. ValueFields,
    ];

    public IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Line, ReportMark.Points, ReportMark.Bars];

    public ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        new() { X = TimeField, Y = ["timeInRangePercent"] };

    public TimeSpan DefaultRange => TimeSpan.FromDays(V4ReadLimits.MaxAnalyticsSpanDays);

    public TimeSpan MaxRange => TimeSpan.FromDays(RollingFiguresParameters.MaxRangeDays);

    public int PointBudget => MaxSteps;

    /// <summary>Each panel analyses up to <see cref="MaxSteps"/> windows, so a report holds at most two.</summary>
    public int MaxPanelsPerReport => 2;

    public ReportReadShape PanelShape(IReadOnlyList<string> columns) => GlucoseStatistics.Dataset.PanelShape(columns);

    public string? ReadVariant(ReportReadShape shape) => GlucoseStatistics.Dataset.ReadVariant(shape);

    public IEnumerable<(string Field, string Message)> Validate(ReportDatasetParameters parameters)
    {
        var p = (RollingFiguresParameters)parameters;
        if (!Enum.IsDefined(p.Source))
            yield return ("source", $"Send one of: {string.Join(", ", EnumWireNames.Names(typeof(ReportRollingSource)))}.");
        if (p.WindowDays is < 1 or > RollingFiguresParameters.MaxWindowDays)
            yield return ("windowDays", $"Send a whole number of days, 1 to {RollingFiguresParameters.MaxWindowDays}.");
        if (!Enum.IsDefined(p.Every))
            yield return ("every", $"Send one of: {string.Join(", ", EnumWireNames.Names(typeof(ReportRollingStep)))}.");
    }

    public async Task<ReportDatasetOutput> RunAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var parameters = (RollingFiguresParameters)request.Parameters;
        var source = SourceOf(parameters.Source);
        var heading = Heading(source, parameters);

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
            foreach (var field in ValueFields.Where(f => figures.ContainsKey(f.Name)))
                row[field.Name] = figures[field.Name];
            rows.Add(row);
            omitted = [.. output.Omitted.Where(o => ValueFields.Any(f => f.Name == o.Field))];
        }

        var clock = request.Clock;
        var cutNote = cut
            ? $"This shows only the last {MaxSteps} points, from {ReportFacts.Instant(ends[0], clock)}."
            : null;
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = Summarise(heading, rows, omitted, request.UseMmol, clock, cutNote),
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

    private static string Summarise(
        string heading,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        IReadOnlyList<ReportOmittedField> omitted,
        bool useMmol,
        ReportClock clock,
        string? cutNote)
    {
        var lines = new List<string> { $"{heading}. Each row is one point, with the figures for the days before it." };
        foreach (var row in rows)
        {
            var figures = ValueFields
                .Where(f => row.GetValueOrDefault(f.Name) is double)
                .Select(f => (Field: f.ResolveUnit(useMmol), Format: useMmol && f.InGlucoseUnit ? "0.0" : "0.#"))
                .Select(f => $"{f.Field.Label} {((double)row[f.Field.Name]!).ToString(f.Format, CultureInfo.InvariantCulture)}"
                    + (f.Field.Unit == "%" ? "%" : $" {f.Field.Unit}"))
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
