using System.ComponentModel;
using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Repositories;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DailySummaryParameters : ReportDatasetParameters
{
    public const string Name = "daily_summary";

    [Description("Only the days that had something, or every other day. Optional; every day when missing.")]
    public ReportDayFilter? Days { get; init; }
}

/// <summary>
/// One row per local day, as the calendar report's punch card computes it
/// (<c>GET /api/v4/statistics/punch-card</c>, <see cref="PunchCardReader"/>):
/// time in each band, mean glucose and, with treatments.read, the day's insulin and carbs.
/// </summary>
/// <remarks>
/// The punch card also carries each day's readings; they are not served. Without treatments.read no
/// insulin or carb record is read, and the insulin and carb columns are omitted.
/// </remarks>
internal sealed class DailySummaryDataset : ReportDataset<DailySummaryParameters>
{
    public override string Label => "Daily summary";

    public override string Description => "One row for each day: time in range, mean glucose, insulin and carbs.";

    public override string RequiredScope => Scope.GlucoseRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("date", "Date", ReportFieldKind.Category, null, "The local date, yyyy-MM-dd."),
        new("day", "Day", ReportFieldKind.Day, null, "Local midnight at the start of the day, Unix milliseconds."),
        new("readings", "Readings", ReportFieldKind.Number, null, "The day's glucose readings.", Aggregate: ReportAggregate.Sum),
        new("timeInRange", "In range", ReportFieldKind.Percent, "%", "Percent of the day's covered time in range.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("timeBelow", "Below range", ReportFieldKind.Percent, "%", "Percent of the day's covered time below range (low and very low).", Color: ChartColor.GlucoseLow, Aggregate: ReportAggregate.Mean),
        new("timeAbove", "Above range", ReportFieldKind.Percent, "%", "Percent of the day's covered time above range (high and very high).", Color: ChartColor.GlucoseHigh, Aggregate: ReportAggregate.Mean),
        new("mean", "Mean glucose", ReportFieldKind.Number, ReportField.GlucoseUnit, "The mean of the day's readings.", Color: ChartColor.GlucoseInRange, Aggregate: ReportAggregate.Mean),
        new("totalInsulin", "Insulin", ReportFieldKind.Number, "U", "The day's insulin, bolus and basal.", Scope.TreatmentsRead, ChartColor.InsulinBolus, Aggregate: ReportAggregate.Sum),
        new("totalBolus", "Bolus", ReportFieldKind.Number, "U", "The day's bolus insulin, the algorithm's included.", Scope.TreatmentsRead, ChartColor.InsulinBolus, Aggregate: ReportAggregate.Sum),
        new("totalBasal", "Basal", ReportFieldKind.Number, "U", "The day's basal insulin.", Scope.TreatmentsRead, ChartColor.InsulinBasal, Aggregate: ReportAggregate.Sum),
        GlucoseStatisticsDataset.BasalEstimatedField,
        GlucoseStatisticsDataset.BasalScheduleMissingField with { Aggregate = ReportAggregate.Sum },
        new("totalCarbs", "Carbs", ReportFieldKind.Number, "g", "The day's carbs.", Scope.TreatmentsRead, ChartColor.Carbs, Aggregate: ReportAggregate.Sum),
        new("partial", "Partial day", ReportFieldKind.Category, null,
            "true for a day that starts before the last 24 hours a history-limited token reads: its row covers only part of the day."),
        .. SensorRangeShareFields.Of("day's covered time"),
    ];

    /// <summary>The fields read from insulin and carb records.</summary>
    internal static readonly IReadOnlyList<string> TreatmentFields =
    [
        "totalInsulin", "totalBolus", "totalBasal", GlucoseStatisticsDataset.BasalEstimatedField.Name,
        GlucoseStatisticsDataset.BasalScheduleMissingField.Name, "totalCarbs",
    ];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark switch
    {
        ReportMark.Bars => new ReportLayerBindings { X = "day", Y = ["timeBelow", "timeInRange", "timeAbove"], Stacked = true },
        ReportMark.Line or ReportMark.Points => new ReportLayerBindings { X = "day", Y = ["timeInRange"] },
        _ => null,
    };

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Bars, ReportMark.Line, ReportMark.Points];

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    public override int PointBudget => V4ReadLimits.MaxAnalyticsSpanDays + 1;

    public override IEnumerable<(string Field, string Message)> Validate(DailySummaryParameters parameters) =>
        parameters.Days?.Validate("days") ?? [];

    public override async Task<ReportDatasetOutput> RunAsync(DailySummaryParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var services = request.Services;
        var treatments = request.HasScope(Scope.TreatmentsRead);
        var dayFilter = parameters.Days;
        if (dayFilter is { NeedsTreatments: true } && !treatments)
            return DailyProfileDataset.DayFilterWithheld("Daily summary", dayFilter);
        var omitted = ReportOmittedField.Of(Fields, request);

        var clock = await request.Cache.ClockAsync(request, cancellationToken);
        if (clock.Zone is not { } zone)
            return new ReportDatasetOutput
            {
                Rows = [],
                Summary = $"Daily summary: no data. The days cannot be placed without a time zone ({clock.Reason}). Set one in the profile.",
                Omitted = omitted,
            };

        var startDate = LocalSlotBinning.LocalDay(request.From.ToUnixTimeMilliseconds(), zone);
        var endDate = LocalSlotBinning.LocalDay(request.To.ToUnixTimeMilliseconds() - 1, zone);
        var read = await services.GetRequiredService<PunchCardReader>().ReadAsync(
            startDate, endDate, zone, treatments, schedule: request.HasScope(Scope.TherapyRead), excludedDays: false, cancellationToken);
        var glucose = read.Glucose;

        if (glucose.Count > 0)
            request.ReadLog.Record(ReportReadCategory.Glucose, glucose.Count);
        if (read.TreatmentRecordCount > 0)
            request.ReadLog.Record(ReportReadCategory.Treatments, read.TreatmentRecordCount);
        if (read.ScheduleRead)
            request.ReadLog.Record(ReportReadCategory.Profiles, 0);

        var useMmol = request.UseMmol;
        var days = read.Card.Months.SelectMany(m => m.Days).OrderBy(d => d.Timestamp).ToList();
        DaySelection? selection = null;
        if (dayFilter is not null && days.Count > 0)
        {
            selection = await SelectDaysAsync(dayFilter, days, glucose, read.Carbs, zone, request, cancellationToken);
            var kept = selection.Kept.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToHashSet();
            days = [.. days.Where(d => kept.Contains(d.Date))];
        }
        var rows = days.Select(d =>
        {
            var any = d.TotalReadings > 0;
            static double? R(double? total, int digits) => total is { } value ? ScaledRounding.Round(value, digits) : null;
            double? P(double percent) => any ? ScaledRounding.Round(percent, 1) : null;
            var row = new Dictionary<string, object?>
            {
                ["date"] = d.Date,
                ["day"] = d.Timestamp,
                ["readings"] = d.TotalReadings,
                ["timeInRange"] = P(d.InRangePercent),
                ["timeBelow"] = P(d.VeryLowPercent + d.LowPercent),
                ["timeAbove"] = P(d.HighPercent + d.VeryHighPercent),
                ["mean"] = any ? ReportGlucose.Scale(d.AverageGlucose, useMmol) : null,
                ["partial"] = request.HistoryClamped && d.Timestamp < request.From.ToUnixTimeMilliseconds(),
            };
            SensorRangeShareFields.Put(row, d.OutsideSensorRange, any);
            if (treatments)
            {
                row["totalInsulin"] = R(d.TotalInsulin, 1);
                row["totalBolus"] = R(d.TotalBolus, 1);
                row["totalBasal"] = R(d.TotalBasal, 1);
                row[GlucoseStatisticsDataset.BasalEstimatedField.Name] = d.IsBasalEstimated;
                row[GlucoseStatisticsDataset.BasalScheduleMissingField.Name] =
                    GlucoseStatisticsDataset.ScheduleMissingHours(d.BasalScheduleMissingHours, d.BasalScheduleWithheldHours);
                row["totalCarbs"] = R(d.TotalCarbs, 0);
            }
            return (IReadOnlyDictionary<string, object?>)row;
        }).ToList();

        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = (dayFilter is null ? "" : dayFilter.Summary(selection) + "\n")
                + Summarise(rows, startDate, endDate, useMmol, [.. omitted.Select(o => o.Field)], request.HistoryClamped ? request.From : null, request.Clock),
            Facts = FactsOf(rows, useMmol, omitted.Count == 0),
            Sentence = rows.Any(r => r["readings"] is int n && n > 0)
                ? string.Join(' ', new[] { "One row per local day; no figure is averaged across days.", EstimateNote(rows) }.OfType<string>())
                : "No glucose readings in this period.",
            Context = (dayFilter is null ? "" : dayFilter.Summary(selection) + " ")
                + $"Local days {request.Clock.Date(startDate)} to {request.Clock.Date(endDate)}. {rows.Count(r => r["readings"] is int n && n > 0)} of {rows.Count} days with readings.",
            FieldLabels = DailyProfileDataset.DayFieldLabels(Fields, dayFilter),
            Name = ReportNames.Of(parameters),
            Days = selection is null ? null : ReportDayCounts.Of(selection),
            Omitted = omitted,
            Window = days.Count == 0 ? null : new ReportWindow(days[0].Timestamp, days[^1].EndTimestamp),
        };
    }

    /// <summary>
    /// The days a day filter keeps, from the readings and records already read; exercise and illness are
    /// read as spans once for the range. A day that starts before what a history-clamped token reads is
    /// in neither group (<see cref="DayConditions"/>).
    /// </summary>
    private static async Task<DaySelection> SelectDaysAsync(
        ReportDayFilter filter, IReadOnlyList<Core.Models.PunchCardDay> days, IReadOnlyList<Core.Models.V4.SensorGlucose> glucose,
        IReadOnlyList<Core.Models.V4.CarbIntake> carbs, TimeZoneInfo zone, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var starts = days.Select(d => d.Timestamp).Append(days[^1].EndTimestamp).ToList();
        var firstDay = DateOnly.ParseExact(days[0].Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = starts[^1];
        List<MillsInterval> spans = [];
        var spansRead = 0;
        var marksRead = 0;
        if (filter.Kind == ReportDayKind.Illness)
        {
            var found = await request.Services.GetRequiredService<IStateSpanRepository>().GetByCategories(
                [StateSpanCategory.Illness], DateTimeOffset.FromUnixTimeMilliseconds(starts[0]).UtcDateTime,
                DateTimeOffset.FromUnixTimeMilliseconds(end).UtcDateTime, cancellationToken);
            spans = [.. StateSpanIntervals.Of(found, StateSpanCategory.Illness, end).Select(s => s.Interval)];
            spansRead = spans.Count;
        }
        IReadOnlyList<MillsInterval> exercise = [];
        if (filter.Kind == ReportDayKind.Exercise)
        {
            var exerciseRead = await request.Services.GetRequiredService<ExerciseTimeReader>().ReadAsync(starts[0], end, cancellationToken);
            exercise = exerciseRead.Intervals;
            (spansRead, marksRead) = (exerciseRead.SpansRead, exerciseRead.MarksRead);
        }
        DailyProfileDataset.RecordDayFilterRead(request.ReadLog, filter, spansRead, marksRead);
        var now = request.Services.GetRequiredService<TimeProvider>().GetUtcNow().ToUnixTimeMilliseconds();
        return DayConditions.Select(
            filter.ToCondition(), firstDay, starts, zone,
            [.. glucose.Select(GlucoseSample.Of).OrderBy(g => g.Mills)],
            carbs.Select(c => new CarbEvent(c.Mills, c.Carbs)),
            exercise,
            spans,
            request.HistoryClamped ? request.From.ToUnixTimeMilliseconds() : null,
            new MillsInterval(starts[0], Math.Min(end, now)));
    }

    /// <summary>The extremes across the days, each with its date as the note.</summary>
    internal static IReadOnlyList<ReportFact> FactsOf(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows, bool useMmol, bool treatments)
    {
        static ReportText? Date(IReadOnlyDictionary<string, object?> row) => ReportText.Words((string?)row["date"]);
        var withData = rows.Where(r => r["readings"] is int n && n > 0).ToList();
        var facts = new List<ReportFact>();
        if (withData.Count > 0)
        {
            var best = withData.MaxBy(r => (double)r["timeInRange"]!)!;
            var worst = withData.MinBy(r => (double)r["timeInRange"]!)!;
            var mostBelow = withData.MaxBy(r => (double)r["timeBelow"]!)!;
            var highest = withData.MaxBy(r => (double)r["mean"]!)!;
            facts.Add(ReportFacts.Percent("Highest time in range", (double)best["timeInRange"]!, Date(best)).Of("timeInRange"));
            facts.Add(ReportFacts.Percent("Lowest time in range", (double)worst["timeInRange"]!, Date(worst)).Of("timeInRange"));
            facts.Add(ReportFacts.Percent("Most below range", (double)mostBelow["timeBelow"]!, (double)mostBelow["timeBelow"]! > 0 ? Date(mostBelow) : ReportText.Words("on no day")).Of("timeBelow"));
            facts.Add(ReportFacts.Figure("Highest mean", (double)highest["mean"]!, ReportFacts.GlucoseUnit(useMmol), ReportFacts.GlucoseFormat(useMmol), Date(highest)).Of("mean"));
        }
        var recorded = rows.Where(r => r.GetValueOrDefault("totalInsulin") is double).ToList();
        if (treatments && recorded.Count > 0)
        {
            var most = recorded.MaxBy(r => (double)r["totalInsulin"]!)!;
            var carbs = recorded.MaxBy(r => (double)r["totalCarbs"]!)!;
            facts.Add(ReportFacts.Figure("Most insulin", (double)most["totalInsulin"]!, "U", note: Date(most)).Of("totalInsulin"));
            facts.Add(ReportFacts.Figure("Most carbs", (double)carbs["totalCarbs"]!, "g", "0", Date(carbs)).Of("totalCarbs"));
        }
        return facts;
    }

    /// <summary>On how many days the mean is an estimate; null when on none.</summary>
    private static string? EstimateNote(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows)
    {
        var days = rows.Count(r => r.GetValueOrDefault(SensorRangeShareFields.Below) is > 0.0 || r.GetValueOrDefault(SensorRangeShareFields.Above) is > 0.0);
        return days == 0 ? null : $"The mean is an estimate on {ReportFacts.Plural(days, "day")}, when the sensor showed LOW or HIGH.";
    }

    /// <summary>A row's <c>date</c> key, yyyy-MM-dd, as <paramref name="clock"/> writes a date.</summary>
    private static string? DayWords(object? date, ReportClock clock) =>
        date is string key && DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? clock.Date(day)
            : date?.ToString();

    /// <summary>The days the rows cover, and the extremes across them; no figure is averaged across days.</summary>
    internal static string Summarise(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        DateOnly start,
        DateOnly end,
        bool useMmol,
        IReadOnlyList<string> omitted,
        DateTimeOffset? clampedFrom = null,
        ReportClock? clock = null)
    {
        clock ??= ReportClock.Utc;
        string N(object? value, string format) => value is IFormattable f ? f.ToString(format, CultureInfo.InvariantCulture) : "no data";
        var lines = new List<string>
        {
            $"Daily summary over local days {clock.Date(start)} to {clock.Date(end)}.",
        };

        if (clampedFrom is { } cut && rows.FirstOrDefault(r => r.GetValueOrDefault("partial") is true) is { } first)
            lines.Add($"The day {DayWords(first["date"], clock)} is partial: this token reads only the last 24 hours, so its row starts at "
                + $"{ReportFacts.Instant(cut, clock)}.");

        var withData = rows.Where(r => r["readings"] is int n && n > 0).ToList();
        lines.Add($"Days with glucose readings: {withData.Count} of {rows.Count}.");
        if (withData.Count > 0)
        {
            var unit = useMmol ? "mmol/L" : "mg/dL";
            var glucose = useMmol ? "0.0" : "0";
            var best = withData.MaxBy(r => (double)r["timeInRange"]!)!;
            var worst = withData.MinBy(r => (double)r["timeInRange"]!)!;
            var mostBelow = withData.MaxBy(r => (double)r["timeBelow"]!)!;
            var highest = withData.MaxBy(r => (double)r["mean"]!)!;
            lines.Add($"Time in range by day: highest {N(best["timeInRange"], "0.#")}% on {best["date"]}, lowest {N(worst["timeInRange"], "0.#")}% on {worst["date"]}.");
            lines.Add((double)mostBelow["timeBelow"]! > 0
                ? $"Most time below range: {N(mostBelow["timeBelow"], "0.#")}% on {mostBelow["date"]}."
                : "No time below range on any day.");
            lines.Add($"Highest daily mean: {N(highest["mean"], glucose)} {unit} on {highest["date"]}.");
            if (EstimateNote(withData) is { } note)
                lines.Add(note);
        }

        var recorded = rows.Where(r => r.GetValueOrDefault("totalInsulin") is double).ToList();
        if (omitted.Count == 0 && rows.Count > recorded.Count)
            lines.Add($"No insulin or carb records on {rows.Count - recorded.Count} of {ReportFacts.Plural(rows.Count, "day")}.");
        if (omitted.Count == 0 && recorded.Count > 0)
        {
            var most = recorded.MaxBy(r => (double)r["totalInsulin"]!)!;
            var least = recorded.MinBy(r => (double)r["totalInsulin"]!)!;
            var carbs = recorded.MaxBy(r => (double)r["totalCarbs"]!)!;
            lines.Add(Equals(least["totalInsulin"], most["totalInsulin"])
                ? $"Insulin by day: {N(most["totalInsulin"], "0.#")} U on every {(recorded.Count == rows.Count ? "day" : "day with records")}."
                : $"Insulin by day: from {N(least["totalInsulin"], "0.#")} U on {least["date"]} to {N(most["totalInsulin"], "0.#")} U on {most["date"]}.");
            var missing = rows.Select(r => r.GetValueOrDefault(GlucoseStatisticsDataset.BasalScheduleMissingField.Name))
                .OfType<double>().Where(hours => hours > 0).ToList();
            if (missing.Count > 0)
                lines.Add(GlucoseStatisticsDataset.ScheduleMissingNote(
                    missing.Sum(), $" over {ReportFacts.Plural(missing.Count, "day")}").TrimStart());
            lines.Add($"Most carbs: {N(carbs["totalCarbs"], "0")} g on {carbs["date"]}.");
        }

        if (omitted.Count > 0)
            lines.Add(ReportOmittedField.Line(omitted));
        return string.Join('\n', lines);
    }
}
