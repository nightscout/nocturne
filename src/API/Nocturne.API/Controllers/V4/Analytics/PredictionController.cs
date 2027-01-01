using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>
/// Glucose forecast predictions. Callers can read the current forecast, check the status of the
/// prediction service, and read the therapy profile a device needs to run its own oref forecast.
/// </summary>
/// <remarks>
/// Supports the <c>DeviceStatus</c> source (AAPS, Trio and Loop loop data) and the <c>OrefWasm</c>
/// source (server-side oref calculation).
/// The active prediction source is determined at startup from <c>Predictions:Source</c>
/// in application configuration. If the source is <c>None</c> or no
/// <see cref="IPredictionService"/> is registered, the endpoint returns <c>404 Not Found</c>
/// with an actionable error message.
/// <para>
/// A public share is not told which setting turns the forecast off: the therapy settings are in no
/// share category, so under its row security every setting reads as not set, and the person who
/// could set one is not the viewer.
/// </para>
/// </remarks>
/// <seealso cref="IPredictionService"/>
/// <seealso cref="GlucosePredictionResponse"/>
/// <seealso cref="PredictionStatusResponse"/>
[ApiController]
[System.ComponentModel.DisplayName("Predictions")]
[Tags("Analytics")]
[Route("api/v4/predictions")]
[Produces("application/json")]
[ClientPropertyName("predictions")]
public class PredictionController : ControllerBase
{
    private readonly IPredictionService? _predictionService;
    private readonly IProfileSnapshotService _profileSnapshotService;
    private readonly PredictionSource _source;
    private readonly ICategoryReadContext _readContext;
    private readonly ILogger<PredictionController> _logger;

    public PredictionController(
        ILogger<PredictionController> logger,
        IConfiguration configuration,
        IProfileSnapshotService profileSnapshotService,
        ICategoryReadContext readContext,
        IPredictionService? predictionService = null)
    {
        _predictionService = predictionService;
        _readContext = readContext;
        _profileSnapshotService = profileSnapshotService;
        _source = PredictionOptions.ResolveSource(configuration);
        _logger = logger;
    }

    /// <summary>
    /// Get glucose predictions based on current data.
    /// Returns predicted glucose values for the next 4 hours in 5-minute intervals.
    /// </summary>
    /// <param name="profileId">Optional profile ID to use for predictions</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Glucose predictions including IOB, UAM, COB, and zero-temp curves</returns>
    [HttpGet]
    [RequireScope(Scope.GlucoseRead, Scope.TreatmentsRead)]
    [ProducesResponseType(typeof(GlucosePredictionResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 404)]
    [ProducesResponseType(typeof(ProblemDetails), 500)]
    [ErrorEnvelope]
    public async Task<ActionResult<GlucosePredictionResponse>> GetPredictions(
        [FromQuery] string? profileId = null,
        CancellationToken cancellationToken = default)
    {
        if (_predictionService == null || _source == PredictionSource.None)
        {
            return Problem(detail: "Predictions are not configured. Set Predictions:Source to DeviceStatus or OrefWasm.", statusCode: 404, title: "Not Found");
        }

        _logger.LogDebug("Getting glucose predictions (source: {Source}) for profile: {ProfileId}",
            _source, LogText.Sanitize(profileId ?? "default"));

        try
        {
            var result = await _predictionService.GetPredictionsAsync(profileId, cancellationToken: cancellationToken);
            await _predictionService.MarkEstimateAsync(result, cancellationToken);
            return Ok(PredictionReadScopeGuard.Redact(result, HttpContext.GetGrantedScopes()));
        }
        catch (NoForecastException ex)
        {
            _logger.LogWarning(ex, "No forecast: {Missing} is not set", ex.Missing);
            var problem = this.ProblemWithCode(
                NoSettingCode(ex.Missing), NoSettingDetail(ex.Missing), StatusCodes.Status404NotFound, "Not Found");
            if (!_readContext.IsShare)
                ((ProblemDetails)problem.Value!).Extensions[MissingSettingExtension] = EnumWireNames<MissingTherapySetting>.Of(ex.Missing);
            return problem;
        }
        catch (NoForecastToGiveException ex)
        {
            // The source has no forecast to give, which is the normal state for a care-portal-only
            // tenant on the default DeviceStatus source. Not a client fault.
            _logger.LogWarning(ex, "No prediction data available");
            return Problem(detail: "The prediction source has no forecast to give.", statusCode: 404, title: "Not Found");
        }
    }

    /// <summary>
    /// Check the status of the prediction service.
    /// </summary>
    /// <returns>Status of the prediction service including configured source</returns>
    [HttpGet("status")]
    [RequireScope(Scope.GlucoseRead, Scope.TreatmentsRead)]
    [ProducesResponseType(typeof(PredictionStatusResponse), 200)]
    public async Task<ActionResult<PredictionStatusResponse>> GetStatus(CancellationToken cancellationToken = default)
    {
        var available = _predictionService != null && _source != PredictionSource.None;
        return Ok(new PredictionStatusResponse
        {
            Available = available,
            Source = _source.ToString(),
            MissingSetting = available && !_readContext.IsShare ? await MissingSettingAsync(cancellationToken) : null,
        });
    }

    /// <summary>The setting whose absence turns the forecast off now; null too when it could not be read.</summary>
    private async Task<MissingTherapySetting?> MissingSettingAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _predictionService!.MissingSettingAsync(cancellationToken);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "Reading the settings the forecast needs failed");
            return null;
        }
    }

    /// <summary>
    /// Get the pre-resolved therapy profile for the next 24 hours, flattened into contiguous
    /// absolute-time segments, for an offline on-device <c>oref</c> prediction run. Available
    /// even when server-side prediction is off. The payload omits the oref constants
    /// <c>max_iob=10</c>, <c>max_basal=4</c> and <c>max_daily_basal=2</c>; a client matching a
    /// server-side run applies them itself.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="GetPredictions"/>, this action is intentionally available regardless of
    /// <c>Predictions:Source</c>: the client runs oref on-device and needs its therapy profile
    /// precisely when server-side prediction is off (the offline case). It depends only on the
    /// unconditionally-registered profile resolvers, not on <see cref="IPredictionService"/>, so it
    /// carries no <c>_predictionService</c>/<c>_source</c> guard.
    ///
    /// Clients must additionally apply the fixed oref constants <c>max_iob=10</c>, <c>max_basal=4</c>,
    /// <c>max_daily_basal=2</c> (which <c>PredictionService.GetProfileAsync</c> hardcodes) to match a
    /// server-side oref run; they are not part of this payload.
    /// </remarks>
    /// <param name="profileId">Optional profile name. The device omits it (resolves the active profile).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("profile-snapshot")]
    [RequireScope(Scope.TherapyRead)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(ProfileSnapshotResponse), 200)]
    [ProducesResponseType(typeof(ProblemDetails), 409)]
    [ProducesResponseType(typeof(ProblemDetails), 500)]
    [ErrorEnvelope]
    public async Task<ActionResult<ProfileSnapshotResponse>> GetProfileSnapshot(
        [FromQuery] string? profileId = null,
        CancellationToken cancellationToken = default)
    {
        var built = await _profileSnapshotService.BuildAsync(profileId, cancellationToken);
        return built.Refusal is { } missing
            ? this.ProblemWithCode(NoSettingCode(missing), NoSettingDetail(missing), StatusCodes.Status409Conflict)
            : Ok(built.Snapshot);
    }

    /// <summary>
    /// The <see cref="ProblemDetails.Extensions"/> key of a refused forecast's missing setting, by its
    /// <see cref="MissingTherapySetting"/> wire name, so a client names it without a code per setting.
    /// </summary>
    internal const string MissingSettingExtension = "missingSetting";

    /// <summary>The problem code for a forecast or snapshot refused because <paramref name="missing"/> is not set.</summary>
    private static string NoSettingCode(MissingTherapySetting missing) => missing switch
    {
        MissingTherapySetting.InsulinActionTime => "no_insulin_set",
        MissingTherapySetting.Sensitivity => "no_sensitivity_set",
        MissingTherapySetting.Targets => "no_targets_set",
        _ => throw new ArgumentOutOfRangeException(nameof(missing), missing, "No forecast is refused for this setting."),
    };

    private static string NoSettingDetail(MissingTherapySetting missing) => missing switch
    {
        MissingTherapySetting.InsulinActionTime =>
            "No insulin action time is set, so there is no forecast. Set a rapid-acting insulin and its action time.",
        MissingTherapySetting.Sensitivity =>
            "No insulin sensitivity is set, so there is no forecast. Set an insulin sensitivity in your profile.",
        MissingTherapySetting.Targets =>
            "No target range is set, so there is no forecast. Set a target range in your profile.",
        _ => throw new ArgumentOutOfRangeException(nameof(missing), missing, "No forecast is refused for this setting."),
    };
}

/// <summary>
/// Status of the prediction service.
/// </summary>
public class PredictionStatusResponse
{
    /// <summary>Whether a prediction service is available</summary>
    public bool Available { get; set; }

    /// <summary>Configured prediction source (None, DeviceStatus, OrefWasm)</summary>
    public string Source { get; set; } = "None";

    /// <summary>
    /// The therapy setting whose absence turns the forecast off now, while the service is available;
    /// null when none is missing, it could not be read, or the reader is a public share.
    /// </summary>
    public MissingTherapySetting? MissingSetting { get; set; }
}
