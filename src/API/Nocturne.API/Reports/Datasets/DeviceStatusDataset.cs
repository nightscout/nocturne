using System.Globalization;
using System.Text.Json.Serialization;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Reports.Datasets;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DeviceStatusParameters : ReportDatasetParameters
{
    public const string Name = "device_status";
}

/// <summary>
/// The device status the v4 device-status endpoints serve: pump snapshots
/// (<c>GET /api/v4/device-status/pump</c>, <see cref="IPumpSnapshotRepository"/>) and uploader
/// snapshots (<c>GET /api/v4/device-status/uploader</c>, <see cref="IUploaderSnapshotRepository"/>),
/// both behind devices.read, and for the tiles the sensor age (<c>GET /api/v4/deviceage/sensor</c>).
/// </summary>
internal sealed class DeviceStatusDataset : ReportDataset<DeviceStatusParameters>, ILiveFactDataset
{
    public const int Budget = 2000;

    /// <summary>The most snapshots of each kind read for a panel.</summary>
    internal const int RecordLimit = 50_000;

    public override string Label => "Device status";

    public override string Description => "The pump reservoir and the batteries over time, and the sensor age.";

    public override string RequiredScope => Scope.DevicesRead;

    private static readonly IReadOnlyList<ReportField> SeriesFields =
    [
        new("time", "Time", ReportFieldKind.Time, null, "When the device reported, Unix milliseconds."),
        new("reservoir", "Reservoir", ReportFieldKind.Number, "U", "Insulin left in the pump's reservoir.", Color: ChartColor.InsulinBolus, Step: true,
            Aggregate: ReportAggregate.Last),
        new("pumpBattery", "Pump battery", ReportFieldKind.Percent, "%", "The pump's battery.", Step: true, Aggregate: ReportAggregate.Last),
        new("uploaderBattery", "Uploader battery", ReportFieldKind.Percent, "%", "The uploader's (phone's) battery.", Step: true,
            Aggregate: ReportAggregate.Last),
    ];

    private static readonly IReadOnlyList<ReportField> TileFields =
    [
        new("reservoir", "Reservoir", ReportFieldKind.Number, "U", "The latest reservoir in the range.") { FlagFact = ReportFlagFact.Live },
        new("pumpBattery", "Pump battery", ReportFieldKind.Percent, "%", "The latest pump battery in the range.") { FlagFact = ReportFlagFact.Live },
        new("uploaderBattery", "Uploader battery", ReportFieldKind.Percent, "%", "The latest uploader battery in the range.")
            { FlagFact = ReportFlagFact.Live },
        new("sensorAgeHours", "Sensor age now", ReportFieldKind.Number, "h", "Hours since the latest sensor start or change, now.")
            { FlagFact = ReportFlagFact.Live },
    ];

    public override IReadOnlyList<ReportField> Fields { get; } = [.. SeriesFields, TileFields[^1]];

    public override IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) =>
        kind == ReportPanelKind.StatTiles ? TileFields : SeriesFields;

    public override ReportLayerBindings? DefaultBindings(ReportMark mark) => mark is ReportMark.Line or ReportMark.Points
        ? new ReportLayerBindings { X = "time", Y = ["pumpBattery", "uploaderBattery"] }
        : null;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles];

    public override IReadOnlyList<ReportMark> Marks { get; } = [ReportMark.Line, ReportMark.Points];

    public override TimeSpan DefaultRange => TimeSpan.FromHours(24);

    public override TimeSpan MaxRange => TimeSpan.FromDays(30);

    public override int PointBudget => Budget;

    public override string? ReadVariant(ReportReadShape shape) => shape.Whole ? "whole" : null;

    public override bool FoldsWhole => true;

    public override async Task<ReportDatasetOutput> RunAsync(DeviceStatusParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var services = request.Services;
        var from = request.From.UtcDateTime;
        var to = request.To.UtcDateTime;
        var pump = (await services.GetRequiredService<IPumpSnapshotRepository>()
            .GetAsync(from, to, null, null, RecordLimit, 0, descending: false, cancellationToken)).OrderBy(p => p.Mills).ToList();
        var uploader = (await services.GetRequiredService<IUploaderSnapshotRepository>()
            .GetAsync(from, to, null, null, RecordLimit, 0, descending: false, cancellationToken)).OrderBy(u => u.Mills).ToList();
        if (pump.Count + uploader.Count > 0)
            request.ReadLog.Record(ReportReadCategory.DeviceStatus, pump.Count + uploader.Count);

        // The newest status where it has a level or an earlier one stands for it, as PumpRowOf judges it.
        var latestPump = LastPumpLevels.Among(pump, pump.LastOrDefault());
        if (latestPump is { Reservoir: null, BatteryPercent: null })
            latestPump = LastPumpLevels.Among(pump, pump.LastOrDefault(p => p.Reservoir is not null || p.BatteryPercent is not null));
        var latestUploader = uploader.LastOrDefault(u => u.Battery is not null);
        DeviceAgeInfo? sensor = null;
        if (request.Kind == ReportPanelKind.StatTiles)
        {
            var age = await services.GetRequiredService<IDeviceAgeService>().GetSensorAgeAsync(new DeviceAgePreferences(), null, cancellationToken);
            var latest = age.Min == "Sensor Change" ? age.SensorChange : age.SensorStart;
            sensor = latest.Found ? latest : null;
            request.ReadLog.Record(ReportReadCategory.DeviceEvents, sensor is null ? 0 : 1);
        }

        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows;
        int sourceRows, interval;
        if (request.Kind == ReportPanelKind.StatTiles)
        {
            rows =
            [
                new Dictionary<string, object?>(PumpTiles(latestPump, from))
                {
                    ["uploaderBattery"] = latestUploader?.Battery,
                    ["sensorAgeHours"] = sensor?.Age,
                },
            ];
            sourceRows = pump.Count + uploader.Count;
            interval = 0;
        }
        else
        {
            interval = request.Whole ? 1 : GlucoseSeriesDataset.IntervalFor(request.From, request.To, 1, Budget / 2);
            var fromMills = request.From.ToUnixTimeMilliseconds();
            var pumpRows = Thin(pump.Where(p => p.Reservoir is not null || p.BatteryPercent is not null).ToList(), p => p.Mills, fromMills, interval)
                .Select(p => (p.Mills, Row: (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["time"] = p.Mills,
                    ["reservoir"] = p.Reservoir is { } r ? ScaledRounding.Round(r, 1) : null,
                    ["pumpBattery"] = p.BatteryPercent,
                    ["uploaderBattery"] = null,
                }));
            var uploaderRows = Thin(uploader.Where(u => u.Battery is not null).ToList(), u => u.Mills, fromMills, interval)
                .Select(u => (u.Mills, Row: (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["time"] = u.Mills,
                    ["reservoir"] = null,
                    ["pumpBattery"] = null,
                    ["uploaderBattery"] = u.Battery,
                }));
            rows = [.. pumpRows.Concat(uploaderRows).OrderBy(r => r.Mills).Select(r => r.Row)];
            sourceRows = pump.Count + uploader.Count;
        }

        return new ReportDatasetOutput
        {
            Rows = rows,
            Summary = Summarise(pump, uploader, sensor, request.From, request.To,
                sensorAsked: request.Kind == ReportPanelKind.StatTiles, clamped: request.HistoryClamped, clock: request.Clock),
            Facts = FactsOf(pump, uploader, sensor),
            Sentence = pump.Count + uploader.Count == 0
                ? "No pump or uploader reports in this period."
                : "The latest report of each, and the lowest in the period as its note.",
            Context = $"{ReportFacts.Window(request.From, request.To, request.Clock)}. {ReportFacts.Plural(pump.Count + uploader.Count, "report")}.",
            Resolution = new ReportResolution(1, interval, sourceRows, rows.Count, rows.Count < sourceRows),
        };
    }

    /// <summary>The stat tiles' fields a pump snapshot holds.</summary>
    internal static readonly IReadOnlySet<string> PumpFields = new HashSet<string>(StringComparer.Ordinal) { "reservoir", "pumpBattery" };

    /// <summary>
    /// The stat tiles' <see cref="PumpFields"/> for a range from <paramref name="from"/> to <paramref name="now"/>, from
    /// the newest pump snapshot read with no range, or null when that snapshot cannot say what the tiles hold: it is
    /// dated after <paramref name="now"/>, or it holds neither figure, so an older one in the range may. The People
    /// overview reads that snapshot for each person, so it judges these facts on its own read.
    /// </summary>
    internal static Dictionary<string, object?>? PumpRowOf(LastPumpLevels? levels, DateTimeOffset from, DateTimeOffset now, ReportReadLog readLog)
    {
        if (levels is null || levels.Newest.Timestamp < from.UtcDateTime)
            return PumpTiles(null, from.UtcDateTime);
        if (levels.Newest.Timestamp > now.UtcDateTime || (levels.Reservoir is null && levels.BatteryPercent is null))
            return null;

        readLog.Record(ReportReadCategory.DeviceStatus, 1);
        return PumpTiles(levels, from.UtcDateTime);
    }

    public bool JudgedOnLiveReads(ReportField fact) => PumpFields.Contains(fact.Name);

    public Dictionary<string, object?>? LiveRowOf(
        FlagLiveReads live, IReadOnlyList<ReportField> facts, DateTimeOffset from, DateTimeOffset now, ReportReadLog readLog) =>
        PumpRowOf(live.Pump, from, now, readLog);

    private static Dictionary<string, object?> PumpTiles(LastPumpLevels? latest, DateTime from) => new()
    {
        ["reservoir"] = latest?.Reservoir is { } r && latest.ReservoirFrom.Timestamp >= from ? ScaledRounding.Round(r, 1) : null,
        ["pumpBattery"] = latest?.BatteryFrom.Timestamp >= from ? latest.BatteryPercent : null,
    };

    /// <summary>The first snapshot in each slot of <paramref name="intervalMinutes"/>: real reports, none averaged.</summary>
    internal static IEnumerable<T> Thin<T>(IReadOnlyList<T> snapshots, Func<T, long> mills, long fromMills, int intervalMinutes)
    {
        var slot = intervalMinutes * 60_000L;
        return snapshots.GroupBy(s => Math.Max(0, mills(s) - fromMills) / slot).Select(g => g.First());
    }

    /// <summary>The latest reservoir and batteries, each with its lowest as the note, and the sensor age where read.</summary>
    internal static IReadOnlyList<ReportFact> FactsOf(IReadOnlyList<PumpSnapshot> pump, IReadOnlyList<UploaderSnapshot> uploader, DeviceAgeInfo? sensor)
    {
        var facts = new List<ReportFact>();
        var reservoir = pump.Where(p => p.Reservoir is not null).ToList();
        if (reservoir.Count > 0)
            facts.Add(ReportFacts.Figure("Reservoir", reservoir[^1].Reservoir!.Value, "U",
                note: $"lowest {new ReportNumber(reservoir.Min(p => p.Reservoir!.Value))} U").Of("reservoir"));
        var pumpBattery = pump.Where(p => p.BatteryPercent is not null).ToList();
        if (pumpBattery.Count > 0)
            facts.Add(ReportFacts.Figure("Pump battery", pumpBattery[^1].BatteryPercent!.Value, "%", "0",
                $"lowest {new ReportNumber(pumpBattery.Min(p => p.BatteryPercent!.Value), "0", Percent: true)}").Of("pumpBattery"));
        var uploaderBattery = uploader.Where(u => u.Battery is not null).ToList();
        if (uploaderBattery.Count > 0)
            facts.Add(ReportFacts.Figure("Uploader battery", uploaderBattery[^1].Battery!.Value, "%", "0",
                $"lowest {new ReportNumber(uploaderBattery.Min(u => u.Battery!.Value), "0", Percent: true)}").Of("uploaderBattery"));
        if (sensor is not null)
            facts.Add(new ReportFact("Sensor age", $"{sensor.Days}d {sensor.Hours}h", null, ReportText.Words("now"), ["sensorAgeHours"]));
        return facts;
    }

    internal static string Summarise(
        IReadOnlyList<PumpSnapshot> pump,
        IReadOnlyList<UploaderSnapshot> uploader,
        DeviceAgeInfo? sensor,
        DateTimeOffset from,
        DateTimeOffset to,
        bool sensorAsked = false,
        bool clamped = false,
        ReportClock? clock = null)
    {
        string At(long mills) => (clock ?? ReportClock.Utc).DateTime(DateTimeOffset.FromUnixTimeMilliseconds(mills));
        static string N(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"Device status from {ReportFacts.Window(from, to, clock)}."),
        };

        var reservoir = pump.Where(p => p.Reservoir is not null).ToList();
        lines.Add(reservoir.Count == 0
            ? "Reservoir: no reports in this period."
            : $"Reservoir: {N(reservoir[^1].Reservoir!.Value)} U at {At(reservoir[^1].Mills)}, lowest {N(reservoir.Min(p => p.Reservoir!.Value))} U.");
        var pumpBattery = pump.Where(p => p.BatteryPercent is not null).ToList();
        lines.Add(pumpBattery.Count == 0
            ? "Pump battery: no reports in this period."
            : $"Pump battery: {pumpBattery[^1].BatteryPercent}% at {At(pumpBattery[^1].Mills)}, lowest {pumpBattery.Min(p => p.BatteryPercent)}%.");
        var uploaderBattery = uploader.Where(u => u.Battery is not null).ToList();
        lines.Add(uploaderBattery.Count == 0
            ? "Uploader battery: no reports in this period."
            : $"Uploader battery: {uploaderBattery[^1].Battery}% at {At(uploaderBattery[^1].Mills)}, lowest {uploaderBattery.Min(u => u.Battery)}%.");
        if (sensor is not null)
            lines.Add($"Sensor age now: {sensor.Days} days {sensor.Hours} hours.");
        else if (sensorAsked)
            lines.Add(clamped
                ? "Sensor age now: not shown. This token reads only the last 24 hours, and the latest sensor start can be older."
                : "Sensor age now: no sensor start or change found.");
        return string.Join('\n', lines);
    }
}
