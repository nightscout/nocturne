using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Services;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Reports.Datasets;

/// <summary>The parts every series dataset here shares: its row shape, its empty output and the tenant's zone.</summary>
internal static class SignalRows
{
    public static IReadOnlyDictionary<string, object?> Row(params (string Name, object? Value)[] values) =>
        values.ToDictionary(v => v.Name, v => v.Value);

    public static double? Round(double? value, int digits) => value is { } v ? ScaledRounding.Round(v, digits) : null;

    public static ReportDatasetOutput Empty(string sentence, string context, IReadOnlyList<ReportOmittedField>? omitted = null) =>
        new() { Rows = [], Summary = sentence, Sentence = sentence, Context = context, Omitted = omitted ?? [] };

    public static async Task<TimeZoneInfo> ZoneAsync(ReportDatasetRequest request, CancellationToken cancellationToken) =>
        request.Zone ?? (await request.Services.GetRequiredService<TenantClockResolver>().ResolveAsync(cancellationToken)).Zone ?? TimeZoneInfo.Utc;

    /// <summary>The local midnight that starts the day holding <paramref name="mills"/>.</summary>
    public static long DayOf(long mills, TimeZoneInfo zone) => LocalSlotBinning.DayStarts(mills, mills + 1, zone).Starts[0];

    /// <summary>
    /// One sentence per figure that has values, each about its own field, so a layer of one figure prints its own:
    /// the first is the output's sentence and the rest its other sentences (<see cref="ReportDatasetOutput.OtherSentences"/>).
    /// </summary>
    public static (string? Sentence, IReadOnlyList<string>? About, IReadOnlyList<ReportSentence> Others) Sentences(
        IEnumerable<(string Field, string Words, IReadOnlyList<double> Values, string Unit, string Format)> figures)
    {
        var sentences = figures.Where(f => f.Values.Count > 0)
            .Select(f => new ReportSentence($"{f.Words}: {Spread(f.Values, f.Unit, f.Format)}.", [f.Field])).ToList();
        return sentences.Count == 0 ? (null, null, []) : (sentences[0].Text, sentences[0].About, sentences[1..]);
    }

    /// <summary>"mean 62, from 48 to 75 bpm": a figure's spread in words.</summary>
    public static string Spread(IReadOnlyList<double> values, string unit, string format = "0.#") =>
        $"mean {ReportFacts.Number(values.Average(), format)}, from {ReportFacts.Number(values.Min(), format)} to {ReportFacts.Number(values.Max(), format)}"
        + (unit switch { "" => "", "%" => "%", _ => $" {unit}" });
}

/// <summary>
/// One figure of a record, stated once: its field, how it is read off the record, the digits a row keeps of it and
/// the format a sentence writes it in.
/// </summary>
internal sealed record SignalColumn<T>(ReportField Field, Func<T, double?> Get, int Digits, string Format = "0.#")
{
    /// <summary>The figure as a row holds it.</summary>
    public double? Value(T record) => SignalRows.Round(Get(record), Digits);

    /// <summary>The figure of each record that has one, unrounded.</summary>
    public List<double> Values(IEnumerable<T> records) => [.. records.Select(Get).OfType<double>()];

    /// <summary>The figure over <paramref name="records"/>, as <see cref="SignalRows.Sentences"/> takes it.</summary>
    public (string Field, string Words, IReadOnlyList<double> Values, string Unit, string Format) Figure(IEnumerable<T> records) =>
        (Field.Name, Field.Label, Values(records), Field.Unit ?? "", Format);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SleepNightsParameters : ReportDatasetParameters
{
    public const string Name = "sleep_nights";
}

/// <summary>
/// Each sleep session's own figures on the night it ended: its score, efficiency, time to fall asleep and restless
/// periods, and the heart rate, HRV, blood oxygen and breathing rate the wearable measured in it. The four body
/// figures need <c>heartrate.read</c> as well, the scope <see cref="SleepDataset"/> withholds them for. Read through
/// the request's own repository: <c>sleep_sessions</c> is hidden from shares and clamped for a member by its end.
/// </summary>
internal sealed class SleepNightsDataset : ReportDataset<SleepNightsParameters>
{
    private const int MaxSessions = 1000;

    public override string Label => "Sleep figures";

    public override string Description => "Each sleep session's score, efficiency, time to fall asleep, restless periods and body figures, on the night it ended.";

    public override string RequiredScope => Scope.SleepRead;

    /// <summary>The session's figures; one with a scope is shown only to a reader who holds it.</summary>
    private static readonly IReadOnlyList<SignalColumn<SleepSession>> Columns =
    [
        new(new("score", "Sleep score", ReportFieldKind.Number, null, "The score the source gave the session, 0 to 100.", Color: ChartColor.ActivitySleep, Aggregate: ReportAggregate.Mean),
            s => s.SleepScore, 0, "0"),
        new(new("efficiency", "Sleep efficiency", ReportFieldKind.Percent, "%", "The percent of the session spent asleep.", Color: ChartColor.Chart4, Aggregate: ReportAggregate.Mean),
            s => s.Efficiency, 1, "0"),
        new(new("latency", "Time to fall asleep", ReportFieldKind.Number, "min", "Minutes from the start of the session to sleep.", Color: ChartColor.Chart5, Aggregate: ReportAggregate.Mean),
            s => s.SleepLatencyMs / 60_000.0, 0, "0"),
        new(new("restless", "Restless periods", ReportFieldKind.Number, null, "How many restless periods the source counted.", Color: ChartColor.Chart3, Aggregate: ReportAggregate.Sum),
            s => s.RestlessPeriods, 0, "0"),
        new(new("avgHeartRate", "Heart rate in sleep", ReportFieldKind.Number, "bpm", "The mean heart rate of the session.", Scope.HeartRateRead, ChartColor.HeartRate, Aggregate: ReportAggregate.Mean),
            s => s.AvgHeartRate, 0, "0"),
        new(new("minHeartRate", "Lowest heart rate in sleep", ReportFieldKind.Number, "bpm", "The lowest heart rate of the session.", Scope.HeartRateRead, Aggregate: ReportAggregate.Min),
            s => s.MinHeartRate, 0, "0"),
        new(new("hrv", "HRV in sleep", ReportFieldKind.Number, "ms", "The mean heart rate variability of the session.", Scope.HeartRateRead, ChartColor.Chart4, Aggregate: ReportAggregate.Mean),
            s => s.AvgHrv, 0, "0"),
        new(new("spo2", "Blood oxygen in sleep", ReportFieldKind.Percent, "%", "The mean blood oxygen (SpO2) of the session.", Scope.HeartRateRead, ChartColor.Chart3, Aggregate: ReportAggregate.Mean),
            s => s.AvgSpo2, 1),
        new(new("breathingRate", "Breathing rate in sleep", ReportFieldKind.Number, "breaths/min", "The mean breathing rate of the session.", Scope.HeartRateRead, ChartColor.Chart5, Aggregate: ReportAggregate.Mean),
            s => s.AvgBreathRate, 1),
    ];

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("night", "Night", ReportFieldKind.Day, null, "The local day the session ended: its midnight, Unix milliseconds."),
        .. Columns.Select(c => c.Field),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Points, ReportMark.Line, ReportMark.Bars];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Points or ReportMark.Line or ReportMark.Bars ? new ReportLayerBindings { X = "night", Y = ["score"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(30);

    public override int PointBudget => MaxSessions;

    public override async Task<ReportDatasetOutput> RunAsync(SleepNightsParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var body = request.HasScope(Scope.HeartRateRead);
        var omitted = ReportOmittedField.Of(Fields, request);
        var repository = request.Services.GetRequiredService<ISleepSessionRepository>();
        var sessions = (await repository.GetSessionsAsync(
            request.From.UtcDateTime, request.To.UtcDateTime, limit: MaxSessions + 1, descending: false, cancellationToken: cancellationToken)).ToList();
        var cut = sessions.Count > MaxSessions;
        var stored = cut
            ? await repository.CountSessionsAsync(request.From.UtcDateTime, request.To.UtcDateTime, cancellationToken: cancellationToken)
            : sessions.Count;
        if (cut)
            sessions = sessions[..MaxSessions];
        if (sessions.Count > 0)
            request.ReadLog.Record(ReportReadCategory.SleepSession, sessions.Count);
        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(sessions.Count, "sleep session")}.";
        if (sessions.Count == 0)
            return SignalRows.Empty("No sleep sessions in this period.", context, omitted);

        var zone = await SignalRows.ZoneAsync(request, cancellationToken);
        var rows = Rows(sessions, zone, body);
        var figures = Columns.Where(c => body || c.Field.Scope is null).Select(c => c.Figure(sessions)).ToList();
        var (sentence, about, others) = SignalRows.Sentences(figures);
        var lines = new List<string> { $"Sleep figures from {ReportFacts.Window(request.From, request.To, request.Clock)}: {ReportFacts.Plural(sessions.Count, "session")}." };
        lines.AddRange(new[] { sentence }.OfType<string>().Concat(others.Select(o => o.Text)));
        if (!body)
            lines.Add("Heart rate, HRV, blood oxygen and breathing rate are not shown, because the token does not hold the heart rate scope.");
        string? cutNote = cut
            ? $"Only the first {MaxSessions} sessions are shown, to the night of {request.Clock.Date(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(sessions[^1].EndTime, DateTimeKind.Utc), zone)))}."
            : null;
        if (cutNote is not null)
            lines.Add(cutNote);
        return new ReportDatasetOutput
        {
            Rows = rows,
            CutNote = cutNote,
            Resolution = new ReportResolution(0, 0, stored, rows.Count, cut),
            Summary = string.Join('\n', lines),
            Facts =
            [
                ReportFacts.Count("Sessions", sessions.Count).Of("night"),
                .. figures.Where(f => f.Values.Count > 0).Take(ReportFacts.Max - 1)
                    .Select(f => ReportFacts.Figure($"Mean {f.Words[..1].ToLowerInvariant()}{f.Words[1..]}", f.Values.Average(),
                        f.Unit.Length == 0 ? null : f.Unit, f.Format).Of(f.Field)),
            ],
            Sentence = sentence ?? lines[0],
            SentenceAbout = about,
            OtherSentences = others,
            Omitted = omitted,
            Context = context,
        };
    }

    internal static List<IReadOnlyDictionary<string, object?>> Rows(IEnumerable<SleepSession> sessions, TimeZoneInfo zone, bool body) =>
    [
        .. sessions.Select(s => SignalRows.Row(
        [
            ("night", SignalRows.DayOf(ReportTime.Mills(s.EndTime), zone)),
            .. Columns.Select(c => (c.Field.Name, (object?)(body || c.Field.Scope is null ? c.Value(s) : null))),
        ])),
    ];
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SleepBiometricsParameters : ReportDatasetParameters
{
    public const string Name = "sleep_biometrics";
}

/// <summary>
/// The heart rate, HRV, blood oxygen and breathing rate a wearable sampled during sleep, as the mean of each slot.
/// Every figure is a heart reading or worked out of one, so it needs <c>heartrate.read</c> beside the dataset's
/// <c>sleep.read</c>. Read in the request's own context: <c>sleep_biometric_samples</c> is hidden from shares and
/// shown to a clamped member exactly while its session is (<see cref="ShareDataCategories.HiddenParentRecency"/>).
/// </summary>
internal sealed class SleepBiometricsDataset : ReportDataset<SleepBiometricsParameters>
{
    private const int Budget = 1500;

    /// <summary>The most samples one read takes: a minute's samples over the longest range.</summary>
    private const int MaxSamples = 60_000;

    public override string Label => "Sleep body readings";

    public override string Description => "Heart rate, HRV, blood oxygen and breathing rate during sleep, over time.";

    public override string RequiredScope => Scope.SleepRead;

    /// <summary>A sample's figures; only a reading above 0 is one.</summary>
    private static readonly IReadOnlyList<SignalColumn<Sample>> Columns =
    [
        new(new("heartRate", "Heart rate in sleep", ReportFieldKind.Number, "bpm", "The mean of the heart rate samples in the slot.", Scope.HeartRateRead, ChartColor.HeartRate, Aggregate: ReportAggregate.Mean),
            s => Held(s.HeartRate), 0, "0"),
        new(new("hrv", "HRV in sleep", ReportFieldKind.Number, "ms", "The mean of the heart rate variability samples in the slot.", Scope.HeartRateRead, ChartColor.Chart4, Aggregate: ReportAggregate.Mean),
            s => Held(s.Hrv), 0, "0"),
        new(new("spo2", "Blood oxygen in sleep", ReportFieldKind.Percent, "%", "The mean of the blood oxygen (SpO2) samples in the slot.", Scope.HeartRateRead, ChartColor.Chart3, Aggregate: ReportAggregate.Mean),
            s => Held(s.Spo2), 1),
        new(new("breathingRate", "Breathing rate in sleep", ReportFieldKind.Number, "breaths/min", "The mean of the breathing rate samples in the slot.", Scope.HeartRateRead, ChartColor.Chart5, Aggregate: ReportAggregate.Mean),
            s => Held(s.RespirationRate), 1),
    ];

    private static double? Held(float? reading) => reading is > 0 ? reading : null;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("time", "Time", ReportFieldKind.Time, null, "Start of the slot, Unix milliseconds."),
        .. Columns.Select(c => c.Field),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Line, ReportMark.Points];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Line or ReportMark.Points ? new ReportLayerBindings { X = "time", Y = ["heartRate"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(1);

    public override TimeSpan MaxRange => TimeSpan.FromDays(31);

    public override int PointBudget => Budget;

    public override string? ReadVariant(ReportReadShape shape) => shape.Whole ? "whole" : null;

    public override bool FoldsWhole => true;

    internal sealed record Sample(long Mills, float? HeartRate, float? Hrv, float? Spo2, float? RespirationRate);

    public override async Task<ReportDatasetOutput> RunAsync(SleepBiometricsParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var context = ReportFacts.Window(request.From, request.To, request.Clock);
        if (!request.HasScope(Scope.HeartRateRead))
            return SignalRows.Empty("Not shown, because the token does not hold the heart rate scope.", $"{context}.",
                ReportOmittedField.Of(Fields, request));

        var read = await request.Services.GetRequiredService<ISleepSessionRepository>().GetBiometricSamplesAsync(
            request.From.UtcDateTime, request.To.UtcDateTime, MaxSamples + 1, cancellationToken);
        var cut = read.Count > MaxSamples;
        var samples = read.Take(MaxSamples).Select(s => new Sample(ReportTime.Mills(s.Timestamp), s.HeartRate, s.Hrv, s.Spo2, s.RespirationRate)).ToList();
        if (samples.Count > 0)
            request.ReadLog.Record(ReportReadCategory.SleepBiometricSample, samples.Count);
        if (samples.Count == 0)
            return SignalRows.Empty("No body readings during sleep in this period.", $"{context}. No samples.");

        var interval = request.Whole ? 1 : GlucoseSeriesDataset.IntervalFor(request.From, request.To, 1, Budget);
        var rows = Rows(samples, request.From.ToUnixTimeMilliseconds(), interval);
        var figures = Columns.Select(c => c.Figure(samples)).ToList();
        var (sentence, about, others) = SignalRows.Sentences(figures);
        var lines = new List<string> { $"Body readings during sleep from {context}: {ReportFacts.Plural(samples.Count, "sample")}." };
        lines.AddRange(new[] { sentence }.OfType<string>().Concat(others.Select(o => o.Text)));
        var facts = figures.Where(f => f.Values.Count > 0)
            .Select(f => ReportFacts.Figure($"Lowest {f.Words[..1].ToLowerInvariant()}{f.Words[1..]}", f.Values.Min(), f.Unit, f.Format).Of(f.Field))
            .ToList();
        string? cutNote = cut
            ? $"Only the first {MaxSamples} samples are shown, to {ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds(samples[^1].Mills), request.Clock)}."
            : null;
        if (cutNote is not null)
            lines.Add(cutNote);
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = string.Join('\n', lines) + (interval > 1 ? $"\nEach row is {interval} minutes." : ""),
            Facts = facts,
            Sentence = sentence ?? lines[0],
            SentenceAbout = about,
            OtherSentences = others,
            CutNote = cutNote,
            Context = $"{context}. {ReportFacts.Plural(samples.Count, "sample")}.",
            Resolution = new ReportResolution(1, interval, cut ? MaxSamples + 1 : samples.Count, rows.Count, interval > 1 || cut),
        };
    }

    /// <summary>The mean of each figure in each <paramref name="interval"/>-minute slot that holds a sample.</summary>
    internal static List<IReadOnlyDictionary<string, object?>> Rows(IReadOnlyList<Sample> samples, long from, int interval)
    {
        var width = interval * LocalSlotBinning.MinuteMs;
        static double? Mean(SignalColumn<Sample> column, IEnumerable<Sample> slot) =>
            column.Values(slot) is { Count: > 0 } held ? ScaledRounding.Round(held.Average(), column.Digits) : null;
        return
        [
            .. samples.GroupBy(s => from + (s.Mills - from) / width * width).OrderBy(g => g.Key)
                .Select(g => SignalRows.Row([("time", g.Key), .. Columns.Select(c => (c.Field.Name, (object?)Mean(c, g)))])),
        ];
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record LabHbA1cParameters : ReportDatasetParameters
{
    public const string Name = "lab_hba1c";
}

/// <summary>
/// Each lab HbA1c result on the day it was measured. Read in the request's own context: <c>lab_hba1c_results</c> is
/// hidden from shares and clamped for a member; its endpoints are glucose reads.
/// </summary>
internal sealed class LabHbA1cDataset : ReportDataset<LabHbA1cParameters>
{
    private const int Budget = 500;

    public override string Label => "Lab HbA1c";

    public override string Description => "Each HbA1c result from a lab, on the day it was measured.";

    public override string RequiredScope => Scope.GlucoseRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("day", "Day", ReportFieldKind.Day, null, "The local day it was measured: its midnight, Unix milliseconds."),
        new("hba1c", "Lab HbA1c", ReportFieldKind.Number, ReportField.A1cUnit, "The HbA1c result, in percent (NGSP) or mmol/mol (IFCC).", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Last),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Points, ReportMark.Line];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Points or ReportMark.Line ? new ReportLayerBindings { X = "day", Y = ["hba1c"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(V4ReadLimits.MaxAnalyticsSpanDays);

    public override int PointBudget => Budget;

    public override async Task<ReportDatasetOutput> RunAsync(LabHbA1cParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var zone = await SignalRows.ZoneAsync(request, cancellationToken);
        var mmolMol = request.A1cMmolMol;
        var (start, end) = StoredDays(request.From, request.To, zone);
        await using var db = await request.Services.GetRequiredService<INocturneDbContextFactory>().CreateAsync(cancellationToken);
        var results = await db.LabHbA1cResults.AsNoTracking()
            .Where(r => r.MeasuredAt >= start && r.MeasuredAt < end)
            .OrderBy(r => r.MeasuredAt).ThenBy(r => r.Id).Take(Budget + 1)
            .Select(r => new { r.MeasuredAt, r.ValuePercent })
            .ToListAsync(cancellationToken);
        var cut = results.Count > Budget;
        var stored = cut ? await db.LabHbA1cResults.CountAsync(r => r.MeasuredAt >= start && r.MeasuredAt < end, cancellationToken) : results.Count;
        if (cut)
            results = results[..Budget];
        if (results.Count > 0)
            request.ReadLog.Record(ReportReadCategory.LabHbA1cResults, results.Count);
        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(results.Count, "lab result")}.";
        if (results.Count == 0)
            return SignalRows.Empty("No lab HbA1c results in this period.", context);

        var rows = results.Select(r => SignalRows.Row(
            ("day", Midnight(DateOnly.FromDateTime(r.MeasuredAt), zone)),
            ("hba1c", ReportA1c.Value(r.ValuePercent, mmolMol)))).ToList();
        var latest = results[^1];
        var sentence = $"Latest lab HbA1c: {ReportA1c.WithUnit(latest.ValuePercent, mmolMol)} on {request.Clock.Date(DateOnly.FromDateTime(latest.MeasuredAt))}, "
            + $"of {ReportFacts.Plural(results.Count, "result")} in this period.";
        string? cutNote = cut
            ? $"Only the first {Budget} results are shown, to {request.Clock.Date(DateOnly.FromDateTime(latest.MeasuredAt))}."
            : null;
        return new ReportDatasetOutput
        {
            Rows = rows,
            CutNote = cutNote,
            Resolution = new ReportResolution(0, 0, stored, rows.Count, cut),
            Summary = sentence + (results.Count > 1
                ? $"\nFrom {ReportA1c.WithUnit(results.Min(r => r.ValuePercent), mmolMol)} to {ReportA1c.WithUnit(results.Max(r => r.ValuePercent), mmolMol)}."
                : "") + (cutNote is null ? "" : $"\n{cutNote}"),
            Facts =
            [
                ReportA1c.Fact("Latest", latest.ValuePercent, mmolMol, ReportText.Words(request.Clock.Date(DateOnly.FromDateTime(latest.MeasuredAt)))).Of("hba1c"),
                ReportFacts.Count("Results", results.Count).Of("hba1c"),
            ],
            Sentence = sentence,
            SentenceAbout = ["hba1c"],
            Context = context,
        };
    }

    /// <summary>
    /// The stored <c>measured_at</c> bounds of the local days [<paramref name="from"/>, <paramref name="to"/>) touches: a
    /// result is a date, stored as that date's UTC midnight, so a range ending at a local midnight holds no result of the
    /// day that starts there.
    /// </summary>
    internal static (DateTime Start, DateTime End) StoredDays(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone)
    {
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).DateTime);
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to.AddTicks(-1), zone).DateTime);
        return (first.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), last.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
    }

    internal static long Midnight(DateOnly day, TimeZoneInfo zone) => LocalSlotBinning.DayStartMills(day, zone);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record EHbA1cParameters : ReportDatasetParameters
{
    public const string Name = "ehba1c";
}

/// <summary>
/// The estimated HbA1c of each local day, as the eHbA1c report computes it (<see cref="IDataOverviewService.GetEHbA1cTimelineAsync"/>):
/// a recency-weighted mean of the trailing 90 days of sensor and meter glucose, converted with the ADAG formula. A day
/// whose window holds too few readings has no row.
/// </summary>
internal sealed class EHbA1cDataset : ReportDataset<EHbA1cParameters>
{
    public override string Label => "Estimated HbA1c";

    public override string Description => "The estimated HbA1c of each day, from the glucose of the 90 days before it.";

    public override string RequiredScope => Scope.GlucoseRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("day", "Day", ReportFieldKind.Day, null, "Local midnight at the start of the day, Unix milliseconds."),
        new("ehba1c", "eHbA1c", ReportFieldKind.Number, ReportField.A1cUnit, "The estimated HbA1c, in percent (NGSP) or mmol/mol (IFCC).", Color: ChartColor.Chart4, Aggregate: ReportAggregate.Mean),
        new("weightedMean", "Weighted mean glucose", ReportFieldKind.Number, ReportField.GlucoseUnit,
            "The recency-weighted mean glucose of the 90 days the estimate reads.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        .. SensorRangeShareFields.Of("readings of the 90 days"),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Line, ReportMark.Points];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Line or ReportMark.Points ? new ReportLayerBindings { X = "day", Y = ["ehba1c"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(V4ReadLimits.MaxAnalyticsSpanDays);

    public override int PointBudget => V4ReadLimits.MaxAnalyticsSpanDays + 1;

    public override async Task<ReportDatasetOutput> RunAsync(EHbA1cParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        if (request.HistoryClamped)
            return SignalRows.Empty("Estimated HbA1c is unavailable with restricted glucose history.", "The estimate needs access to its trailing 90-day window.");
        var zone = await SignalRows.ZoneAsync(request, cancellationToken);
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(request.From, zone).DateTime);
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(request.To.AddTicks(-1), zone).DateTime);
        var overview = request.Services.GetRequiredService<IDataOverviewService>();

        var mmolMol = request.A1cMmolMol;
        var points = new List<(DateOnly Day, EHbA1cPoint Point)>();
        for (var year = first.Year; year <= last.Year; year++)
        {
            var timeline = await overview.GetEHbA1cTimelineAsync(year, null, cancellationToken);
            request.ReadLog.Record("glucose", timeline.SensorReadingCount);
            request.ReadLog.Record("meter_glucose", timeline.MeterReadingCount);
            if (timeline.TimeZoneUnavailableReason is not null)
                return SignalRows.Empty("Set a valid profile time zone to show estimated HbA1c by local day.", "The profile time zone is unavailable.");
            foreach (var point in timeline.Points)
                if (DateOnly.TryParseExact(point.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    && day >= first && day <= last)
                    points.Add((day, point));
        }
        points.Sort((a, b) => a.Day.CompareTo(b.Day));

        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(points.Count, "day")} with an estimate.";
        if (points.Count == 0)
            return SignalRows.Empty("No estimated HbA1c in this period: each day needs at least 30 glucose readings in its trailing 90-day window.", context);

        var rows = points.Select(p =>
        {
            var row = new Dictionary<string, object?>
            {
                ["day"] = LabHbA1cDataset.Midnight(p.Day, zone),
                ["ehba1c"] = ReportA1c.Value(p.Point.EstimatedA1cPercent, mmolMol),
                ["weightedMean"] = ReportGlucose.Scale(p.Point.WeightedAverageGlucoseMgdl, request.UseMmol),
            };
            SensorRangeShareFields.Put(row, p.Point.OutsideSensorRange);
            return (IReadOnlyDictionary<string, object?>)row;
        }).ToList();
        var latest = points[^1];
        var values = points.Select(p => p.Point.EstimatedA1cPercent).ToList();
        var sentence = $"Latest estimated HbA1c: {ReportA1c.WithUnit(latest.Point.EstimatedA1cPercent, mmolMol)} on {request.Clock.Date(latest.Day)}."
            + (SensorRangeShareFields.Note(latest.Point.OutsideSensorRange, "The mean behind it", "the readings") is { } note ? " " + note : "");
        return new ReportDatasetOutput
        {
            Rows = rows,
            Resolution = new ReportResolution(0, 0, rows.Count, rows.Count, false),
            Summary = sentence + (points.Count > 1
                ? $"\nFrom {ReportA1c.WithUnit(values.Min(), mmolMol)} to {ReportA1c.WithUnit(values.Max(), mmolMol)}."
                : ""),
            Facts =
            [
                ReportA1c.Fact("Latest", latest.Point.EstimatedA1cPercent, mmolMol, ReportText.Words(request.Clock.Date(latest.Day))).Of("ehba1c"),
                ReportA1c.Fact("Lowest", values.Min(), mmolMol).Of("ehba1c"),
                ReportA1c.Fact("Highest", values.Max(), mmolMol).Of("ehba1c"),
            ],
            Sentence = sentence,
            SentenceAbout = ["ehba1c"],
            Context = context,
        };
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record BodyWeightParameters : ReportDatasetParameters
{
    public const string Name = "body_weight";
}

/// <summary>
/// Each body weight record: weight, body fat and lean mass. Read in the request's own context: <c>body_weights</c> is
/// hidden from shares and clamped for a member; its endpoints are therapy reads.
/// </summary>
internal sealed class BodyWeightDataset : ReportDataset<BodyWeightParameters>
{
    private const int Budget = 1000;

    public override string Label => "Body weight";

    public override string Description => "Each body weight record: weight, body fat and lean mass.";

    public override string RequiredScope => Scope.TherapyRead;

    private static readonly SignalColumn<BodyWeight> Weight = new(
        new("weight", "Weight", ReportFieldKind.Number, "kg", "Body weight.", Color: ChartColor.Chart4, Step: true, Aggregate: ReportAggregate.Last),
        w => (double)w.WeightKg, 1);

    /// <summary>The figures a scale may leave out, each with a sentence of its own.</summary>
    private static readonly IReadOnlyList<SignalColumn<BodyWeight>> Composition =
    [
        new(new("bodyFat", "Body fat", ReportFieldKind.Percent, "%", "The percent of the body weight that is fat, where the scale measures it.", Color: ChartColor.Chart5, Step: true, Aggregate: ReportAggregate.Last),
            w => (double?)w.BodyFatPercent, 1),
        new(new("leanMass", "Lean mass", ReportFieldKind.Number, "kg", "The weight that is not fat, where the scale measures it.", Color: ChartColor.Chart3, Step: true, Aggregate: ReportAggregate.Last),
            w => (double?)w.LeanMassKg, 1),
    ];

    private static readonly IReadOnlyList<SignalColumn<BodyWeight>> Columns = [Weight, .. Composition];

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("time", "Time", ReportFieldKind.Time, null, "When it was recorded, Unix milliseconds."),
        .. Columns.Select(c => c.Field),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Line, ReportMark.Points];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Line or ReportMark.Points ? new ReportLayerBindings { X = "time", Y = ["weight"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(V4ReadLimits.MaxAnalyticsSpanDays);

    public override int PointBudget => Budget;

    public override async Task<ReportDatasetOutput> RunAsync(BodyWeightParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var repository = request.Services.GetRequiredService<IBodyWeightRepository>();
        var latest = await repository.GetObservedInNewestFirstAsync(request.From.UtcDateTime, request.To.UtcDateTime, Budget + 1, cancellationToken);
        var cut = latest.Count > Budget;
        var stored = cut ? await repository.CountObservedInAsync(request.From.UtcDateTime, request.To.UtcDateTime, cancellationToken) : latest.Count;
        var records = latest.Take(Budget).Reverse().ToList();
        if (records.Count > 0)
            request.ReadLog.Record(ReportReadCategory.BodyWeight, records.Count);
        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(records.Count, "record")}.";
        if (records.Count == 0)
            return SignalRows.Empty("No body weight records in this period.", context);

        var rows = records.Select(w => SignalRows.Row([("time", w.Mills), .. Columns.Select(c => (c.Field.Name, (object?)c.Value(w)))])).ToList();
        var weights = Weight.Values(records);
        var change = weights[^1] - weights[0];
        var since = cut ? $"since {ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds(records[0].Mills), request.Clock)}" : "in this period";
        var sentence = $"Weight: {ReportFacts.Number(weights[^1])} kg on "
            + $"{ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds(records[^1].Mills), request.Clock)}, "
            + $"{(change >= 0 ? "+" : "")}{ReportFacts.Number(change)} kg {since}.";
        string? cutNote = cut
            ? $"Only the latest {Budget} records are shown, from {ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds(records[0].Mills), request.Clock)}."
            : null;
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = $"{sentence}\nFrom {ReportFacts.Number(weights.Min())} kg to {ReportFacts.Number(weights.Max())} kg over {ReportFacts.Plural(records.Count, "record")}."
                + (cutNote is null ? "" : $"\n{cutNote}"),
            Facts =
            [
                ReportFacts.Figure("Latest", weights[^1], "kg").Of("weight"),
                ReportFacts.Figure("Change", change, "kg", note: ReportText.Words(since), signed: true).Of("weight"),
            ],
            CompleteFrom = cut ? records[0].Mills : null,
            CutNote = cutNote,
            Resolution = new ReportResolution(0, 0, stored, rows.Count, cut),
            Sentence = sentence,
            SentenceAbout = ["weight"],
            OtherSentences = SignalRows.Sentences(Composition.Select(c => c.Figure(records)))
                is var (first, firstAbout, rest) && first is not null ? [new ReportSentence(first, firstAbout!), .. rest] : [],
            Context = context,
        };
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SensorDetailParameters : ReportDatasetParameters
{
    public const string Name = "sensor_detail";
}

/// <summary>
/// What each sensor reading carries beside its glucose: the rate of change the sensor reported and its noise level,
/// from the run's shared readings (<see cref="ReportRunCache.GlucoseAsync"/>), the first reading of each slot, or every
/// reading for a whole read.
/// </summary>
internal sealed class SensorDetailDataset : ReportDataset<SensorDetailParameters>
{
    private const int Budget = 2000;

    public override string? ReadVariant(ReportReadShape shape) => shape.Whole ? "whole" : null;

    public override bool FoldsWhole => true;

    public override string Label => "Sensor detail";

    public override string Description => "The rate of change and the noise each sensor reading carries.";

    public override string RequiredScope => Scope.GlucoseRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("time", "Time", ReportFieldKind.Time, null, "When the sensor read it, Unix milliseconds."),
        new("trendRate", "Glucose rate of change", ReportFieldKind.Number, ReportField.GlucoseRateUnit,
            "How fast glucose was changing, as the sensor reported it, per minute. Negative when it was falling.", Color: ChartColor.Chart4,
            Aggregate: ReportAggregate.Mean),
        new("noise", "Sensor noise", ReportFieldKind.Number, null, "The noise level the sensor reported, 0 (none) to 4 (heavy).",
            Color: ChartColor.MutedForeground, Aggregate: ReportAggregate.Max),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Line, ReportMark.Points, ReportMark.Bars];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Line or ReportMark.Points or ReportMark.Bars ? new ReportLayerBindings { X = "time", Y = ["trendRate"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(1);

    public override int PointBudget => Budget;

    public override async Task<ReportDatasetOutput> RunAsync(SensorDetailParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var readings = (await request.Cache.GlucoseAsync(request, cancellationToken))
            .Where(r => r.TrendRate is not null || r.Noise is not null).OrderBy(r => r.Mills).ToList();
        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(readings.Count, "reading")} with a rate or noise.";
        if (readings.Count == 0)
            return SignalRows.Empty("No sensor readings with a rate of change or noise in this period.", context);

        var interval = request.Whole ? 1 : GlucoseSeriesDataset.IntervalFor(request.From, request.To, 1, Budget);
        var rows = DeviceStatusDataset.Thin(readings, r => r.Mills, request.From.ToUnixTimeMilliseconds(), interval)
            .Select(r => SignalRows.Row(("time", r.Mills), ("trendRate", Rate(r.TrendRate, request.UseMmol)), ("noise", r.Noise is { } n ? (double)n : null)))
            .ToList();
        var rates = readings.Where(r => r.TrendRate is not null).Select(r => r.TrendRate!.Value).ToList();
        var noisy = readings.Count(r => r.Noise is >= 3);
        var unit = $"{ReportFacts.GlucoseUnit(request.UseMmol)}/min";
        var lines = new List<string> { $"Sensor detail from {ReportFacts.Window(request.From, request.To, request.Clock)}." };
        var facts = new List<ReportFact>();
        var sentences = new List<ReportSentence>();
        if (rates.Count > 0)
        {
            var fastestFall = Rate(rates.Min(), request.UseMmol)!.Value;
            var fastestRise = Rate(rates.Max(), request.UseMmol)!.Value;
            sentences.Add(new($"Rate of change: from {ReportFacts.Number(fastestFall, "0.##")} to {ReportFacts.Number(fastestRise, "0.##")} {unit}.", ["trendRate"]));
            facts.Add(ReportFacts.Figure("Fastest fall", fastestFall, unit, "0.##").Of("trendRate"));
            facts.Add(ReportFacts.Figure("Fastest rise", fastestRise, unit, "0.##").Of("trendRate"));
        }
        if (readings.Any(r => r.Noise is not null))
        {
            sentences.Add(new($"Readings with heavy noise (3 or 4): {noisy}.", ["noise"]));
            facts.Add(ReportFacts.Count("Heavy noise", noisy, "readings").Of("noise"));
        }
        lines.AddRange(sentences.Select(s => s.Text));
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = string.Join('\n', lines) + (interval > 1 ? $"\nEach row is the first reading of {interval} minutes." : ""),
            Facts = facts,
            Sentence = sentences.Count > 0 ? sentences[0].Text : lines[0],
            SentenceAbout = sentences.Count > 0 ? sentences[0].About : null,
            OtherSentences = sentences.Skip(1).ToList(),
            Context = context,
            Resolution = new ReportResolution(1, interval, readings.Count, rows.Count, rows.Count < readings.Count),
        };
    }

    /// <summary>A rate in mg/dL a minute in the display unit, finer than a glucose value since it is a small number.</summary>
    internal static double? Rate(double? mgdlPerMinute, bool useMmol) => mgdlPerMinute is not { } v ? null
        : useMmol ? ScaledRounding.Round(v / GlucoseConstants.MgdlPerMmol, 2) : ScaledRounding.Round(v, 1);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MeterGlucoseParameters : ReportDatasetParameters
{
    public const string Name = "meter_glucose";
}

/// <summary>
/// Each blood glucose reading a meter sent through the pump or uploader (<see cref="IMeterGlucoseRepository"/>), as
/// distinct from the BG checks entered by hand. Read through the request's own repository: <c>meter_glucose</c> is
/// shared under <c>glucose.read</c> and clamped like every time series.
/// </summary>
internal sealed class MeterGlucoseDataset : ReportDataset<MeterGlucoseParameters>
{
    private const int Budget = 2000;

    public override string Label => "Meter readings";

    public override string Description => "Each blood glucose reading a meter sent through the pump or uploader.";

    public override string RequiredScope => Scope.GlucoseRead;

    private static readonly IReadOnlyList<ReportField> ReadingFields =
    [
        new("time", "Time", ReportFieldKind.Time, null, "When the meter read it, Unix milliseconds."),
        new("meterGlucose", "Meter glucose", ReportFieldKind.Number, ReportField.GlucoseUnit, "The meter's reading.",
            Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
    ];

    /// <summary>The most readings a stat-tiles run reads; a period with more gives no rate, as its last days were not read.</summary>
    internal const int MaxTileReadings = 20_000;

    private static readonly IReadOnlyList<ReportField> TileFields =
    [
        new("checksPerDay", "Meter checks per day", ReportFieldKind.Number, null,
            "The blood glucose readings a meter sent through the pump or uploader, per day of the range. BG checks entered "
            + "by hand are not counted: they are in treatments. None when no meter sent a reading in the range.",
            Color: ChartColor.GlucoseInRange) { FlagFact = ReportFlagFact.Period },
    ];

    public override IReadOnlyList<ReportField> Fields { get; } = [.. ReadingFields, .. TileFields];

    public override IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) =>
        kind == ReportPanelKind.StatTiles ? TileFields : ReadingFields;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Points, ReportMark.Line];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Points or ReportMark.Line ? new ReportLayerBindings { X = "time", Y = ["meterGlucose"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    public override int PointBudget => Budget;

    public override async Task<ReportDatasetOutput> RunAsync(MeterGlucoseParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        if (request.Kind == ReportPanelKind.StatTiles)
            return await TilesAsync(request, cancellationToken);
        var readings = (await request.Services.GetRequiredService<IMeterGlucoseRepository>().GetAsync(
                request.From.UtcDateTime, request.To.UtcDateTime, null, null, Budget + 1, 0, descending: true, cancellationToken))
            .Where(m => m.Mgdl > 0).OrderBy(m => m.Mills).ToList();
        var cut = readings.Count > Budget;
        if (cut)
            readings = readings[1..];
        if (readings.Count > 0)
            request.ReadLog.Record(ReportReadCategory.MeterGlucose, readings.Count);
        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(readings.Count, "meter reading")}.";
        if (readings.Count == 0)
            return SignalRows.Empty("No meter readings in this period.", context);

        var useMmol = request.UseMmol;
        var values = readings.Select(m => m.Mgdl).ToList();
        string G(double mgdl) => GlucoseSummary.Format(mgdl, useMmol);
        var unit = ReportFacts.GlucoseUnit(useMmol);
        var sentence = $"Meter readings: {readings.Count}, mean {G(values.Average())} {unit}, from {G(values.Min())} to {G(values.Max())} {unit}.";
        string? cutNote = cut
            ? $"Only the latest {Budget} readings are shown, from {ReportFacts.Instant(DateTimeOffset.FromUnixTimeMilliseconds(readings[0].Mills), request.Clock)}."
            : null;
        return new ReportDatasetOutput
        {
            Rows = [.. readings.Select(m => SignalRows.Row(("time", m.Mills), ("meterGlucose", ReportGlucose.Scale(m.Mgdl, useMmol))))],
            Summary = cutNote is null ? sentence : $"{sentence}\n{cutNote}",
            Facts =
            [
                ReportFacts.Count("Readings", readings.Count).Of("meterGlucose"),
                ReportFacts.Glucose("Mean", values.Average(), useMmol).Of("meterGlucose"),
            ],
            Sentence = sentence,
            SentenceAbout = ["meterGlucose"],
            CompleteFrom = cut ? readings[0].Mills : null,
            CutNote = cutNote,
            Context = context,
        };
    }

    /// <summary>
    /// The meter readings per day of the range. A period with no reading gives none, as nothing in it shows a meter
    /// sends its readings here; a read past <see cref="MaxTileReadings"/> gives none, as its first days were not read.
    /// </summary>
    private static async Task<ReportDatasetOutput> TilesAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var read = (await request.Services.GetRequiredService<IMeterGlucoseRepository>().GetAsync(
            request.From.UtcDateTime, request.To.UtcDateTime, null, null, MaxTileReadings + 1, 0, descending: true, cancellationToken)).ToList();
        var cut = read.Count > MaxTileReadings;
        var readings = read.Count(m => m.Mgdl > 0);
        if (readings > 0)
            request.ReadLog.Record(ReportReadCategory.MeterGlucose, readings);
        var days = (request.To - request.From).TotalDays;
        double? perDay = cut || readings == 0 || days <= 0 ? null : ScaledRounding.Round(readings / days, 1);

        var window = ReportFacts.Window(request.From, request.To, request.Clock);
        var sentence = cut
            ? $"Meter checks per day are not shown: the period has more than {MaxTileReadings.ToString("N0", CultureInfo.InvariantCulture)} meter readings."
            : perDay is { } rate
                ? $"Meter checks: {ReportFacts.Number(rate)} a day, {ReportFacts.Plural(readings, "reading")} in {ReportFacts.Number(days)} days."
                : "No meter readings in this period.";
        return new ReportDatasetOutput
        {
            Rows = [new Dictionary<string, object?> { ["checksPerDay"] = perDay }],
            Summary = $"Meter readings from {window}.\n{sentence}",
            Facts = perDay is { } value
                ? [ReportFacts.Figure("Meter checks per day", value, note: ReportFacts.InDays(readings, "reading", days)).Of("checksPerDay")]
                : [],
            Sentence = sentence,
            Context = $"{window}. {ReportFacts.Plural(readings, "meter reading")}.",
        };
    }
}
