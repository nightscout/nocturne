using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Services.BolusWizard;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Controllers.V1;

/// <summary>
/// Nightscout Pebble: glucose, IOB, COB and uploader battery for smartwatch and CGM monitoring apps.
/// </summary>
/// <remarks>
/// Provides 1:1 compatibility with Nightscout's /pebble endpoint. Used by smartwatch apps, Loop, and other CGM
/// monitoring applications. Based on the legacy pebble.js implementation.
///
/// The action requires only <c>glucose.read</c> while the response also carries IOB and COB, from the
/// AID system or treatments (<see cref="IIobCobReader"/>), and the uploader battery. This is
/// the accepted narrowing described on <see cref="V2.PropertiesController"/>, which names the
/// per-category follow-up.
/// </remarks>
/// <seealso cref="IEntryService"/>
/// <seealso cref="IIobCobReader"/>
[ApiController]
[Tags("V1")]
[Route("")]
public class PebbleController : ControllerBase
{
    private readonly IEntryService _entryService;
    private readonly IIobCobReader _iobCobReader;
    private readonly IUploaderSnapshotRepository _uploaderSnapshots;
    private readonly ITenantGlucoseUnits _glucoseUnits;
    private readonly IBolusWizardPreviewReader _bolusWizardPreview;
    private readonly TimeProvider _time;
    private readonly ILogger<PebbleController> _logger;

    /// <summary>
    /// How far back the battery is read: the day of device statuses Nightscout loads.
    /// </summary>
    private static readonly TimeSpan UploaderWindow = TimeSpan.FromDays(1);
    private static readonly TimeSpan CalibrationWindow = TimeSpan.FromDays(2);

    /// <summary>
    /// Largest <c>count</c> honoured: 24 hours of readings at 5 minute intervals.
    /// </summary>
    public const int MaxCount = 288;

    /// <summary>
    /// Fewest readings read for the delta: those of the 17.5 minutes before the newest that
    /// <see cref="DirectionService.BuildBuckets"/> covers, at up to three readings a minute.
    /// </summary>
    private const int DeltaReadings = 60;

    /// <summary>
    /// Initializes a new instance of <see cref="PebbleController"/>.
    /// </summary>
    /// <param name="entryService">Service for glucose entry retrieval.</param>
    /// <param name="iobCobReader">Reader of the IOB and COB now.</param>
    /// <param name="uploaderSnapshots">Repository of uploader snapshots, for the battery.</param>
    /// <param name="glucoseUnits">Resolver of the tenant's glucose units, for the default units.</param>
    /// <param name="bolusWizardPreview">Reader of the bolus wizard preview, for <c>bwp</c> and <c>bwpo</c>.</param>
    /// <param name="time">Clock the response and the bolus wizard preview are read at.</param>
    /// <param name="logger">Logger instance.</param>
    public PebbleController(
        IEntryService entryService,
        IIobCobReader iobCobReader,
        IUploaderSnapshotRepository uploaderSnapshots,
        ITenantGlucoseUnits glucoseUnits,
        IBolusWizardPreviewReader bolusWizardPreview,
        TimeProvider time,
        ILogger<PebbleController> logger
    )
    {
        _entryService = entryService;
        _iobCobReader = iobCobReader;
        _uploaderSnapshots = uploaderSnapshots;
        _glucoseUnits = glucoseUnits;
        _bolusWizardPreview = bolusWizardPreview;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Get pebble-formatted data for smartwatch apps and CGM monitors
    /// Returns current glucose, trend, delta, battery, IOB, and COB information
    /// </summary>
    /// <param name="units">Units for glucose display (mg/dl or mmol); the tenant's display units when omitted</param>
    /// <param name="count">Number of glucose readings to return (default: 1, at most <see cref="MaxCount"/>): the whole number the text starts with</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Pebble-formatted response with bgs, cals, and status</returns>
    [HttpGet("pebble")]
    [NightscoutEndpoint("/pebble")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(PebbleResponse), 200)]
    [RequireScope(Scope.GlucoseRead)]
    public async Task<ActionResult<PebbleResponse>> GetPebbleData(
        [FromQuery] string? units = null,
        [FromQuery] string? count = null,
        CancellationToken cancellationToken = default
    )
    {
        var readings = ParseCount(count);

        _logger.LogDebug(
            "Pebble endpoint requested with units: {Units}, count: {Count} from {RemoteIpAddress}",
            LogText.Sanitize(units),
            readings,
            HttpContext?.GetClientAddress() ?? "unknown"
        );

        try
        {
            var useMmol = await ResolveUseMmolAsync(units, cancellationToken);

            // Fetch required data in parallel
            // NIGHTSCOUT-COMPAT: Nightscout 15.0.9 serves the newest sgvs and cals with no upper bound; one dated
            // hours ahead is left out here so it is not the current one.
            var latestCredible = DeviceClockSkew.LatestCredible(_time.GetUtcNow().UtcDateTime).ToMills();
            var entriesTask = _entryService.QueryEntriesAsync(
                new EntryQuery { Type = "sgv", Count = Math.Max(readings, DeltaReadings), ToMills = latestCredible },
                cancellationToken);
            // NIGHTSCOUT-COMPAT: a calibration in the window Nightscout loads turns on cals and the raw counts, where
            // Nightscout also asks for rawbg in the site's ENABLE list.
            var calsTask = _entryService.QueryEntriesAsync(
                new EntryQuery
                {
                    Type = "cal",
                    Count = readings,
                    FromMills = (_time.GetUtcNow() - CalibrationWindow).ToUnixTimeMilliseconds(),
                    ToMills = latestCredible,
                },
                cancellationToken);
            var iobCobTask = ReadIobCobAsync(cancellationToken);
            var batteryTask = ReadBatteryAsync(cancellationToken);

            await Task.WhenAll(entriesTask, calsTask, iobCobTask, batteryTask);

            var entries = (await entriesTask).ToArray();
            var iobCob = await iobCobTask;
            var battery = await batteryTask;
            var cals = (await calsTask).ToArray();
            var bwp = entries.Length > 0 && iobCob?.Iob.Iob is not null
                ? await ReadBolusWizardPreviewAsync(entries[0], iobCob, cancellationToken)
                : null;

            // Build bgs array
            var bgs = new List<PebbleBg>();
            for (int i = 0; i < Math.Min(readings, entries.Length); i++)
            {
                var entry = entries[i];
                var bg = new PebbleBg
                {
                    Sgv = FormatGlucose(entry.GlucoseMgdl(), useMmol),
                    // Nightscout's pebble.js has no number for a triple arrow.
                    Trend = entry.DirectionEnum is Direction.TripleUp or Direction.TripleDown
                        ? (int)GlucoseTrend.NotComputable
                        : entry.Trend ?? (int)GlucoseTrend.NotComputable,
                    Direction = entry.Direction,
                    Datetime = entry.Mills
                };
                if (cals.Length > 0)
                {
                    bg.Filtered = entry.Filtered;
                    bg.Unfiltered = entry.Unfiltered;
                    bg.Noise = entry.Noise;
                }

                // Add extra data to first entry (legacy compatibility)
                if (i == 0)
                {
                    var delta = DirectionService.CalculateDelta(entries, useMmol ? GlucoseUnitDefaults.Mmol : GlucoseUnitDefaults.MgDl);
                    bg.Bgdelta = new PebbleBgdelta(
                        (useMmol ? delta?.Scaled : delta?.Mgdl) ?? 0,
                        useMmol
                    );

                    bg.Battery = battery;
                    // NIGHTSCOUT-COMPAT: an unknown IOB is left out; see <see cref="IobResult.Iob"/>. An unknown COB (no carb ratio or no carbs/hr) is left out where Nightscout sends 0.
                    // With no treatments loaded and no device IOB, Nightscout sends the number 0; here it is the text "0".
                    bg.Iob = iobCob?.Iob.Display;
                    bg.Cob = iobCob?.Cob?.Display;

                    // NIGHTSCOUT-COMPAT: with no preview to give (no profile, no current reading or no
                    // IOB) bwp and bwpo are left out, where v15.0.9 writes "0" for both from the
                    // errored preview; no therapy value is invented. The estimate is computed in mg/dL,
                    // where v15.0.9 computes it in the site's units, so on an mmol site it can differ in
                    // the last digit.
                    if (bwp is { Errors: null or { Count: 0 } })
                    {
                        bg.Bwp = bwp.BolusEstimateDisplay;
                        bg.Bwpo = useMmol
                            ? LegacyMmol.FromMgdl(bwp.Outcome)
                            : bwp.OutcomeDisplay;
                    }
                }

                bgs.Add(bg);
            }

            // Build cals array (calibrations)
            var calibrations = cals.Select(cal => new PebbleCal
            {
                Slope = cal.Slope,
                Intercept = cal.Intercept,
                Scale = cal.Scale
            }).ToList();

            var response = new PebbleResponse
            {
                Status = new List<PebbleStatus>
                {
                    new() { Now = _time.GetUtcNow().ToUnixTimeMilliseconds() }
                },
                Bgs = bgs,
                Cals = calibrations
            };

            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error generating pebble response");
            return StatusCode(500, new PebbleResponse
            {
                Status = new List<PebbleStatus>
                {
                    new() { Now = _time.GetUtcNow().ToUnixTimeMilliseconds() }
                },
                Bgs = new List<PebbleBg>(),
                Cals = new List<PebbleCal>()
            });
        }
    }

    private async Task<IobCobReading?> ReadIobCobAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _iobCobReader.ReadFreshTotalAsync(
                _time.GetUtcNow().ToUnixTimeMilliseconds(), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Pebble IOB and COB unavailable");
            return null;
        }
    }

    private async Task<BolusWizardResult?> ReadBolusWizardPreviewAsync(
        Entry newest, IobCobReading iobCob, CancellationToken cancellationToken)
    {
        try
        {
            return await _bolusWizardPreview.ReadAsync(
                newest, iobCob, scheduledBasal: 0, _time.GetUtcNow().ToUnixTimeMilliseconds(), cancellationToken);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "Pebble bolus wizard preview unavailable");
            return null;
        }
    }

    private async Task<string?> ReadBatteryAsync(CancellationToken cancellationToken)
    {
        try
        {
            var newest = await _uploaderSnapshots.GetLatestWithUploaderAsync(
                _time.GetUtcNow().UtcDateTime - UploaderWindow, cancellationToken
            );
            return newest?.Battery is > 0 and var battery
                ? battery.ToString(CultureInfo.InvariantCulture)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Pebble battery unavailable");
            return null;
        }
    }

    /// <summary>The whole number <paramref name="count"/> starts with, from 1 to <see cref="MaxCount"/>; 1 when it has none.</summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: a negative count is 1. Nightscout 15.0.9 passes it to <c>slice</c>, which serves
    /// every reading but that many of the oldest.
    /// </remarks>
    private static int ParseCount(string? count)
    {
        var text = (count ?? "").AsSpan().TrimStart();
        if (text is ['+', ..])
            text = text[1..];

        var end = text.IndexOfAnyExceptInRange('0', '9');
        var digits = end < 0 ? text : text[..end];
        if (digits.Length == 0)
            return 1;

        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, 1, MaxCount)
            : MaxCount;
    }

    private async Task<bool> ResolveUseMmolAsync(string? units, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(units))
            return GlucoseUnits.Parse(units) == GlucoseUnit.Mmol;

        return await _glucoseUnits.UsesMmolAsync(cancellationToken);
    }

    private static string FormatGlucose(double mgdl, bool useMmol)
    {
        if (useMmol)
        {
            return LegacyMmol.FormatMgdl(mgdl);
        }
        // NIGHTSCOUT-COMPAT: Nightscout writes the reading as it was sent. One a connector converted from mmol/L is
        // stored with every decimal of the product, which no watch face has room for.
        return ScaledRounding.Round(mgdl, 1, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Pebble response model for 1:1 Nightscout compatibility
/// </summary>
public class PebbleResponse
{
    /// <summary>
    /// Status array containing current timestamp
    /// </summary>
    public List<PebbleStatus> Status { get; set; } = new();

    /// <summary>
    /// Blood glucose readings array
    /// </summary>
    public List<PebbleBg> Bgs { get; set; } = new();

    /// <summary>
    /// Calibration readings array, of the last two days
    /// </summary>
    public List<PebbleCal> Cals { get; set; } = new();
}

/// <summary>
/// Pebble status entry
/// </summary>
public class PebbleStatus
{
    /// <summary>
    /// Current timestamp in milliseconds since epoch
    /// </summary>
    public long Now { get; set; }
}

/// <summary>
/// Pebble blood glucose entry
/// </summary>
public class PebbleBg
{
    /// <summary>
    /// Sensor glucose value (formatted as string for legacy compatibility)
    /// </summary>
    public string Sgv { get; set; } = "";

    /// <summary>
    /// Numeric trend indicator (1-9)
    /// </summary>
    public int Trend { get; set; }

    /// <summary>
    /// Direction as it was uploaded (Flat, SingleUp, etc.); left out for a reading without one
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Direction { get; set; }

    /// <summary>
    /// Timestamp in milliseconds since epoch
    /// </summary>
    public long Datetime { get; set; }

    /// <summary>
    /// Filtered raw sensor count. Like <see cref="Unfiltered"/> and <see cref="Noise"/>, sent only with a
    /// calibration of the last two days
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Filtered { get; set; }

    /// <summary>
    /// Unfiltered raw sensor count
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Unfiltered { get; set; }

    /// <summary>
    /// Noise level the sensor or uploader reported
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Noise { get; set; }

    /// <summary>
    /// Delta from <see cref="DirectionService.CalculateDelta"/>; a JSON number in mg/dL and a
    /// one decimal string in mmol. Only the newest reading has one
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PebbleBgdelta? Bgdelta { get; set; }

    /// <summary>
    /// Battery percentage (formatted string); left out while no uploader reports one
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Battery { get; set; }

    /// <summary>
    /// Insulin on board (formatted string); left out while it is unknown
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Iob { get; set; }

    /// <summary>
    /// Bolus wizard preview (formatted string); left out while there is no preview
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Bwp { get; set; }

    /// <summary>
    /// Bolus wizard preview outcome, in the requested units; left out while there is no preview
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Bwpo { get; set; }

    /// <summary>
    /// Carbs on board; left out while it is unknown
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Cob { get; set; }
}

/// <summary>
/// Pebble calibration entry
/// </summary>
public class PebbleCal
{
    /// <summary>
    /// Calibration slope
    /// </summary>
    public double? Slope { get; set; }

    /// <summary>
    /// Calibration intercept
    /// </summary>
    public double? Intercept { get; set; }

    /// <summary>
    /// Calibration scale
    /// </summary>
    public double? Scale { get; set; }
}

/// <summary>
/// Glucose delta in the units the response was requested in.
/// </summary>
/// <param name="Value">The delta in <paramref name="Mmol"/> units.</param>
/// <param name="Mmol">Whether <paramref name="Value"/> is mmol/L rather than mg/dL.</param>
[JsonConverter(typeof(PebbleBgdeltaConverter))]
public sealed record PebbleBgdelta(double Value, bool Mmol);

/// <summary>
/// Writes mg/dL as a JSON number and mmol as a one decimal string, as Nightscout's pebble does.
/// </summary>
public sealed class PebbleBgdeltaConverter : JsonConverter<PebbleBgdelta>
{
    /// <inheritdoc />
    public override PebbleBgdelta Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    ) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        PebbleBgdelta value,
        JsonSerializerOptions options
    )
    {
        if (value.Mmol)
            writer.WriteStringValue((value.Value + 0.0).ToString("F1", CultureInfo.InvariantCulture));
        else
            writer.WriteNumberValue(value.Value);
    }
}
