using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record HeartRateParameters : ReportDatasetParameters
{
    public const string Name = "heart_rate";
}

/// <summary>
/// Heart rate over time from the minute averages the activity report reads
/// (<see cref="IHeartRateService.GetHeartRateMinuteAveragesByDateRangeAsync"/>), one row per slot that
/// holds any: their mean, lowest and highest.
/// </summary>
/// <remarks>
/// Read through the request's own service, so RLS decides what a reader sees: <c>heart_rates</c> is
/// shared under <c>heartrate.read</c> and clamped to the last 24 hours like every time series
/// (<see cref="ShareDataCategories"/>).
/// </remarks>
internal sealed class HeartRateDataset : ReportDataset<HeartRateParameters>
{
    private const int Budget = 1500;

    public override string Label => "Heart rate";

    public override string Description => "Heart rate over time, in beats a minute.";

    public override string RequiredScope => Scope.HeartRateRead;

    private static readonly IReadOnlyList<ReportField> SlotFields =
    [
        new("time", "Time", ReportFieldKind.Time, null, "Start of the slot, Unix milliseconds."),
        new("bpm", "Heart rate", ReportFieldKind.Number, "bpm", "The mean of the minute averages in the slot.", Color: ChartColor.HeartRate, Aggregate: ReportAggregate.Mean),
        new("bpmMin", "Heart rate, lowest", ReportFieldKind.Number, "bpm", "The lowest minute average in the slot.", Aggregate: ReportAggregate.Min),
        new("bpmMax", "Heart rate, highest", ReportFieldKind.Number, "bpm", "The highest minute average in the slot.", Aggregate: ReportAggregate.Max),
    ];

    /// <summary>The coverage of <c>meanHeartRate</c>: a day with no heart rate is not in its mean.</summary>
    internal const string CoverageField = "heartRateDaysPercent";

    private static readonly IReadOnlyList<ReportField> TileFields =
    [
        new("meanHeartRate", "Mean heart rate", ReportFieldKind.Number, "bpm",
            "The mean of the minute averages over the range, each minute with a heart rate counted once; a watch worn "
            + "only by day reads higher than one worn day and night.", Color: ChartColor.HeartRate)
            { FlagFact = new ReportFlagFact(ReportFlagFactKind.Period, ReportRangeFamily.None, CoverageField) },
        new(CoverageField, "Days with heart rate", ReportFieldKind.Percent, "%",
            "The local days with a heart rate, as a percent of the range's length in days, at most 100.")
            { FlagFact = ReportFlagFact.Period },
    ];

    public override IReadOnlyList<ReportField> Fields { get; } = [.. SlotFields, .. TileFields];

    public override IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) =>
        kind == ReportPanelKind.StatTiles ? TileFields : SlotFields;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Line, ReportMark.Band, ReportMark.Points];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark switch
    {
        ReportMark.Band => new ReportLayerBindings { X = "time", Y = ["bpm"], Edges = ["bpmMin", "bpmMax"] },
        ReportMark.Line or ReportMark.Points => new ReportLayerBindings { X = "time", Y = ["bpm"] },
        _ => null,
    };

    public override TimeSpan DefaultRange => TimeSpan.FromDays(1);

    public override int PointBudget => Budget;

    public override string? ReadVariant(ReportReadShape shape) => shape.Whole ? "whole" : null;

    public override bool FoldsWhole => true;

    public override async Task<ReportDatasetOutput> RunAsync(HeartRateParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var minutes = (await request.Services.GetRequiredService<IHeartRateService>().GetHeartRateMinuteAveragesByDateRangeAsync(
            request.From.UtcDateTime, request.To.UtcDateTime, cancellationToken)).Where(h => h.Bpm > 0).ToList();
        if (minutes.Count > 0)
            request.ReadLog.Record(ReportReadCategory.HeartRate, minutes.Count);
        if (request.Kind == ReportPanelKind.StatTiles)
            return await TilesAsync(minutes, request, cancellationToken);

        var interval = request.Whole ? 1 : GlucoseSeriesDataset.IntervalFor(request.From, request.To, 1, Budget);
        var cut = request.Whole && minutes.Count > ReportDatasetRequest.MaxWholeRows;
        var drawn = cut ? minutes.Take(ReportDatasetRequest.MaxWholeRows) : minutes;
        var rows = Slots(drawn.Select(h => (Mills: ReportTime.Mills(h.Timestamp), Value: (double)h.Bpm)),
                request.From.ToUnixTimeMilliseconds(), interval)
            .Select(s => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
            {
                ["time"] = s.Start,
                ["bpm"] = ScaledRounding.Round(s.Values.Average(), 1),
                ["bpmMin"] = s.Values.Min(),
                ["bpmMax"] = s.Values.Max(),
            }).ToList();

        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(minutes.Count, "minute")} with a heart rate.";
        if (minutes.Count == 0)
            return new ReportDatasetOutput { Rows = [], Summary = "No heart rate in this period.", Sentence = "No heart rate in this period.", Context = context };

        var values = minutes.Select(m => (double)m.Bpm).ToList();
        var mean = values.Average();
        string B(double v) => Number(v, "0");
        var sentence = $"Heart rate: mean {B(mean)} bpm, from {B(values.Min())} to {B(values.Max())} bpm, over {ReportFacts.Plural(minutes.Count, "minute")}.";
        string? cutNote = cut
            ? $"Only the first {ReportDatasetRequest.MaxWholeRows} minutes are drawn, to "
                + $"{ReportFacts.Instant(ReportTime.Utc(minutes[ReportDatasetRequest.MaxWholeRows - 1].Timestamp), request.Clock)}."
            : null;
        return new ReportDatasetOutput
        {
            Rows = rows,
            CutNote = cutNote,
            Summary = sentence + (interval > 1 ? $"\nEach row is {interval} minutes." : "") + (cutNote is null ? "" : $"\n{cutNote}"),
            Facts =
            [
                new ReportFact("Mean", B(mean), "bpm", About: ["bpm"]),
                new ReportFact("Lowest", B(values.Min()), "bpm", "minute average", ["bpm|bpmMin"]),
                new ReportFact("Highest", B(values.Max()), "bpm", "minute average", ["bpm|bpmMax"]),
                ReportFacts.Count("Minutes", minutes.Count).Of("bpm"),
            ],
            Sentence = sentence,
            SentenceAbout = ["bpm"],
            Context = context,
            Resolution = new ReportResolution(1, interval, minutes.Count, rows.Count, interval > 1 || cut),
        };
    }

    /// <summary>The mean heart rate over the minutes with one, and the share of the range's days that have one.</summary>
    private static async Task<ReportDatasetOutput> TilesAsync(IReadOnlyList<HeartRate> minutes, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var placed = await HealthDays.ZoneAsync(request, cancellationToken);
        var zone = placed ?? TimeZoneInfo.Utc;
        var days = HealthDays.Of(request);
        var withHeartRate = minutes.Select(m => LocalSlotBinning.LocalDay(ReportTime.Mills(m.Timestamp), zone)).Distinct().Count();
        double? mean = minutes.Count == 0 ? null : ScaledRounding.Round(minutes.Average(m => (double)m.Bpm), 0);
        var row = new Dictionary<string, object?>
        {
            ["meanHeartRate"] = mean,
            [CoverageField] = minutes.Count == 0 ? null : HealthDays.Percent(withHeartRate, days),
        };

        var window = ReportFacts.Window(request.From, request.To, request.Clock);
        var sentence = mean is { } bpm
            ? $"Heart rate: mean {Number(bpm, "0")} bpm, over {ReportFacts.Plural(withHeartRate, "day")} with a heart rate in {ReportFacts.Number(days)}."
            : "No heart rate in this period.";
        return new ReportDatasetOutput
        {
            Rows = [row],
            Summary = $"Heart rate from {window}.\n{sentence}" + (placed is null ? $"\n{HealthDays.UtcDaysLine}" : ""),
            Facts = mean is { } value
                ? [new ReportFact("Mean heart rate", Number(value, "0"), "bpm", $"{ReportFacts.Plural(withHeartRate, "day")} with a heart rate in {ReportFacts.Number(days)}", ["meanHeartRate"])]
                : [],
            Sentence = sentence,
            Context = $"{window}. {ReportFacts.Plural(minutes.Count, "minute")} with a heart rate.",
        };
    }

    /// <summary>The values in each <paramref name="interval"/>-minute slot counted from <paramref name="from"/>, slots with none left out.</summary>
    internal static List<(long Start, List<double> Values)> Slots(IEnumerable<(long Mills, double Value)> values, long from, int interval)
    {
        var width = interval * LocalSlotBinning.MinuteMs;
        return
        [
            .. values.GroupBy(v => from + (long)Math.Floor((v.Mills - from) / (double)width) * width)
                .OrderBy(g => g.Key)
                .Select(g => (g.Key, g.Select(v => v.Value).ToList())),
        ];
    }

    private static string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record StepsParameters : ReportDatasetParameters
{
    public const string Name = "steps";
}

/// <summary>
/// Steps over time, added up in each slot, as the dashboard adds them: a record that may be a running
/// counter (<see cref="StepCount.IsPossibleRunningTotal"/>) is left out. Read through the request's own
/// service, so RLS decides what a reader sees: <c>step_counts</c> is shared under <c>stepcount.read</c>
/// and clamped like every time series.
/// </summary>
internal sealed class StepsDataset : ReportDataset<StepsParameters>
{
    private const int Budget = 1500;

    /// <summary>The finest slot steps are added up in: a record often covers a quarter of an hour.</summary>
    private const int MinimumMinutes = 15;

    /// <summary>The slot widths, so a bar is a part of the clock: the finest one that keeps the rows within the budget.</summary>
    private static readonly int[] SlotMinutes = [15, 30, 60, 120, 180, 360, 720, 1440];

    public override string Label => "Steps";

    public override string Description => "Steps over time, added up in each slot.";

    public override string RequiredScope => Scope.StepCountRead;

    private static readonly IReadOnlyList<ReportField> SlotFields =
    [
        new("time", "Time", ReportFieldKind.Time, null, "Start of the slot, Unix milliseconds."),
        new("steps", "Steps", ReportFieldKind.Number, "steps", "The steps recorded in the slot.", Color: ChartColor.Steps, Aggregate: ReportAggregate.Sum),
    ];

    /// <summary>The coverage of <c>stepsPerDay</c>: a day with no step record is not in its mean.</summary>
    internal const string CoverageField = "stepDaysPercent";

    private static readonly IReadOnlyList<ReportField> TileFields =
    [
        new("stepsPerDay", "Steps per day", ReportFieldKind.Number, "steps",
            "The mean of the steps recorded on each local day of the range that has a step record.", Color: ChartColor.Steps)
            { FlagFact = new ReportFlagFact(ReportFlagFactKind.Period, ReportRangeFamily.None, CoverageField) },
        new(CoverageField, "Days with steps", ReportFieldKind.Percent, "%", "The local days with a step record, as a percent of the range's length in days, at most 100.")
            { FlagFact = ReportFlagFact.Period },
    ];

    public override IReadOnlyList<ReportField> Fields { get; } = [.. SlotFields, .. TileFields];

    public override IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) =>
        kind == ReportPanelKind.StatTiles ? TileFields : SlotFields;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Bars, ReportMark.Line];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Bars or ReportMark.Line ? new ReportLayerBindings { X = "time", Y = ["steps"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(7);

    public override int PointBudget => Budget;

    public override string? ReadVariant(ReportReadShape shape) => shape.Whole ? "whole" : null;

    public override bool FoldsWhole => true;

    public override async Task<ReportDatasetOutput> RunAsync(StepsParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var records = (await request.Services.GetRequiredService<IStepCountService>().GetStepCountsByDateRangeAsync(
                request.From.UtcDateTime, request.To.UtcDateTime, cancellationToken: cancellationToken))
            .Where(s => s.Metric > 0 && !s.IsPossibleRunningTotal()).ToList();
        if (records.Count > 0)
            request.ReadLog.Record(ReportReadCategory.StepCount, records.Count);
        if (request.Kind == ReportPanelKind.StatTiles)
            return await TilesAsync(records, request, cancellationToken);

        var needed = request.Whole ? MinimumMinutes : GlucoseSeriesDataset.IntervalFor(request.From, request.To, MinimumMinutes, Budget);
        var interval = SlotMinutes.First(m => m >= needed || m == SlotMinutes[^1]);
        var slots = HeartRateDataset.Slots(
            records.Select(s => (ReportTime.Mills(s.Timestamp), (double)s.Metric)),
            request.From.ToUnixTimeMilliseconds(), interval);
        var rows = slots.Select(s => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["time"] = s.Start,
            ["steps"] = s.Values.Sum(),
        }).ToList();

        var total = records.Sum(r => r.Metric);
        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(records.Count, "step record")}.";
        if (records.Count == 0)
            return new ReportDatasetOutput { Rows = [], Summary = "No steps in this period.", Sentence = "No steps in this period.", Context = context };

        var most = slots.MaxBy(s => s.Values.Sum());
        var slotWords = interval % 60 == 0 ? ReportFacts.Plural(interval / 60, "hour") : $"{interval} minutes";
        var sentence = $"Steps: {total.ToString("N0", CultureInfo.InvariantCulture)} in the period; the most in one slot of {slotWords}, "
            + $"{most.Values.Sum().ToString("N0", CultureInfo.InvariantCulture)}, from {ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds(most.Start), request.Clock)}.";
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = sentence,
            Facts =
            [
                ReportFacts.Count("Total", total, "steps").Of("steps"),
                new ReportFact("Most in a slot", most.Values.Sum().ToString("0", CultureInfo.InvariantCulture), "steps",
                    $"{slotWords}, from {ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds(most.Start), request.Clock)}", ["steps"]),
            ],
            Sentence = sentence,
            SentenceAbout = ["steps"],
            Context = context,
            Resolution = new ReportResolution(MinimumMinutes, interval, records.Count, rows.Count, interval > MinimumMinutes),
        };
    }

    /// <summary>The steps per day over the local days that have a step record, and the share of the range's days that do.</summary>
    private static async Task<ReportDatasetOutput> TilesAsync(IReadOnlyList<StepCount> records, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var placed = await HealthDays.ZoneAsync(request, cancellationToken);
        var zone = placed ?? TimeZoneInfo.Utc;
        var days = HealthDays.Of(request);
        var byDay = records.GroupBy(r => LocalSlotBinning.LocalDay(ReportTime.Mills(r.Timestamp), zone)).ToList();
        double? perDay = byDay.Count == 0 ? null : ScaledRounding.Round(byDay.Sum(d => (double)d.Sum(r => r.Metric)) / byDay.Count, 0);
        double? covered = byDay.Count == 0 ? null : HealthDays.Percent(byDay.Count, days);
        var row = new Dictionary<string, object?> { ["stepsPerDay"] = perDay, [CoverageField] = covered };

        var window = ReportFacts.Window(request.From, request.To, request.Clock);
        var sentence = perDay is { } mean
            ? $"Steps: {mean.ToString("N0", CultureInfo.InvariantCulture)} a day, over {ReportFacts.Plural(byDay.Count, "day")} with steps in {ReportFacts.Number(days)}."
            : "No steps in this period.";
        return new ReportDatasetOutput
        {
            Rows = [row],
            Summary = $"Steps from {window}.\n{sentence}" + (placed is null ? $"\n{HealthDays.UtcDaysLine}" : ""),
            Facts = perDay is { } value
                ? [new ReportFact("Steps per day", value.ToString("0", CultureInfo.InvariantCulture), "steps", $"{byDay.Count} days with steps in {ReportFacts.Number(days)}", ["stepsPerDay"])]
                : [],
            Sentence = sentence,
            Context = $"{window}. {ReportFacts.Plural(records.Count, "step record")}.",
        };
    }
}

/// <summary>The local days a health figure per day or per night is counted over.</summary>
internal static class HealthDays
{
    /// <summary>The request's zone, else the tenant's; null when there is neither, and the days are UTC days.</summary>
    public static async Task<TimeZoneInfo?> ZoneAsync(ReportDatasetRequest request, CancellationToken cancellationToken) =>
        request.Zone ?? (await request.Services.GetRequiredService<TenantClockResolver>().ResolveAsync(cancellationToken)).Zone;

    /// <summary>The line a summary adds when <see cref="ZoneAsync"/> found no zone.</summary>
    public const string UtcDaysLine = "Days are UTC days: no time zone is set in the profile.";

    /// <summary>
    /// The range's length in days of 24 hours: what a count of local days with data is a share of. A range touches one
    /// more local day than its length when it does not start at midnight, so a count of the days it touches would put
    /// a person with data every day under 100%.
    /// </summary>
    public static double Of(ReportDatasetRequest request) => (request.To - request.From).TotalDays;

    /// <summary><paramref name="with"/> days as a percent of <paramref name="days"/>, at most 100.</summary>
    public static double? Percent(int with, double days) =>
        days <= 0 ? null : ScaledRounding.Round(Math.Min(100, with * 100.0 / days), 1);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SleepParameters : ReportDatasetParameters
{
    public const string Name = "sleep";
}

/// <summary>
/// Each sleep session: as a span in a lane, or as hours of sleep on the local night it ended. The heart
/// rate, HRV, breathing and oxygen figures a session carries are not served: they would show a heart
/// rate to a reader without <c>heartrate.read</c>. Read through the request's own repository, so RLS
/// decides what a reader sees: <c>sleep_sessions</c> is hidden from shares and clamped for a member by
/// its end (<see cref="ShareDataCategories.HiddenSpanEndColumns"/>).
/// </summary>
internal sealed class SleepDataset : ReportDataset<SleepParameters>
{
    /// <summary>The most sessions a panel reads: more than one a night over the longest range.</summary>
    private const int MaxSessions = 1000;

    public override string Label => "Sleep";

    public override string Description => "Each sleep session, as a span or as hours of sleep on the night it ended.";

    public override string RequiredScope => Scope.SleepRead;

    private static readonly IReadOnlyList<ReportField> SessionFields =
    [
        new("start", "Start", ReportFieldKind.Time, null, "When the session started, Unix milliseconds."),
        new("end", "End", ReportFieldKind.Time, null, "When the session ended, Unix milliseconds."),
        new("kind", "Kind", ReportFieldKind.Category, null, "Overnight, nap, rest or unknown.", ColorField: "color"),
        new("night", "Night", ReportFieldKind.Day, null, "The local day the session ended: its midnight, Unix milliseconds."),
        new("totalSleep", "Sleep", ReportFieldKind.Number, "h", "Hours asleep in the session.", Color: ChartColor.ActivitySleep, Aggregate: ReportAggregate.Sum),
        new("deepSleep", "Deep sleep", ReportFieldKind.Number, "h", "Hours of deep sleep; empty where the source does not tell stages apart.", Aggregate: ReportAggregate.Sum),
        new("lightSleep", "Light sleep", ReportFieldKind.Number, "h", "Hours of light sleep.", Aggregate: ReportAggregate.Sum),
        new("remSleep", "REM sleep", ReportFieldKind.Number, "h", "Hours of REM sleep.", Aggregate: ReportAggregate.Sum),
        new("awake", "Awake", ReportFieldKind.Number, "h", "Hours awake in the session.", Aggregate: ReportAggregate.Sum),
        new("color", "Color", ReportFieldKind.Category, null, "The kind's theme color. It is drawn in this color."),
    ];

    /// <summary>The coverage of <c>overnightSleep</c>: a night with no overnight session is not in its median.</summary>
    internal const string CoverageField = "sleepNightsPercent";

    private static readonly IReadOnlyList<ReportField> TileFields =
    [
        new("overnightSleep", "Overnight sleep", ReportFieldKind.Number, "h",
            "The median of the hours asleep each night, over the local nights of the range with an overnight session; "
            + "the sessions that end on one night are added up.", Color: ChartColor.ActivitySleep)
            { FlagFact = new ReportFlagFact(ReportFlagFactKind.Period, ReportRangeFamily.None, CoverageField) },
        new(CoverageField, "Nights with sleep", ReportFieldKind.Percent, "%",
            "The local nights with an overnight session, as a percent of the range's length in days, at most 100.")
            { FlagFact = ReportFlagFact.Period },
    ];

    public override IReadOnlyList<ReportField> Fields { get; } = [.. SessionFields, .. TileFields];

    public override IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) =>
        kind == ReportPanelKind.StatTiles ? TileFields : SessionFields;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Spans, ReportMark.Bars];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark switch
    {
        ReportMark.Spans => new ReportLayerBindings { Start = "start", End = "end", Category = "kind" },
        ReportMark.Bars => new ReportLayerBindings { X = "night", Y = ["totalSleep"] },
        _ => null,
    };

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    public override int PointBudget => MaxSessions;

    public override async Task<ReportDatasetOutput> RunAsync(SleepParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var repository = request.Services.GetRequiredService<ISleepSessionRepository>();
        var sessions = (await repository.GetSessionsAsync(
            request.From.UtcDateTime, request.To.UtcDateTime, limit: MaxSessions + 1, descending: false, cancellationToken: cancellationToken)).ToList();
        var cut = sessions.Count > MaxSessions;
        var stored = cut
            ? await repository.CountSessionsAsync(request.From.UtcDateTime, request.To.UtcDateTime, cancellationToken: cancellationToken)
            : sessions.Count;
        sessions = [.. sessions.Take(MaxSessions)];
        if (sessions.Count > 0)
            request.ReadLog.Record(ReportReadCategory.SleepSession, sessions.Count);

        var zone = await HealthDays.ZoneAsync(request, cancellationToken);
        if (request.Kind == ReportPanelKind.StatTiles)
            return Tiles(sessions, cut, zone, request);
        static double? Hours(long? ms) => ms is { } v ? ScaledRounding.Round(v / 3_600_000.0, 2) : null;
        long? Night(DateTime end) => zone is null ? null
            : LocalSlotBinning.DayStarts(ReportTime.Mills(end), ReportTime.Mills(end) + 1, zone).Starts[0];

        var rows = sessions.Select(s => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["start"] = ReportTime.Mills(s.StartTime),
            ["end"] = ReportTime.Mills(s.EndTime),
            ["kind"] = KindWords(s.Type),
            ["color"] = EnumWireNames<ChartColor>.Of(s.Type == SleepSessionType.Overnight ? ChartColor.ActivitySleep : ChartColor.MutedForeground),
            ["night"] = Night(s.EndTime),
            ["totalSleep"] = Hours(s.TotalSleepMs),
            ["deepSleep"] = Hours(s.DeepSleepMs),
            ["lightSleep"] = Hours(s.LightSleepMs),
            ["remSleep"] = Hours(s.RemSleepMs),
            ["awake"] = Hours(s.TotalAwakeMs),
        }).ToList();

        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(sessions.Count, "sleep session")}.";
        if (sessions.Count == 0)
            return new ReportDatasetOutput { Rows = [], Summary = "No sleep sessions in this period.", Sentence = "No sleep sessions in this period.", Context = context };

        var overnight = sessions.Where(s => s.Type == SleepSessionType.Overnight).Select(s => s.TotalSleepMs / 3_600_000.0).Order().ToList();
        var lines = new List<string> { $"{ReportFacts.Plural(sessions.Count, "sleep session")}, {overnight.Count} of them overnight." };
        var facts = new List<ReportFact> { ReportFacts.Count("Sessions", sessions.Count).Of("totalSleep|start") };
        string? sentence = null;
        if (overnight.Count > 0)
        {
            var median = overnight.Count % 2 == 1 ? overnight[overnight.Count / 2] : (overnight[overnight.Count / 2 - 1] + overnight[overnight.Count / 2]) / 2;
            string H(double h) => h.ToString("0.#", CultureInfo.InvariantCulture);
            sentence = $"Overnight sleep: median {H(median)} h, from {H(overnight[0])} h to {H(overnight[^1])} h over {ReportFacts.Plural(overnight.Count, "night")}.";
            lines.Add(sentence);
            facts.Add(new ReportFact("Median overnight", H(median), "h", About: ["totalSleep"]));
            facts.Add(new ReportFact("Shortest overnight", H(overnight[0]), "h", About: ["totalSleep"]));
            facts.Add(new ReportFact("Longest overnight", H(overnight[^1]), "h", About: ["totalSleep"]));
        }
        if (zone is null)
            lines.Add("The nights are not placed: no time zone is set in the profile.");
        string? cutNote = cut
            ? $"Only the first {MaxSessions} sessions are shown, to {ReportFacts.Instant(ReportTime.Utc(sessions[^1].StartTime), request.Clock)}."
            : null;
        if (cutNote is not null)
            lines.Add(cutNote);

        return new ReportDatasetOutput
        {
            Rows = rows,
            CutNote = cutNote,
            Resolution = new ReportResolution(0, 0, stored, rows.Count, cut),
            Summary = string.Join('\n', lines),
            Facts = facts,
            Sentence = sentence ?? lines[0],
            Context = context,
        };
    }

    /// <summary>
    /// The median of the overnight hours asleep each night that has an overnight session, and the share of the range's
    /// nights that have one. A read cut at <see cref="MaxSessions"/> gives neither, as some nights were not read.
    /// </summary>
    private static ReportDatasetOutput Tiles(IReadOnlyList<SleepSession> sessions, bool cut, TimeZoneInfo? placed, ReportDatasetRequest request)
    {
        var zone = placed ?? TimeZoneInfo.Utc;
        var days = HealthDays.Of(request);
        var nights = cut ? [] : sessions
            .Where(s => s.Type == SleepSessionType.Overnight)
            .GroupBy(s => LocalSlotBinning.LocalDay(ReportTime.Mills(s.EndTime), zone))
            .Select(n => n.Sum(s => s.TotalSleepMs) / 3_600_000.0)
            .Order()
            .ToList();
        double? median = nights.Count == 0 ? null : ScaledRounding.Round(
            nights.Count % 2 == 1 ? nights[nights.Count / 2] : (nights[nights.Count / 2 - 1] + nights[nights.Count / 2]) / 2, 1);
        var row = new Dictionary<string, object?>
        {
            ["overnightSleep"] = median,
            [CoverageField] = nights.Count == 0 ? null : HealthDays.Percent(nights.Count, days),
        };

        var window = ReportFacts.Window(request.From, request.To, request.Clock);
        var sentence = cut ? $"Overnight sleep is not shown: the period has more than {MaxSessions} sleep sessions."
            : median is { } hours ? $"Overnight sleep: median {ReportFacts.Number(hours)} h, over {ReportFacts.Plural(nights.Count, "night")} with sleep in {ReportFacts.Number(days)} days."
            : "No overnight sleep in this period.";
        return new ReportDatasetOutput
        {
            Rows = [row],
            Summary = $"Sleep from {window}.\n{sentence}" + (placed is null ? $"\n{HealthDays.UtcDaysLine}" : ""),
            Facts = median is { } value
                ? [new ReportFact("Overnight sleep", ReportFacts.Number(value), "h", $"median of {ReportFacts.Plural(nights.Count, "night")} in {ReportFacts.Number(days)} days", ["overnightSleep"])]
                : [],
            Sentence = sentence,
            Context = $"{window}. {ReportFacts.Plural(sessions.Count, "sleep session")}.",
        };
    }

    internal static string KindWords(SleepSessionType type) => type switch
    {
        SleepSessionType.Overnight => "Overnight",
        SleepSessionType.Nap => "Nap",
        SleepSessionType.Rest => "Rest",
        _ => "Unknown",
    };
}
