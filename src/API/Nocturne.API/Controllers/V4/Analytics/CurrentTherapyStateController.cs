using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Services.Devices;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// The current therapy values for the dashboard: the active pump operational mode, the insulin
/// sensitivity as a percentage of the profile baseline, the latest pump reservoir and battery reading,
/// the CGM transmitter's battery and the sensor life left, and the glucose thresholds in force now.
/// </summary>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/current-therapy-state")]
[Authorize]
public class CurrentTherapyStateController : ControllerBase
{
    private readonly IStateSpanService _stateSpanService;
    private readonly ISensitivityResolver _sensitivityResolver;
    private readonly IPumpSnapshotRepository _pumpSnapshotRepository;
    private readonly ISensorStateReportRepository _sensorStateReports;
    private readonly ITargetRangeResolver _targetRangeResolver;
    private readonly InsulinDeliveryReader _insulinDelivery;

    public CurrentTherapyStateController(
        IStateSpanService stateSpanService,
        ISensitivityResolver sensitivityResolver,
        IPumpSnapshotRepository pumpSnapshotRepository,
        ISensorStateReportRepository sensorStateReports,
        ITargetRangeResolver targetRangeResolver,
        InsulinDeliveryReader insulinDelivery)
    {
        _stateSpanService = stateSpanService;
        _sensitivityResolver = sensitivityResolver;
        _pumpSnapshotRepository = pumpSnapshotRepository;
        _sensorStateReports = sensorStateReports;
        _targetRangeResolver = targetRangeResolver;
        _insulinDelivery = insulinDelivery;
    }

    /// <summary>
    /// Get the current pump mode, sensitivity adjustment, latest pump reservoir/battery reading, and
    /// latest CGM transmitter battery and sensor life left for the active tenant. The pump and sensor
    /// values are the last ones known, at any age: a client must show how old they are, or stop showing them as current.
    /// </summary>
    /// <remarks>
    /// Nothing here ends when the pump or its uploader stops reporting. `reservoirMills` and
    /// `pumpBatteryPercentMills` date those two levels, `pumpValuesMills` the voltages,
    /// `pumpLastReportedMills` dates the mode, and
    /// `transmitterBatteryMills` and `sensorLifeLeftMills` date the sensor values. None moves until there
    /// is new data. The server applies no age limit of its own.
    /// </remarks>
    [HttpGet]
    [RequireScope(Scope.GlucoseRead, Scope.DevicesRead, Scope.TherapyRead)]
    [ProducesResponseType(typeof(CurrentTherapyStateResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<CurrentTherapyStateResponse>> GetCurrentTherapyState(
        CancellationToken cancellationToken = default)
    {
        var grantedScopes = HttpContext.GetGrantedScopes();
        var readsDevices = CurrentTherapyStateReadScopeGuard.ReadsDevices(grantedScopes);
        var (pumpMode, pumpModeStart) = readsDevices
            ? await CurrentPumpModeAsync(cancellationToken)
            : (null, null);
        var sensitivityPercent = await _sensitivityResolver.GetCurrentSensitivityPercentAsync(cancellationToken);
        var levels = await LastPumpLevels.ReadAsync(_pumpSnapshotRepository, asOf: null, cancellationToken);
        var latestPump = levels?.Newest;
        var sensor = readsDevices ? await _sensorStateReports.GetLastReadingsAsync(cancellationToken) : null;
        var thresholds = await ChartThresholdsBuilder.BuildAsync(
            _targetRangeResolver,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            cancellationToken);
        return Ok(CurrentTherapyStateReadScopeGuard.Redact(
            new CurrentTherapyStateResponse
            {
                CurrentPumpMode = pumpMode,
                PumpModeStartMills = pumpModeStart,
                SensitivityPercent = sensitivityPercent,
                Reservoir = levels?.Reservoir,
                ReservoirMills = levels?.ReservoirMills,
                PumpBatteryPercent = levels?.BatteryPercent,
                PumpBatteryPercentMills = levels?.BatteryMills,
                PumpBatteryVoltage = latestPump?.BatteryVoltage,
                LinkBatteryVoltage = LinkBatteryVoltage(latestPump),
                PumpValuesMills = ValuesMills(levels),
                PumpLastReportedMills = await PumpLastReportedAsync(latestPump, pumpModeStart, cancellationToken),
                TransmitterBatteryPercent = sensor?.TransmitterBatteryPercent?.Value,
                TransmitterBatteryMills = sensor?.TransmitterBatteryPercent?.ArrivedAt.ToMills(),
                SensorLifeLeftMinutes = sensor?.SensorLifeLeftMinutes?.Value,
                SensorLifeLeftMills = sensor?.SensorLifeLeftMinutes?.ArrivedAt.ToMills(),
                Thresholds = thresholds,
            },
            grantedScopes));
    }

    /// <summary>
    /// The newest open pump-mode spans read to find the mode: the fold keeps about one open span per line,
    /// so this reaches the one under a suspension without reading every open span a store can hold.
    /// </summary>
    private const int OpenPumpModeSpansRead = 10;

    private async Task<(PumpModeState? Mode, long? StartMills)> CurrentPumpModeAsync(CancellationToken cancellationToken)
    {
        var open = await _stateSpanService.GetStateSpansAsync(
            StateSpanCategory.PumpMode, active: true, count: OpenPumpModeSpansRead, cancellationToken: cancellationToken);
        var latest = (await _insulinDelivery.InEffectAsync(
                open, DateTime.UtcNow, cancellationToken))
            .OrderByDescending(s => s.StartTimestamp)
            .ThenByDescending(s => s.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        return PumpModeLines.ModeOf(latest?.State) is { } mode ? (mode, latest!.StartMills) : (null, null);
    }

    /// <summary>The time of the oldest value shown, so that a client that dates all of them by it shows none as newer than it is.</summary>
    private static long? ValuesMills(LastPumpLevels? levels) =>
        levels is null
            ? null
            : new[] { ChartDataService.PumpContactMills(levels.Newest), levels.ReservoirMills, levels.BatteryMills }.Min();

    private async Task<long?> PumpLastReportedAsync(
        Nocturne.Core.Models.V4.PumpSnapshot? latest, long? modeStart, CancellationToken cancellationToken)
    {
        var reported = latest?.DataSource == DataSources.ManualEntry
            ? await _pumpSnapshotRepository.GetLatestFromPumpAsync(asOf: null, cancellationToken)
            : latest;
        long? contact = reported is null ? null : ChartDataService.PumpContactMills(reported);

        // A mode dated ahead of the clock says nothing about when the pump reported.
        return modeStart > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() || contact > modeStart
            ? contact
            : modeStart ?? contact;
    }

    /// <summary>
    /// The key AndroidAPS's Medtronic driver puts an OrangeLink's battery voltage under, in the
    /// pump status's <c>extended</c> block, which a pump snapshot keeps among its additional
    /// properties.
    /// </summary>
    internal const string LinkBatteryVoltageKey = "RileyLinkBatteryVoltage";

    private static double? LinkBatteryVoltage(Nocturne.Core.Models.V4.PumpSnapshot? snapshot) =>
        KeptField.Double(snapshot?.AdditionalProperties, LinkBatteryVoltageKey);
}

/// <summary>
/// Snapshot of "right now" therapy state.
/// </summary>
public class CurrentTherapyStateResponse
{
    /// <summary>
    /// The active pump operational mode, derived from the most recently started
    /// open-ended <see cref="StateSpanCategory.PumpMode"/> span, leaving out a suspension that has ended,
    /// at the pump's first later delivery or at the 24 h cap. Null when no pump-mode span is currently open.
    /// Any other mode has no such limit, so this can be the mode of a pump that stopped reporting long ago:
    /// show it with the age of <see cref="PumpLastReportedMills"/>.
    /// </summary>
    public PumpModeState? CurrentPumpMode { get; set; }

    /// <summary>
    /// When <see cref="CurrentPumpMode"/> started, in Unix milliseconds. Null when there is no mode.
    /// </summary>
    public long? PumpModeStartMills { get; set; }

    /// <summary>
    /// Current effective ISF as a percentage of the schedule baseline.
    /// 100 = at baseline. Below 100 = active CCP makes the pump more aggressive.
    /// Null when no CircadianPercentageProfile adjustment is active.
    /// </summary>
    public double? SensitivityPercent { get; set; }

    /// <summary>
    /// Insulin remaining in the pump reservoir (units), from the most recent pump
    /// snapshot. A CareLink snapshot can leave it out for a time: then the last level of that pump.
    /// Null when no pump has reported a reservoir value — e.g. Omnipod
    /// pods report no numeric reservoir until they drop below 50 U.
    /// </summary>
    public double? Reservoir { get; set; }

    /// <summary>
    /// When <see cref="Reservoir"/> was true, in Unix milliseconds: the pump clock of the snapshot it came from, or
    /// the snapshot's own time when it has none. For a level that a person typed in, the time they gave. Null when
    /// there is no level.
    /// </summary>
    public long? ReservoirMills { get; set; }

    /// <summary>
    /// Pump battery level as a percentage (0–100) from the most recent pump
    /// snapshot, or null when the pump reports no battery percentage. A CareLink snapshot can leave it out
    /// for a time: then the last level of that pump.
    /// </summary>
    public int? PumpBatteryPercent { get; set; }

    /// <summary>
    /// When <see cref="PumpBatteryPercent"/> was true, as <see cref="ReservoirMills"/> says it. Null when there is no
    /// percentage.
    /// </summary>
    public long? PumpBatteryPercentMills { get; set; }

    /// <summary>
    /// Pump battery voltage from the most recent pump snapshot, or null when the
    /// pump reports no battery voltage.
    /// </summary>
    public double? PumpBatteryVoltage { get; set; }

    /// <summary>
    /// Battery voltage of the radio link between the uploader and the pump, from the most recent
    /// pump snapshot: an OrangeLink's, as AndroidAPS's Medtronic driver reports it. Null when none
    /// is reported.
    /// </summary>
    public double? LinkBatteryVoltage { get; set; }

    /// <summary>
    /// When the oldest of the reservoir and battery values was true, in Unix milliseconds: the pump clock of the
    /// snapshot it came from, or the snapshot's own time when it has none. An uploader that cannot reach
    /// the pump keeps sending its last values, and they do not become newer. For a reservoir level that a
    /// person typed in, the time they gave. Null when there is no snapshot.
    /// </summary>
    public long? PumpValuesMills { get; set; }

    /// <summary>
    /// When the pump last reported, in Unix milliseconds: the newer of its last snapshot and the start of
    /// <see cref="CurrentPumpMode"/>. A reservoir level that a person typed in does not count. Null when the
    /// pump never reported.
    /// </summary>
    public long? PumpLastReportedMills { get; set; }

    /// <summary>
    /// The CGM transmitter's battery in percent (0 to 100), as last reported, for example by CareLink for a
    /// Guardian 4 transmitter. Null when none was reported.
    /// </summary>
    public int? TransmitterBatteryPercent { get; set; }

    /// <summary>
    /// When <see cref="TransmitterBatteryPercent"/> was reported, in Unix milliseconds. Null when there is no
    /// percentage.
    /// </summary>
    public long? TransmitterBatteryMills { get; set; }

    /// <summary>
    /// The minutes of life the CGM sensor itself last said it had left at <see cref="SensorLifeLeftMills"/>.
    /// It does not follow from the recorded sensor starts, so it can disagree with a sensor's age. Null when
    /// none was reported.
    /// </summary>
    public int? SensorLifeLeftMinutes { get; set; }

    /// <summary>
    /// When <see cref="SensorLifeLeftMinutes"/> was reported, in Unix milliseconds. Null when there is none.
    /// </summary>
    public long? SensorLifeLeftMills { get; set; }

    /// <summary>
    /// The glucose colouring band and the personal target in force now, as the chart data
    /// endpoint carries them for a window ending now.
    /// </summary>
    public ChartThresholdsDto Thresholds { get; set; } = new();
}
