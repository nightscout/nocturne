using System.Text.Json.Serialization;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AidUseParameters : ReportDatasetParameters
{
    public const string Name = "aid_use";
}

/// <summary>
/// How much of the range the AID system ran and was in control, as <c>GET /api/v4/statistics/aid-system-metrics</c>
/// measures it: the same records (<see cref="AidSystemMetricsReader.ReadRecordsAsync"/>) and the same calculation
/// (<see cref="AidSystemMetricsReader.Calculate"/>), over the time of each registered pump with an AID algorithm.
/// </summary>
/// <remarks>
/// A pump's own algorithm is measured from its temp basals, so a read without <see cref="Scope.TreatmentsRead"/>
/// would give no figure for it while an open-source system still had one; without that scope every figure is left
/// out and nothing is read. The coverage is the time of the pumps whose records gave a figure: time on injections,
/// on a pump with no AID algorithm, or with no records, is not covered, so a judgement over a range with much of it
/// says there was too little data.
/// </remarks>
internal sealed class AidUseDataset : ReportDataset<AidUseParameters>
{
    internal const string CoverageField = "aidCoveredPercent";

    private static readonly ReportFlagFact AidFact = new(ReportFlagFactKind.Period, ReportRangeFamily.None, CoverageField);

    public override string Label => "AID use";

    public override string Description => "How much of the time the AID system ran, and how much of it the algorithm was in control.";

    public override string RequiredScope => Scope.DevicesRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("aidActivePercent", "AID active", ReportFieldKind.Percent, "%",
            "Percent of the time on an AID pump with the algorithm in control: loop cycles enacted with the loop closed, "
            + "or the temp basals a pump's own algorithm set.", Scope.TreatmentsRead)
            { FlagFact = AidFact },
        new("aidRunningPercent", "AID running", ReportFieldKind.Percent, "%",
            "Percent of the time on an AID pump with the system running, in open or closed loop: every loop cycle, "
            + "or every temp basal a pump's own algorithm delivered.", Scope.TreatmentsRead)
            { FlagFact = AidFact },
        new(CoverageField, "AID pump time", ReportFieldKind.Percent, "%",
            "Percent of the range on a registered pump with an AID algorithm whose records gave a figure.", Scope.TreatmentsRead)
            { FlagFact = ReportFlagFact.Period },
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [];

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    public override int PointBudget => 1;

    public override async Task<ReportDatasetOutput> RunAsync(AidUseParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var omitted = ReportOmittedField.Of(Fields, request);
        if (!request.HasScope(Scope.TreatmentsRead))
        {
            return new ReportDatasetOutput
            {
                Rows = [Row(null)],
                Summary = string.Join('\n', $"AID use from {ReportFacts.Window(request.From, request.To, request.Clock)}.",
                    ReportOmittedField.Line(omitted.Select(o => o.Field))),
                Facts = [],
                Sentence = "AID use needs treatments.read.",
                Context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}.",
                Omitted = omitted,
            };
        }

        var from = request.From.UtcDateTime;
        var to = request.To.UtcDateTime;
        var reader = request.Services.GetRequiredService<AidSystemMetricsReader>();
        var (records, clock) = await reader.ReadRecordsAsync(from, to, aidUseOnly: true, cancellationToken);
        if (records.LoopCycles.Count > 0)
            request.ReadLog.Record(ReportReadCategory.DeviceStatus, records.LoopCycles.Count);
        if (records.TempBasals.Count > 0)
            request.ReadLog.Record(ReportReadCategory.Treatments, records.TempBasals.Count);

        var metrics = reader.Calculate(records, from, to, clock);
        var row = Row(new Figures(metrics.AidActivePercent, metrics.PumpUsePercent, Covered(metrics, from, to)));

        return new ReportDatasetOutput
        {
            Rows = [row],
            Summary = Summarise(row, request.From, request.To, request.Clock),
            Facts = FactsOf(row),
            Sentence = row["aidActivePercent"] is null
                ? "No AID pump with records in this period."
                : "The share of the AID pump time with the system running, and with the algorithm in control.",
            Context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. "
                + ReportFacts.Plural(metrics.Segments.Count, "AID pump period") + ".",
        };
    }

    private sealed record Figures(double? Active, double? Running, double? Covered);

    private static Dictionary<string, object?> Row(Figures? figures) => new()
    {
        ["aidActivePercent"] = figures?.Active,
        ["aidRunningPercent"] = figures?.Running,
        [CoverageField] = figures?.Covered,
    };

    /// <summary>
    /// The percent of the range covered by the segments that gave an AID active figure, which
    /// <see cref="AidMetricsService"/> weights it over; null when none did.
    /// </summary>
    internal static double? Covered(AidSystemMetrics metrics, DateTime from, DateTime to)
    {
        var range = to - from;
        var measured = metrics.Segments.Where(s => s.Metrics.AidActivePercent.HasValue).Select(s => (s.StartDate, s.EndDate)).ToList();
        if (measured.Count == 0 || range <= TimeSpan.Zero)
            return null;
        return ScaledRounding.Round(Math.Min(100, IntervalUnion.Length(measured) / range * 100), 1);
    }

    private static IReadOnlyList<ReportFact> FactsOf(IReadOnlyDictionary<string, object?> row)
    {
        var facts = new List<ReportFact>();
        if (row["aidActivePercent"] is double active)
            facts.Add(ReportFacts.Percent("AID active", active, Covering(row)).Of("aidActivePercent"));
        if (row["aidRunningPercent"] is double running)
            facts.Add(ReportFacts.Percent("AID running", running, Covering(row)).Of("aidRunningPercent"));
        return facts;
    }

    private static ReportText? Covering(IReadOnlyDictionary<string, object?> row) =>
        row[CoverageField] is double covered ? ReportText.Of($"over {new ReportNumber(covered, Percent: true)} of the range") : null;

    internal static string Summarise(IReadOnlyDictionary<string, object?> row, DateTimeOffset from, DateTimeOffset to, ReportClock? clock = null)
    {
        var lines = new List<string> { $"AID use from {ReportFacts.Window(from, to, clock)}." };
        if (row["aidActivePercent"] is not double active)
        {
            lines.Add("No registered pump with an AID algorithm has records in this period.");
            return string.Join('\n', lines);
        }

        lines.Add(row["aidRunningPercent"] is double running
            ? $"AID active: {ReportFacts.Number(active)}%. AID running: {ReportFacts.Number(running)}%."
            : $"AID active: {ReportFacts.Number(active)}%.");
        if (row[CoverageField] is double covered)
            lines.Add($"Measured over {ReportFacts.Number(covered)}% of the range, the time on an AID pump with records.");
        return string.Join('\n', lines);
    }
}
