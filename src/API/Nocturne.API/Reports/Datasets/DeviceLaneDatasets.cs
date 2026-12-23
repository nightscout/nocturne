using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using static Nocturne.API.Reports.Datasets.LaneDataset;
using static Nocturne.API.Reports.ReportTime;

namespace Nocturne.API.Reports.Datasets;

/// <summary>A lane of device events the <c>device_events</c> dataset reads.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReportDeviceEventGroup>))]
internal enum ReportDeviceEventGroup
{
    [Description("Sensor starts, changes and stops")]
    [EnumMember(Value = "sensor"), JsonStringEnumMemberName("sensor")]
    Sensor,

    [Description("Site, cannula, pod, reservoir and insulin changes, and priming")]
    [EnumMember(Value = "site"), JsonStringEnumMemberName("site")]
    Site,

    [Description("Pump suspends and resumes, battery changes, and pump clock and limit changes")]
    [EnumMember(Value = "pump"), JsonStringEnumMemberName("pump")]
    Pump,
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DeviceEventsParameters : ReportDatasetParameters
{
    public const string Name = "device_events";

    [Description("The lanes to read: sensor, site, pump. Optional; every lane when missing.")]
    [DisplayName("Lanes")]
    [Length(1, 3)]
    public IReadOnlyList<ReportDeviceEventGroup>? Groups { get; init; }
}

/// <summary>
/// Each device event the dashboard chart marks (<see cref="ChartDataService.BuildDeviceEventMarkers"/>), as a tick in
/// one of three lanes, read through the request's own repository: <c>device_events</c> is shared under
/// <c>devices.read</c> and clamped like every time series. A profile switch is not here: the profiles lane draws it.
/// </summary>
internal sealed class DeviceEventsDataset : LaneDataset<DeviceEventsParameters>
{
    public override string Label => "Device events";

    public override string Description => "Sensor changes, site and insulin changes, and pump events, each at the time it happened.";

    public override string RequiredScope => Scope.DevicesRead;

    protected override string LaneWords => "Sensor, Site and insulin, or Pump: the lane the event is drawn in.";

    protected override string LabelWords => "The event: Site change, Sensor start, Pump suspend. An event Nocturne found from a gap in the data, or estimated from a reservoir or battery level, says so.";

    protected override string Noun => "event";

    protected override string ReadName => ReportReadCategory.DeviceEvents;

    protected override bool Instants => true;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(30);

    public override IEnumerable<(string Field, string Message)> Validate(DeviceEventsParameters parameters)
    {
        if (parameters.Groups is { } groups && groups.Distinct().Count() != groups.Count)
            yield return ("groups", "A lane is named twice.");
    }

    protected override async Task<LaneRead> ReadAsync(
        DeviceEventsParameters parameters, ReportDatasetRequest request, long from, long to, int limit, CancellationToken cancellationToken)
    {
        var asked = parameters.Groups is { Count: > 0 } groups
            ? groups.ToHashSet()
            : Enum.GetValues<ReportDeviceEventGroup>().ToHashSet();
        var types = Enum.GetValues<DeviceEventType>().Where(t => GroupOf(t) is { } g && asked.Contains(g)).ToList();
        var events = await request.Services.GetRequiredService<IDeviceEventRepository>().GetOfTypesAsync(
            Utc(from), Utc(to), types, limit, cancellationToken);
        return new([.. events.Select(e => new Span(GroupWords(GroupOf(e.EventType)!.Value),
            e.IsInferred ? $"{Words(e.EventType)} ({InferredWords(e.EventType)})" : Words(e.EventType), e.Mills, e.Mills, ChartColorMapper.FromDeviceEvent(e.EventType)))]);
    }

    /// <summary>What an inferred event of the type was found from.</summary>
    internal static string InferredWords(DeviceEventType type) => type switch
    {
        DeviceEventType.ReservoirChange => "estimated from the reservoir level, at an approximate time",
        DeviceEventType.PumpBatteryChange => "estimated from the battery level, at an approximate time",
        _ => "found from a gap",
    };

    /// <summary>The lane an event is drawn in, or null for one no lane draws.</summary>
    internal static ReportDeviceEventGroup? GroupOf(DeviceEventType type) => DeviceRenewals.KindOf(type) switch
    {
        LegacyConsumableKind.Sensor => ReportDeviceEventGroup.Sensor,
        LegacyConsumableKind.Site or LegacyConsumableKind.Reservoir => ReportDeviceEventGroup.Site,
        LegacyConsumableKind.PumpBattery => ReportDeviceEventGroup.Pump,
        _ => type switch
        {
            DeviceEventType.SensorStop or DeviceEventType.TransmitterSensorInsert => ReportDeviceEventGroup.Sensor,
            DeviceEventType.PodDeactivated or DeviceEventType.Rewind or DeviceEventType.Priming
                or DeviceEventType.TubePriming or DeviceEventType.NeedlePriming => ReportDeviceEventGroup.Site,
            DeviceEventType.PumpSuspend or DeviceEventType.PumpResume or DeviceEventType.DateChanged
                or DeviceEventType.TimeChanged or DeviceEventType.BolusMaxChanged
                or DeviceEventType.BasalMaxChanged => ReportDeviceEventGroup.Pump,
            _ => null,
        },
    };

    internal static string GroupWords(ReportDeviceEventGroup group) => group switch
    {
        ReportDeviceEventGroup.Sensor => "Sensor",
        ReportDeviceEventGroup.Site => "Site and insulin",
        ReportDeviceEventGroup.Pump => "Pump",
        _ => throw new ArgumentOutOfRangeException(nameof(group), group, null),
    };

    internal static string Words(DeviceEventType type) => type switch
    {
        DeviceEventType.SensorStart => "Sensor start",
        DeviceEventType.SensorChange => "Sensor change",
        DeviceEventType.SensorStop => "Sensor stop",
        DeviceEventType.TransmitterSensorInsert => "Transmitter and sensor insert",
        DeviceEventType.SiteChange => "Site change",
        DeviceEventType.CannulaChange => "Cannula change",
        DeviceEventType.PodChange => "Pod change",
        DeviceEventType.PodActivated => "Pod start",
        DeviceEventType.PodDeactivated => "Pod stop",
        DeviceEventType.InsulinChange => "Insulin change",
        DeviceEventType.ReservoirChange => "Reservoir change",
        DeviceEventType.Rewind => "Rewind",
        DeviceEventType.Priming => "Priming",
        DeviceEventType.TubePriming => "Tube priming",
        DeviceEventType.NeedlePriming => "Needle priming",
        DeviceEventType.PumpBatteryChange => "Pump battery change",
        DeviceEventType.PumpSuspend => "Pump suspend",
        DeviceEventType.PumpResume => "Pump resume",
        DeviceEventType.DateChanged => "Pump date change",
        DeviceEventType.TimeChanged => "Pump time change",
        DeviceEventType.BolusMaxChanged => "Maximum bolus change",
        DeviceEventType.BasalMaxChanged => "Maximum basal change",
        DeviceEventType.ProfileSwitch => "Profile switch",
        DeviceEventType.Unknown => "Unknown device event",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SystemEventsParameters : ReportDatasetParameters
{
    public const string Name = "system_events";
}

/// <summary>
/// Each alarm, hazard, warning and notice a device reported, as the dashboard chart marks them
/// (<see cref="ChartDataService.MapSystemEvents"/>), in a lane per device. Read through the request's own
/// repository, so RLS decides what a reader sees: <c>system_events</c> is hidden from shares and clamped for a
/// member (<see cref="ShareDataCategories.HiddenRecencyColumns"/>); the chart serves it under <c>devices.read</c>.
/// </summary>
internal sealed class SystemEventsDataset : LaneDataset<SystemEventsParameters>
{
    public override string Label => "Device alarms";

    public override string Description => "Each alarm, hazard, warning and notice a pump, CGM or uploader reported.";

    public override string RequiredScope => Scope.DevicesRead;

    protected override string LaneWords => "Pump, CGM or Connection: the lane the alarm is drawn in.";

    protected override string LabelWords => "Alarm, Hazard, Warning or Notice, and what the device said.";

    protected override string Noun => "alarm";

    protected override string ReadName => ReportReadCategory.SystemEvents;

    protected override bool Instants => true;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(14);

    /// <summary>The most events a stat-tiles run reads; a period with more gives no rate, as its last days were not read.</summary>
    internal const int MaxTileEvents = 20_000;

    private static readonly IReadOnlyList<ReportField> TileFields =
    [
        new("alarmsPerDay", "Alarms per day", ReportFieldKind.Number, null,
            "The alarms and hazards the devices reported, per day of the range. None when no device reported an event of any kind in it.",
            Color: ChartColor.SystemEventAlarm) { FlagFact = ReportFlagFact.Period },
        new("warningsPerDay", "Warnings per day", ReportFieldKind.Number, null,
            "The warnings the devices reported, per day of the range. None when no device reported an event of any kind in it.",
            Color: ChartColor.SystemEventWarning) { FlagFact = ReportFlagFact.Period },
    ];

    public override IReadOnlyList<ReportField> Fields => _fields ??= [.. base.Fields, .. TileFields];

    private IReadOnlyList<ReportField>? _fields;

    public override IReadOnlyList<ReportField> FieldsFor(ReportPanelKind kind) =>
        kind == ReportPanelKind.StatTiles ? TileFields : base.Fields;

    public override IReadOnlyList<ReportPanelKind> PanelKinds { get; } = [ReportPanelKind.StatTiles, ReportPanelKind.Table];

    public override Task<ReportDatasetOutput> RunAsync(SystemEventsParameters parameters, ReportDatasetRequest request, CancellationToken cancellationToken) =>
        request.Kind == ReportPanelKind.StatTiles ? TilesAsync(request, cancellationToken) : base.RunAsync(parameters, request, cancellationToken);

    /// <summary>
    /// The alarms and the warnings the devices reported, each per day of the range. A period with no event of any kind
    /// gives neither, as nothing in it shows a device reports its alarms; a read past <see cref="MaxTileEvents"/> gives
    /// neither, as its last days were not read.
    /// </summary>
    private static async Task<ReportDatasetOutput> TilesAsync(ReportDatasetRequest request, CancellationToken cancellationToken)
    {
        var events = await request.Services.GetRequiredService<ISystemEventRepository>().GetInRangeAsync(
            request.From.ToUnixTimeMilliseconds(), request.To.ToUnixTimeMilliseconds(), MaxTileEvents + 1, cancellationToken);
        if (events.Count > 0)
            request.ReadLog.Record(ReportReadCategory.SystemEvents, events.Count);
        var cut = events.Count > MaxTileEvents;
        var days = (request.To - request.From).TotalDays;
        var alarms = events.Count(e => e.EventType is SystemEventType.Alarm or SystemEventType.Hazard);
        var warnings = events.Count(e => e.EventType == SystemEventType.Warning);
        double? PerDay(int count) => cut || events.Count == 0 || days <= 0 ? null : ScaledRounding.Round(count / days, 1);
        var (alarmRate, warningRate) = (PerDay(alarms), PerDay(warnings));

        var window = ReportFacts.Window(request.From, request.To, request.Clock);
        var sentence = cut
            ? $"Alarms per day are not shown: the period has more than {MaxTileEvents.ToString("N0", CultureInfo.InvariantCulture)} device events."
            : alarmRate is { } rate
                ? $"Device alarms: {ReportFacts.Number(rate)} a day, {ReportFacts.Plural(alarms, "alarm")} and {ReportFacts.Plural(warnings, "warning")} in {ReportFacts.Number(days)} days."
                : "No device reported an event in this period.";
        return new ReportDatasetOutput
        {
            Rows = [new Dictionary<string, object?> { ["alarmsPerDay"] = alarmRate, ["warningsPerDay"] = warningRate }],
            Summary = $"Device alarms from {window}.\n{sentence}",
            Facts = alarmRate is { } a && warningRate is { } w
                ?
                [
                    new ReportFact("Alarms per day", ReportFacts.Number(a), null, $"{ReportFacts.Plural(alarms, "alarm")} in {ReportFacts.Number(days)} days", ["alarmsPerDay"]),
                    new ReportFact("Warnings per day", ReportFacts.Number(w), null, $"{ReportFacts.Plural(warnings, "warning")} in {ReportFacts.Number(days)} days", ["warningsPerDay"]),
                ]
                : [],
            Sentence = sentence,
            Context = $"{window}. {ReportFacts.Plural(events.Count, "device event")}.",
        };
    }

    protected override async Task<LaneRead> ReadAsync(
        SystemEventsParameters parameters, ReportDatasetRequest request, long from, long to, int limit, CancellationToken cancellationToken)
    {
        var events = await request.Services.GetRequiredService<ISystemEventRepository>().GetInRangeAsync(from, to, limit, cancellationToken);
        return new([.. events.Select(e => new Span(CategoryWords(e.Category), LabelOf(e), e.Mills, e.Mills, ChartColorMapper.FromSystemEvent(e.EventType)))]);
    }

    internal static string LabelOf(SystemEvent e)
    {
        var what = !string.IsNullOrWhiteSpace(e.Description) ? e.Description.Trim() : e.Code;
        var type = e.EventType switch
        {
            SystemEventType.Alarm => "Alarm",
            SystemEventType.Hazard => "Hazard",
            SystemEventType.Warning => "Warning",
            _ => "Notice",
        };
        return string.IsNullOrWhiteSpace(what) ? type : $"{type}: {TreatmentsDataset.Cut(what)}";
    }

    internal static string CategoryWords(SystemEventCategory category) => category switch
    {
        SystemEventCategory.Pump => "Pump",
        SystemEventCategory.Cgm => "CGM",
        SystemEventCategory.Connectivity => "Connection",
        _ => category.ToString(),
    };
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record TrackersParameters : ReportDatasetParameters
{
    public const string Name = "trackers";
}

/// <summary>
/// Each tracker instance (a sensor, site, reservoir or other consumable in use) from its start to its completion, in
/// a lane per category, named with how long it lasted. Trackers have no share category, and
/// <see cref="Authorization.TrackerReadAccess"/> admits an account holding <c>alerts.read</c>; every report run is
/// an account's (<c>CustomReportsController</c> refuses share and guest links), so the scope is what is left to
/// check. Read in the request's own context, so RLS decides what a reader sees: a clamped member sees an instance
/// still running, or completed in its window.
/// </summary>
internal sealed class TrackersDataset : LaneDataset<TrackersParameters>
{
    public override string Label => "Trackers";

    public override string Description => "Each tracked sensor, site, reservoir or other consumable, from its start to its end, and how long it lasted.";

    public override string RequiredScope => Scope.AlertsRead;

    protected override string LaneWords => "The tracker's category: Sensor, Cannula, Pod, Reservoir, Battery and others.";

    protected override string LabelWords => "The tracker's name and how many days it lasted, or has lasted so far.";

    protected override string Noun => "tracker";

    protected override string ReadName => ReportReadCategory.Trackers;

    public override TimeSpan DefaultRange => TimeSpan.FromDays(30);

    protected override async Task<LaneRead> ReadAsync(
        TrackersParameters parameters, ReportDatasetRequest request, long from, long to, int limit, CancellationToken cancellationToken)
    {
        var (start, end) = (Utc(from), Utc(to));
        var instances = (await request.Services.GetRequiredService<ITrackerRepository>()
                .GetRunsOverlappingAsync(start, end, limit, cancellationToken))
            .Select(i => new { i.StartedAt, i.CompletedAt, i.Definition.Name, i.Definition.Category });
        var now = (request.Now ?? request.To).ToUnixTimeMilliseconds();
        return new([.. instances.Select(i =>
        {
            var started = Mills(i.StartedAt);
            var ended = i.CompletedAt is { } c ? Mills(c) : (long?)null;
            var days = ((ended ?? now) - started) / 86_400_000.0;
            var label = ended is null
                ? $"{i.Name}, {ReportFacts.Number(days)} days so far"
                : $"{i.Name}, {ReportFacts.Number(days)} days";
            return new Span(CategoryWords(i.Category), label, started, ended ?? to, ChartColorMapper.FromTracker(i.Category));
        })]);
    }

    internal static string CategoryWords(TrackerCategory category) => category switch
    {
        TrackerCategory.Sensor => "Sensor",
        TrackerCategory.Cannula => "Cannula",
        TrackerCategory.Pod => "Pod",
        TrackerCategory.Reservoir => "Reservoir",
        TrackerCategory.Battery => "Battery",
        TrackerCategory.Consumable => "Consumable",
        TrackerCategory.Appointment => "Appointment",
        TrackerCategory.Reminder => "Reminder",
        _ => "Other",
    };
}
