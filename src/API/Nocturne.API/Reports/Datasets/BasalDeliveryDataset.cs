using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.API.Services.ChartData;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record BasalDeliveryParameters : ReportDatasetParameters
{
    public const string Name = "basal_delivery";
}

/// <summary>
/// The basal of the dashboard's basal track, without what a bolus counts (<see cref="IChartDataService.GetBasalSeriesAsync"/>,
/// <c>GET /api/v4/chartdata/basal-series</c>): the delivered rate at each change, the rate of an extended bolus
/// delivered as a temp basal apart from it, and the rate the schedule called for there. The scheduled rate is the
/// profile's, so it needs therapy.read; the service reads the profile for every caller, and the audit says so.
/// </summary>
internal sealed class BasalDeliveryDataset : ReportDataset<BasalDeliveryParameters>
{
    public const int Budget = 2000;

    public override string Label => "Basal delivery";

    public override string Description => "The basal rate delivered over time, beside the rate of the schedule.";

    public override string RequiredScope => Scope.TreatmentsRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("time", "Time", ReportFieldKind.Time, null, "When the rate starts, Unix milliseconds."),
        new("delivered", "Delivered basal", ReportFieldKind.Number, "U/h", "The basal rate delivered, empty from where it is not known.",
            Color: ChartColor.InsulinBasal, Step: true, Aggregate: ReportAggregate.Last) { NullEnds = true },
        new("extended_bolus", "Extended bolus", ReportFieldKind.Number, "U/h",
            "The rate of an extended bolus that the pump gave as a temp basal, which the delivered basal leaves out. Empty where none ran.",
            Color: ChartColor.InsulinExtendedBolus, Step: true, Aggregate: ReportAggregate.Last) { NullEnds = true },
        new("scheduled", "Scheduled basal", ReportFieldKind.Number, "U/h", "The rate the basal schedule called for, an override's scale included.",
            Scope.TherapyRead, ChartColor.InsulinScheduledBasal, Step: true, Aggregate: ReportAggregate.Last, Setting: ReportSetting.Profile) { NullEnds = true },
        new("origin", "Origin", ReportFieldKind.Category, null, "Where the delivered rate came from: Algorithm, Scheduled, Manual, ExtendedBolus, Suspended, Inferred or Unknown."),
    ];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark switch
    {
        ReportMark.Area => new ReportLayerBindings { X = "time", Y = ["delivered"] },
        ReportMark.Line => new ReportLayerBindings { X = "time", Y = ["delivered", "scheduled"] },
        _ => null,
    };

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Area, ReportMark.Line];

    public override TimeSpan DefaultRange => TimeSpan.FromHours(24);

    public override TimeSpan MaxRange => TimeSpan.FromDays(14);

    public override int PointBudget => Budget;

    public override string? ReadVariant(ReportReadShape shape) => shape.Whole ? "whole" : null;

    /// <summary>
    /// A layer folded by the last value of each slot needs every change: thinned to the first change of each interval,
    /// a slot's last value would be whichever change the thinning kept.
    /// </summary>
    public override bool FoldsWhole => true;

    public override async Task<ReportDatasetOutput> RunAsync(BasalDeliveryParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var from = request.From.ToUnixTimeMilliseconds();
        var to = request.To.ToUnixTimeMilliseconds();
        var series = (await request.Services.GetRequiredService<IChartDataService>().GetBasalSeriesAsync(from, to, cancellationToken))
            .OrderBy(p => p.Timestamp)
            .ToList();
        // The rows are what was delivered, so a range with no known rate has none.
        if (series.All(p => p.Rate is null))
            series = [];
        if (series.Count > 0)
            request.ReadLog.Record(ReportReadCategory.Treatments, series.Count(p => p.Rate is not null));

        // The series is built on the profile's schedule whatever the token holds (a scheduled or
        // inferred row's delivered rate is the schedule's), so the profile is read in every case.
        if (series.Count > 0)
            request.ReadLog.Record(ReportReadCategory.Profiles, 0);
        var therapy = request.HasScope(Scope.TherapyRead);

        var interval = request.Whole ? 1 : GlucoseSeriesDataset.IntervalFor(request.From, request.To, 1, SlotBudget(series));
        var kept = request.Whole ? series : Thin(series, from, interval);
        var rows = kept.Select(p => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["time"] = p.Timestamp,
            ["delivered"] = p.BasalRate,
            ["extended_bolus"] = p.ExtendedBolusRate is { } extended ? ScaledRounding.Round(extended, 3) : null,
            ["scheduled"] = therapy ? ScheduledOf(p) : null,
            ["origin"] = p.Origin.ToString(),
        }).ToList();

        var omitted = ReportOmittedField.Of(Fields, request);
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = Summarise(series, request.From, request.To, therapy, [.. omitted.Select(o => o.Field)], request.Clock),
            Facts = FactsOf(series, therapy),
            Sentence = series.Count == 0 ? "No basal records in this period."
                : "Changes by origin: " + string.Join(", ", series.GroupBy(p => p.Origin).OrderByDescending(g => g.Count())
                    .Select(g => $"{g.Key} {g.Count()}")) + ".",
            SentenceAbout = series.Count == 0 ? null : ["delivered"],
            Context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(series.Count(p => p.Rate is not null), "rate change")}.",
            Omitted = omitted,
            AxisMaxima = ReportDatasetOutput.BasalAxisMaxima(
                ("delivered", series.Select(p => (p.BasalRate, p.IsMomentary))),
                ("extended_bolus", series.Select(p => (p.ExtendedBolusRate, p.IsMomentary)))),
            Resolution = new ReportResolution(1, interval, series.Count, rows.Count, rows.Count < series.Count),
        };
    }

    /// <summary>
    /// The first change in each slot of <paramref name="intervalMinutes"/>, every change when they fit the budget. The
    /// slot's last change is kept too when only one of the two has a rate, so that no rate is held across a gap that
    /// begins inside a slot, and no gap across a rate.
    /// </summary>
    internal static List<BasalPoint> Thin(IReadOnlyList<BasalPoint> series, long fromMills, int intervalMinutes)
    {
        if (series.Count <= Budget)
            return [.. series];
        var slot = intervalMinutes * 60_000L;
        return [.. series.GroupBy(p => Math.Max(0, p.Timestamp - fromMills) / slot).SelectMany(g =>
            g.First().Rate is null == g.Last().Rate is null ? new[] { g.First() } : [g.First(), g.Last()])];
    }

    /// <summary>The slots a thinned series may have: a series with gaps can keep two changes of one (<see cref="Thin"/>).</summary>
    private static int SlotBudget(IReadOnlyList<BasalPoint> series) => series.Any(p => p.Rate is null) ? Budget / 2 : Budget;

    /// <summary>The scheduled rate, rounded as <see cref="BasalPoint.BasalRate"/> is, so that an equal rate compares equal.</summary>
    private static double? ScheduledOf(BasalPoint point) => point.ScheduledRate is { } rate ? ScaledRounding.Round(rate, 3) : null;

    /// <summary>The delivered and scheduled rates' extremes, and the changes above and below the schedule.</summary>
    internal static IReadOnlyList<ReportFact> FactsOf(IReadOnlyList<BasalPoint> series, bool therapy)
    {
        if (series.Count == 0)
            return [];
        static ReportNumber N(double value) => new(value, "0.##");
        var rates = series.Select(p => p.BasalRate).OfType<double>().ToList();
        var facts = new List<ReportFact>
        {
            ReportFacts.Figure("Lowest delivered", rates.Min(), "U/h", "0.##").Of("delivered"),
            ReportFacts.Figure("Highest delivered", BasalAxis.HighestDelivered(series)!.Value, "U/h", "0.##").Of("delivered"),
        };
        var scheduled = series.Where(p => p.ScheduledRate is not null).Select(p => p.ScheduledRate!.Value).ToList();
        if (therapy && scheduled.Count > 0)
        {
            facts.Add(new ReportFact("Scheduled", scheduled.Min() == scheduled.Max()
                    ? ReportText.Of($"{N(scheduled.Min())}")
                    : ReportText.Of($"{N(scheduled.Min())}-{N(scheduled.Max())}"),
                "U/h",
                About: ["scheduled"]));
            facts.Add(ReportFacts.Count("Above schedule", series.Count(p => p.BasalRate > ScheduledOf(p)), "changes").Of("delivered", "scheduled").AgainstSettings());
            facts.Add(ReportFacts.Count("Below schedule", series.Count(p => p.BasalRate < ScheduledOf(p)), "changes").Of("delivered", "scheduled").AgainstSettings());
        }
        return facts;
    }

    /// <summary>The rates' extremes and the changes by origin: counts of rows, not a time-weighted total.</summary>
    internal static string Summarise(
        IReadOnlyList<BasalPoint> series, DateTimeOffset from, DateTimeOffset to, bool therapy, IReadOnlyList<string> omitted, ReportClock? clock = null)
    {
        static string N(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"Basal delivery from {ReportFacts.Window(from, to, clock)}."),
        };
        if (series.Count == 0)
        {
            lines.Add("No basal records in this period.");
        }
        else
        {
            var rates = series.Select(p => p.BasalRate).OfType<double>().ToList();
            lines.Add($"Rate changes: {rates.Count}. Delivered rate from {N(rates.Min())} to {N(BasalAxis.HighestDelivered(series)!.Value)} U/h.");
            var scheduled = series.Where(p => p.ScheduledRate is not null).Select(p => p.ScheduledRate!.Value).ToList();
            if (therapy && scheduled.Count > 0)
            {
                lines.Add($"Scheduled rate from {N(scheduled.Min())} to {N(scheduled.Max())} U/h.");
                var above = series.Count(p => p.BasalRate > ScheduledOf(p));
                var below = series.Count(p => p.BasalRate < ScheduledOf(p));
                lines.Add($"Changes to a rate above the schedule: {above}. Below it: {below}.");
            }
            lines.Add("Changes by origin: " + string.Join(", ", series.GroupBy(p => p.Origin).OrderByDescending(g => g.Count())
                .Select(g => $"{g.Key} {g.Count()}")) + ".");
            if (rates.Count < series.Count)
                lines.Add("Unknown marks time in which neither a pump record nor the basal schedule tells the delivered rate.");
        }
        if (omitted.Count > 0)
            lines.Add("The schedule on its own is omitted: it needs the therapy.read scope, which this token does not hold. "
                + "A row from the schedule still shows the scheduled rate as the delivered rate.");
        return string.Join('\n', lines);
    }
}
