using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.ChartData;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// The current therapy values for the dashboard: the active pump operational mode, the insulin
/// sensitivity as a percentage of the profile baseline, the latest pump reservoir and battery reading,
/// and the glucose thresholds in force now.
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
    private readonly ITherapySettingsResolver _therapySettingsResolver;
    private readonly ITargetRangeResolver _targetRangeResolver;
    private readonly InsulinDeliveryReader _insulinDelivery;

    public CurrentTherapyStateController(
        IStateSpanService stateSpanService,
        ISensitivityResolver sensitivityResolver,
        IPumpSnapshotRepository pumpSnapshotRepository,
        ITherapySettingsResolver therapySettingsResolver,
        ITargetRangeResolver targetRangeResolver,
        InsulinDeliveryReader insulinDelivery)
    {
        _stateSpanService = stateSpanService;
        _sensitivityResolver = sensitivityResolver;
        _pumpSnapshotRepository = pumpSnapshotRepository;
        _therapySettingsResolver = therapySettingsResolver;
        _targetRangeResolver = targetRangeResolver;
        _insulinDelivery = insulinDelivery;
    }

    /// <summary>
    /// Get the current pump mode, sensitivity adjustment, and latest pump
    /// reservoir/battery reading for the active tenant.
    /// </summary>
    [HttpGet]
    [RemoteQuery]
    [RequireScope(Scope.GlucoseRead, Scope.DevicesRead, Scope.TherapyRead)]
    [ProducesResponseType(typeof(CurrentTherapyStateResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<CurrentTherapyStateResponse>> GetCurrentTherapyState(
        CancellationToken cancellationToken = default)
    {
        var grantedScopes = HttpContext.GetGrantedScopes();
        var pumpMode = CurrentTherapyStateReadScopeGuard.ReadsPumpState(grantedScopes)
            ? await CurrentPumpModeAsync(cancellationToken)
            : null;
        var sensitivityPercent = await _sensitivityResolver.GetCurrentSensitivityPercentAsync(cancellationToken);
        var latestPump = await _pumpSnapshotRepository.GetLatestAsync(asOf: null, cancellationToken);
        var thresholds = await ChartThresholdsBuilder.BuildAsync(
            _targetRangeResolver,
            await _therapySettingsResolver.HasDataAsync(cancellationToken),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            cancellationToken);
        return Ok(CurrentTherapyStateReadScopeGuard.Redact(
            new CurrentTherapyStateResponse
            {
                CurrentPumpMode = pumpMode,
                SensitivityPercent = sensitivityPercent,
                Reservoir = latestPump?.Reservoir,
                PumpBatteryPercent = latestPump?.BatteryPercent,
                PumpBatteryVoltage = latestPump?.BatteryVoltage,
                LinkBatteryVoltage = LinkBatteryVoltage(latestPump),
                Thresholds = thresholds,
            },
            grantedScopes));
    }

    /// <summary>
    /// The newest open pump-mode spans read to find the mode: the fold keeps about one open span per line,
    /// so this reaches the one under a suspension without reading every open span a store can hold.
    /// </summary>
    private const int OpenPumpModeSpansRead = 10;

    private async Task<PumpModeState?> CurrentPumpModeAsync(CancellationToken cancellationToken)
    {
        var open = await _stateSpanService.GetStateSpansAsync(
            StateSpanCategory.PumpMode, active: true, count: OpenPumpModeSpansRead, cancellationToken: cancellationToken);
        var latest = (await _insulinDelivery.InEffectAsync(
                open, DateTime.UtcNow, cancellationToken))
            .OrderByDescending(s => s.StartTimestamp)
            .ThenByDescending(s => s.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        return ModeOf(latest?.State);
    }

    /// <summary>
    /// <paramref name="state"/> as a mode, suspended only when <see cref="PumpModeLines"/> puts it on
    /// <see cref="PumpModeLine.Suspension"/>, so the mode read here and the suspension the basal readers end agree.
    /// </summary>
    private static PumpModeState? ModeOf(string? state) =>
        PumpModeLines.Of(state) == PumpModeLine.Suspension ? PumpModeState.Suspended
        : Enum.TryParse<PumpModeState>(state, ignoreCase: true, out var mode) && mode != PumpModeState.Suspended ? mode
        : null;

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
    /// </summary>
    public PumpModeState? CurrentPumpMode { get; set; }

    /// <summary>
    /// Current effective ISF as a percentage of the schedule baseline.
    /// 100 = at baseline. Below 100 = active CCP makes the pump more aggressive.
    /// Null when no CircadianPercentageProfile adjustment is active.
    /// </summary>
    public double? SensitivityPercent { get; set; }

    /// <summary>
    /// Insulin remaining in the pump reservoir (units), from the most recent pump
    /// snapshot. Null when no pump has reported a reservoir value — e.g. Omnipod
    /// pods report no numeric reservoir until they drop below 50 U.
    /// </summary>
    public double? Reservoir { get; set; }

    /// <summary>
    /// Pump battery level as a percentage (0–100) from the most recent pump
    /// snapshot, or null when the pump reports no battery percentage.
    /// </summary>
    public int? PumpBatteryPercent { get; set; }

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
    /// The glucose colouring band and the personal target in force now, as the chart data
    /// endpoint carries them for a window ending now. <see cref="ChartThresholdsDto.GlucoseYMax"/>
    /// is the cap on the ceiling chart data derives from its series, there being no series here.
    /// </summary>
    public ChartThresholdsDto Thresholds { get; set; } = new();
}
