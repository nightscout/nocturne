using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Services;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FluidIntakeParameters : ReportDatasetParameters
{
    public const string Name = "fluid_intake";
}

/// <summary>
/// The fluid a person drank, added up in each slot of the timeline, and the mean a day as a figure. Read through the
/// request's own service, so RLS decides what a reader sees: <c>fluid_intakes</c> is shared under <c>food.read</c>
/// and clamped like every time series.
/// </summary>
internal sealed class FluidIntakeDataset : ReportDataset<FluidIntakeParameters>
{
    private const int Budget = 1500;

    /// <summary>The finest slot: a drink is one record at one time.</summary>
    private const int MinimumMinutes = 15;

    private static readonly int[] SlotMinutes = [15, 30, 60, 120, 180, 360, 720, 1440];

    public override string Label => "Fluid intake";

    public override string Description => "The fluid recorded in each slot, in milliliters.";

    public override string RequiredScope => Scope.FoodRead;

    private static readonly IReadOnlyList<ReportField> SlotFields =
    [
        new("time", "Time", ReportFieldKind.Time, null, "Start of the slot, Unix milliseconds."),
        new("fluid", "Fluid", ReportFieldKind.Number, "mL", "The fluid recorded in the slot.", Color: ChartColor.Chart5, Aggregate: ReportAggregate.Sum),
    ];

    /// <summary>The coverage of <see cref="PerDayField"/>: a day with no fluid record is not in its mean.</summary>
    internal const string CoverageField = "fluidDaysPercent";

    internal const string PerDayField = "fluidPerDay";

    private static readonly IReadOnlyList<ReportField> TileFields =
    [
        new(PerDayField, "Fluid per day", ReportFieldKind.Number, "mL",
            "The mean of the fluid recorded on each local day of the range that has a fluid record.", Color: ChartColor.Chart5)
            { FlagFact = new ReportFlagFact(ReportFlagFactKind.Period, ReportRangeFamily.None, CoverageField) },
        new(CoverageField, "Days with fluid", ReportFieldKind.Percent, "%", "The local days with a fluid record, as a percent of the range's length in days, at most 100.")
            { FlagFact = ReportFlagFact.Period },
    ];

    public override IReadOnlyList<ReportField> Fields { get; } = [.. SlotFields, .. TileFields];

    public override IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) =>
        kind == ReportPanelKind.StatTiles ? TileFields : SlotFields;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Bars, ReportMark.Line];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Bars or ReportMark.Line ? new ReportLayerBindings { X = "time", Y = ["fluid"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(7);

    public override int PointBudget => Budget;

    public override string? ReadVariant(ReportReadShape shape) => shape.Whole ? "whole" : null;

    public override bool FoldsWhole => true;

    public override async Task<ReportDatasetOutput> RunAsync(FluidIntakeParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var records = await FluidRecords.ReadAsync(request, cancellationToken);
        if (request.Kind == ReportPanelKind.StatTiles)
            return await TilesAsync(records, request, cancellationToken);

        var needed = request.Whole ? MinimumMinutes : GlucoseSeriesDataset.IntervalFor(request.From, request.To, MinimumMinutes, Budget);
        var interval = SlotMinutes.First(m => m >= needed || m == SlotMinutes[^1]);
        var slots = HeartRateDataset.Slots(
            records.Select(r => (ReportTime.Mills(r.Timestamp), (double)r.VolumeMl)),
            request.From.ToUnixTimeMilliseconds(), interval);
        var rows = slots.Select(s => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
        {
            ["time"] = s.Start,
            ["fluid"] = ScaledRounding.Round(s.Values.Sum(), 0),
        }).ToList();

        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(records.Count, "fluid record")}.";
        if (records.Count == 0)
            return new ReportDatasetOutput { Rows = [], Summary = "No fluid in this period.", Sentence = "No fluid in this period.", Context = context };

        var total = records.Sum(r => r.VolumeMl);
        var sentence = $"Fluid: {total.ToString("N0", CultureInfo.InvariantCulture)} mL in the period.";
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = sentence,
            Facts = [new ReportFact("Total", total.ToString("0", CultureInfo.InvariantCulture), "mL", null, ["fluid"])],
            Sentence = sentence,
            SentenceAbout = ["fluid"],
            Context = context,
            Resolution = new ReportResolution(MinimumMinutes, interval, records.Count, rows.Count, interval > MinimumMinutes),
        };
    }

    /// <summary>The fluid per day over the local days that have a fluid record, and the share of the range's days that do.</summary>
    private static async Task<ReportDatasetOutput> TilesAsync(IReadOnlyList<FluidIntake> records, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var placed = await HealthDays.ZoneAsync(request, cancellationToken);
        var zone = placed ?? TimeZoneInfo.Utc;
        var days = HealthDays.Of(request);
        var byDay = records.GroupBy(r => LocalSlotBinning.LocalDay(ReportTime.Mills(r.Timestamp), zone)).ToList();
        double? perDay = byDay.Count == 0 ? null : ScaledRounding.Round(byDay.Sum(d => (double)d.Sum(r => r.VolumeMl)) / byDay.Count, 0);
        double? covered = byDay.Count == 0 ? null : HealthDays.Percent(byDay.Count, days);
        var row = new Dictionary<string, object?> { [PerDayField] = perDay, [CoverageField] = covered };

        var window = ReportFacts.Window(request.From, request.To, request.Clock);
        var sentence = perDay is { } mean
            ? $"Fluid: {mean.ToString("N0", CultureInfo.InvariantCulture)} mL a day, over {ReportFacts.Plural(byDay.Count, "day")} with fluid in {ReportFacts.Number(days)}."
            : "No fluid in this period.";
        return new ReportDatasetOutput
        {
            Rows = [row],
            Summary = $"Fluid from {window}.\n{sentence}" + (placed is null ? $"\n{HealthDays.UtcDaysLine}" : ""),
            Facts = perDay is { } value
                ? [new ReportFact("Fluid per day", value.ToString("0", CultureInfo.InvariantCulture), "mL", $"{byDay.Count} days with fluid in {ReportFacts.Number(days)}", [PerDayField])]
                : [],
            Sentence = sentence,
            Context = $"{window}. {ReportFacts.Plural(records.Count, "fluid record")}.",
        };
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FluidDaysParameters : ReportDatasetParameters
{
    public const string Name = "fluid_days";
}

/// <summary>The fluid a person drank on each local day of the range that has a fluid record.</summary>
internal sealed class FluidDaysDataset : ReportDataset<FluidDaysParameters>
{
    private const int MaxDays = 1000;

    public override string Label => "Fluid each day";

    public override string Description => "The fluid recorded on each local day, in milliliters.";

    public override string RequiredScope => Scope.FoodRead;

    public override IReadOnlyList<ReportField> Fields { get; } =
    [
        new("day", "Day", ReportFieldKind.Day, null, "The local day: its midnight, Unix milliseconds."),
        new("fluid", "Fluid", ReportFieldKind.Number, "mL", "The fluid recorded on the day.", Color: ChartColor.Chart5, Aggregate: ReportAggregate.Sum),
        new("drinks", "Records", ReportFieldKind.Number, null, "How many fluid records the day has.", Aggregate: ReportAggregate.Sum),
    ];

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.Table];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Bars, ReportMark.Line, ReportMark.Points];

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) =>
        mark is ReportMark.Bars or ReportMark.Line or ReportMark.Points ? new ReportLayerBindings { X = "day", Y = ["fluid"] } : null;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(30);

    public override int PointBudget => MaxDays;

    public override async Task<ReportDatasetOutput> RunAsync(FluidDaysParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var records = await FluidRecords.ReadAsync(request, cancellationToken);
        var context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(records.Count, "fluid record")}.";
        if (records.Count == 0)
            return SignalRows.Empty("No fluid in this period.", context);

        var zone = await SignalRows.ZoneAsync(request, cancellationToken);
        var days = records.GroupBy(r => SignalRows.DayOf(ReportTime.Mills(r.Timestamp), zone))
            .OrderBy(d => d.Key)
            .Select(d => (Day: d.Key, Fluid: (double)d.Sum(r => r.VolumeMl), Drinks: d.Count()))
            .ToList();
        var rows = days.Select(d => SignalRows.Row(("day", d.Day), ("fluid", ScaledRounding.Round(d.Fluid, 0)), ("drinks", d.Drinks))).ToList();
        var (sentence, about, others) = SignalRows.Sentences([("fluid", "Fluid each day", days.Select(d => d.Fluid).ToList(), "mL", "N0")]);
        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = sentence!,
            Sentence = sentence,
            SentenceAbout = about,
            OtherSentences = others,
            Context = context,
        };
    }
}

/// <summary>The fluid records a report reads, logged once per read.</summary>
internal static class FluidRecords
{
    public static async Task<IReadOnlyList<FluidIntake>> ReadAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var records = (await request.Services.GetRequiredService<IFluidIntakeService>().GetFluidIntakesByDateRangeAsync(
                request.From.UtcDateTime, request.To.UtcDateTime, cancellationToken: cancellationToken))
            .Where(r => r.VolumeMl > 0).ToList();
        if (records.Count > 0)
            request.ReadLog.Record(ReportReadCategory.FluidIntake, records.Count);
        return records;
    }
}
