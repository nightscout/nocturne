using System.Text.Json.Serialization;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CurrentStatusParameters : ReportDatasetParameters
{
    public const string Name = "current_status";
}

/// <summary>
/// One row as it is now: the hours since the latest trusted canonical reading (<see cref="ICanonicalGlucoseService.GetLatestTrustedAsync"/>,
/// as the People overview reads it) and, with alerts.read, the hours left on the sensor and the site trackers, from
/// each running tracker's expected end as the overview condenses it (<see cref="TrackerStatusCondenser.TrackerStatusNow.HoursLeft"/>).
/// With treatments.read it also gives the insulin and carbs on board, as the overview reads them
/// (<see cref="OnBoardFigures"/>); one that is not known is no data. The latest reading's rate of change is the
/// alert engine's own (<see cref="ReadingTrend"/>). The range is not read.
/// </summary>
internal sealed class CurrentStatusDataset : ReportDataset<CurrentStatusParameters>, ILiveFactDataset
{
    internal const string HoursSinceReading = "hoursSinceReading";
    internal const string SensorHoursLeft = "sensorHoursLeft";
    internal const string SiteHoursLeft = "siteHoursLeft";
    internal const string InsulinOnBoard = "insulinOnBoard";
    internal const string CarbsOnBoard = "carbsOnBoard";
    internal const string GlucoseRate = "glucoseRate";

    private const string InsulinFormat = "0.##";
    private const string CarbsFormat = "0";
    private const string RateFormat = "0.##";
    private const int RateDigits = 2;

    /// <summary>The fields read from the treatments, left out without <see cref="Scope.TreatmentsRead"/>.</summary>
    internal static readonly IReadOnlyList<string> OnBoardFields = [InsulinOnBoard, CarbsOnBoard];

    public override string Label => "Current status";

    public override string Description =>
        "The hours since the last glucose reading, the hours left on the sensor and the site, and the insulin and carbs on board, now.";

    public override string RequiredScope => Scope.GlucoseRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new(HoursSinceReading, "Hours since the last reading", ReportFieldKind.Number, "h",
            "Hours from the latest glucose reading to now.") { FlagFact = ReportFlagFact.Live },
        new(GlucoseRate, "Glucose rate of change", ReportFieldKind.Number, ReportField.GlucoseRateUnit,
            "How fast glucose is rising (positive) or falling (negative) at the latest reading, as the alert engine reads it. Blank when the reading has no rate.") { FlagFact = ReportFlagFact.Live },
        new(SensorHoursLeft, "Sensor hours left", ReportFieldKind.Number, "h",
            "Hours until the sensor tracker is due, now; negative once it is past due. The soonest when more than one runs.",
            Scope.AlertsRead) { FlagFact = ReportFlagFact.Live },
        new(SiteHoursLeft, "Site hours left", ReportFieldKind.Number, "h",
            "Hours until the site (cannula or pod) tracker is due, now; negative once it is past due. The soonest when more than one runs.",
            Scope.AlertsRead) { FlagFact = ReportFlagFact.Live },
        new(InsulinOnBoard, "Insulin on board", ReportFieldKind.Number, "U",
            "Units of insulin still working, now. Blank when it is not known.",
            Scope.TreatmentsRead) { FlagFact = ReportFlagFact.Live },
        new(CarbsOnBoard, "Carbs on board", ReportFieldKind.Number, "g",
            "Grams of carbs still to be absorbed, now. Blank when it is not known.",
            Scope.TreatmentsRead) { FlagFact = ReportFlagFact.Live },
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [];

    public override TimeSpan DefaultRange => TimeSpan.FromHours(24);

    public override int PointBudget => 1;

    public override async Task<ReportDatasetOutput> RunAsync(CurrentStatusParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var services = request.Services;
        var now = request.Now ?? services.GetRequiredService<TimeProvider>().GetUtcNow();
        var latest = await services.GetRequiredService<ICanonicalGlucoseService>().GetLatestTrustedAsync(cancellationToken);
        var trackers = request.HasScope(Scope.AlertsRead);
        var active = trackers
            ? await services.GetRequiredService<ITrackerRepository>().GetActiveInstancesAsync(cancellationToken)
            : null;
        var therapy = request.HasScope(Scope.TreatmentsRead);
        var onBoard = therapy
            ? await OnBoardFigures.ReadAsync(services.GetRequiredService<IIobCobReader>(), now, cancellationToken)
            : null;
        var trend = latest is null
            ? default
            : await ReadingTrend.ForAsync(latest, services.GetRequiredService<ICanonicalGlucoseService>(), cancellationToken);
        var row = RowOf(latest, trend.Rate, active, onBoard, now, request.ReadLog);

        var omitted = ReportOmittedField.Of(Fields, request);
        var lines = Lines(row, latest, request.Clock, request.UseMmol).ToList();
        if (omitted.Count > 0)
            lines.Add(ReportOmittedField.Line(omitted.Select(o => o.Field)));

        return new ReportDatasetOutput
        {
            Rows = [request.UseMmol && row[GlucoseRate] is double rate ? new(row) { [GlucoseRate] = SensorDetailDataset.Rate(rate, true) } : row],
            Summary = string.Join('\n', lines),
            Facts = FactsOf(row, request.UseMmol),
            Sentence = latest is null ? "No glucose readings." : null,
            Context = $"Now, {ReportFacts.Instant(now, request.Clock)}.",
            Omitted = omitted,
        };
    }

    /// <summary>
    /// The row from a latest reading and its rate of change (<paramref name="rate"/>, mg/dL per minute), the running trackers and the on board figures already read, and what they took
    /// recorded in <paramref name="readLog"/>. <paramref name="active"/> is null for a reader without
    /// <see cref="Scope.AlertsRead"/>, whose row leaves the tracker fields out, and <paramref name="onBoard"/> for one
    /// without <see cref="Scope.TreatmentsRead"/>, whose row leaves the on board fields out. The People overview reads
    /// all of them for each person, so it judges these facts on its own reads.
    /// </summary>
    internal static Dictionary<string, object?> RowOf(
        SensorGlucose? latest,
        decimal? rate,
        IEnumerable<TrackerInstance>? active,
        OnBoardFigures? onBoard,
        DateTimeOffset now,
        ReportReadLog readLog)
    {
        if (latest is not null)
            readLog.Record(ReportReadCategory.Glucose, 1);

        var row = new Dictionary<string, object?>
        {
            [HoursSinceReading] = latest is null
                ? null
                : ScaledRounding.Round(Math.Max(0, (now.UtcDateTime - latest.Timestamp).TotalHours), 1),
        };
        row[GlucoseRate] = rate is null || latest is null || now.UtcDateTime - latest.Timestamp > ReadingTrend.MaxGap
            ? null
            : ScaledRounding.Round((double)rate.Value, RateDigits);
        if (active is not null)
        {
            var statuses = TrackerStatusCondenser.All(active, now.UtcDateTime);
            if (statuses.Count > 0)
                readLog.Record(ReportReadCategory.Trackers, statuses.Count);
            row[SensorHoursLeft] = Soonest(statuses, TrackerCategory.Sensor);
            row[SiteHoursLeft] = Soonest(statuses, TrackerCategory.Cannula, TrackerCategory.Pod);
        }

        if (onBoard is not null)
        {
            readLog.Record(ReportReadCategory.Treatments, 0);
            row[InsulinOnBoard] = onBoard.Insulin;
            row[CarbsOnBoard] = onBoard.Carbs;
        }
        return row;
    }

    public bool JudgedOnLiveReads(ReportField fact) => true;

    /// <summary>
    /// <see cref="RowOf"/> on the overview's reads, with the trackers and the on board figures only where a fact asked
    /// needs their scope, as a read under those facts' scopes leaves the others out.
    /// </summary>
    public Dictionary<string, object?>? LiveRowOf(
        FlagLiveReads live, IReadOnlyList<ReportField> facts, DateTimeOffset from, DateTimeOffset now, ReportReadLog readLog)
    {
        var trackers = facts.Any(f => f.Scope == Scope.AlertsRead) ? live.ActiveTrackers : null;
        var onBoard = facts.Any(f => f.Scope == Scope.TreatmentsRead) ? live.OnBoard : null;
        return RowOf(live.Latest, live.GlucoseRate, trackers, onBoard, now, readLog);
    }

    private static double? Soonest(IEnumerable<TrackerStatusCondenser.TrackerStatusNow> statuses, params TrackerCategory[] categories) =>
        statuses.Where(s => categories.Contains(s.Status.Category)).Select(s => s.HoursLeft).Min();

    private static IEnumerable<string> Lines(IReadOnlyDictionary<string, object?> row, SensorGlucose? latest, ReportClock clock, bool useMmol)
    {
        yield return latest is null
            ? "Last glucose reading: none."
            : $"Last glucose reading: {ReportFacts.Instant(new DateTimeOffset(latest.Timestamp, TimeSpan.Zero), clock)}, "
                + $"{ReportFacts.Number((double)row[HoursSinceReading]!)} hours ago.";
        if (row[GlucoseRate] is double rate)
            yield return $"Glucose rate of change: {ReportFacts.Number(SensorDetailDataset.Rate(rate, useMmol)!.Value, RateFormat)} {ReportFacts.GlucoseUnit(useMmol)} per minute.";
        if (row.ContainsKey(SensorHoursLeft))
            yield return row[SensorHoursLeft] is double sensor ? $"Sensor hours left: {ReportFacts.Number(sensor)}." : "Sensor hours left: no running sensor tracker.";
        if (row.ContainsKey(SiteHoursLeft))
            yield return row[SiteHoursLeft] is double site ? $"Site hours left: {ReportFacts.Number(site)}." : "Site hours left: no running site tracker.";
        if (row.ContainsKey(InsulinOnBoard))
            yield return row[InsulinOnBoard] is double insulin ? $"Insulin on board: {ReportFacts.Number(insulin, InsulinFormat)} U." : "Insulin on board: not known.";
        if (row.ContainsKey(CarbsOnBoard))
            yield return row[CarbsOnBoard] is double carbs ? $"Carbs on board: {ReportFacts.Number(carbs, CarbsFormat)} g." : "Carbs on board: not known.";
    }

    private static IReadOnlyList<ReportFact> FactsOf(IReadOnlyDictionary<string, object?> row, bool useMmol)
    {
        var facts = new List<ReportFact>();
        if (row.GetValueOrDefault(HoursSinceReading) is double since)
            facts.Add(new ReportFact("Last reading", ReportFacts.Number(since), "h", "ago", [HoursSinceReading]));
        if (row.GetValueOrDefault(GlucoseRate) is double rate)
            facts.Add(new ReportFact(
                "Glucose rate", ReportFacts.Number(SensorDetailDataset.Rate(rate, useMmol)!.Value, RateFormat), $"{ReportFacts.GlucoseUnit(useMmol)}/min", null, [GlucoseRate]));
        if (row.GetValueOrDefault(SensorHoursLeft) is double sensor)
            facts.Add(new ReportFact("Sensor", ReportFacts.Number(sensor), "h", "left", [SensorHoursLeft]));
        if (row.GetValueOrDefault(SiteHoursLeft) is double site)
            facts.Add(new ReportFact("Site", ReportFacts.Number(site), "h", "left", [SiteHoursLeft]));
        if (row.GetValueOrDefault(InsulinOnBoard) is double insulin)
            facts.Add(new ReportFact("Insulin on board", ReportFacts.Number(insulin, InsulinFormat), "U", null, [InsulinOnBoard]));
        if (row.GetValueOrDefault(CarbsOnBoard) is double carbs)
            facts.Add(new ReportFact("Carbs on board", ReportFacts.Number(carbs, CarbsFormat), "g", null, [CarbsOnBoard]));
        return facts;
    }
}
