using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.Core.Models.Configuration;
using Nocturne.API.Services.V4;
using Nocturne.API.Services.Identity;
using Nocturne.API.Helpers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Serializers;
using Nocturne.Core.Models.Battery;
using Nocturne.Core.Models.V4;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.BolusWizard;
using Nocturne.API.Services.Legacy;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Profiles;

/// <summary>
/// Computes the Nightscout <c>/api/v1/properties</c> response, aggregating current glucose,
/// IOB, COB, AR2 forecast, delta, direction, and plugin data into a single structured payload
/// with 1:1 compatibility with the legacy <c>properties.js</c>.
/// </summary>
/// <seealso cref="IPropertiesService"/>
public class PropertiesService : IPropertiesService
{
    private readonly IDDataService _ddataService;
    private readonly ILogger<PropertiesService> _logger;
    private readonly IIobCobReader _iobCobReader;
    private readonly IAr2Service _ar2Service;
    private readonly IDeviceAgeService _deviceAgeService;
    private readonly ITherapySettingsResolver _therapySettings;
    private readonly ICarbRatioResolver _carbRatio;
    private readonly ISensitivityResolver _sensitivity;
    private readonly ICobCalculator _cobCalculator;
    private readonly IBasalRateResolver _basalRates;
    private readonly IBolusWizardPreviewReader _bolusWizardPreview;
    private readonly IOpenApsService _openAps;
    private readonly IDeviceStatusExtrasRepository _statusExtras;
    private readonly ITenantGlucoseUnits _glucoseUnits;

    /// <summary>The properties that hold a glucose in the units of the site (<see cref="GlucoseScale"/>).</summary>
    private static readonly string[] GlucoseProperties = ["bgnow", "buckets", "delta", "ar2", "rawbg", "bwp"];
    private readonly TimeProvider _time;
    private readonly DbSizeOptions _dbSize;

    // Properties served by IDeviceAgeService, each costing its own query.
    private static readonly HashSet<string> DeviceAgeProperties =
        new(StringComparer.OrdinalIgnoreCase) { "cage", "sage", "iage", "bage" };

    // The properties built from the insulin and carbs on board, which every read calculates.
    private static readonly string[] OnBoardProperties = ["iob", "cob", "bwp"];

    // Properties that should be filtered out for security
    private static readonly string[] SecureProperties =
    {
        "apnsKey",
        "apnsKeyId",
        "developerTeamId",
        "userName",
        "password",
        "obscured",
        "obscureDeviceProvenance",
    };

    public PropertiesService(
        IDDataService ddataService,
        ILogger<PropertiesService> logger,
        IIobCobReader iobCobReader,
        IAr2Service ar2Service,
        IDeviceAgeService deviceAgeService,
        ITherapySettingsResolver therapySettings,
        ICarbRatioResolver carbRatio,
        ISensitivityResolver sensitivity,
        ICobCalculator cobCalculator,
        IBasalRateResolver basalRates,
        IBolusWizardPreviewReader bolusWizardPreview,
        IOpenApsService openAps,
        IDeviceStatusExtrasRepository statusExtras,
        ITenantGlucoseUnits glucoseUnits,
        TimeProvider time,
        IOptions<DbSizeOptions> dbSize
    )
    {
        _ddataService = ddataService;
        _logger = logger;
        _iobCobReader = iobCobReader;
        _ar2Service = ar2Service;
        _deviceAgeService = deviceAgeService;
        _therapySettings = therapySettings;
        _carbRatio = carbRatio;
        _sensitivity = sensitivity;
        _cobCalculator = cobCalculator;
        _basalRates = basalRates;
        _bolusWizardPreview = bolusWizardPreview;
        _openAps = openAps;
        _statusExtras = statusExtras;
        _glucoseUnits = glucoseUnits;
        _time = time;
        _dbSize = dbSize.Value;
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, object>> GetAllPropertiesAsync(
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var ddata = await _ddataService.GetDDataAsync(now, PropertyDDataSources.EveryProperty, cancellationToken);
            return await GetAllPropertiesAsync(ddata, await ReadIobCobAsync(now, cancellationToken), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting all properties");
            return new Dictionary<string, object>();
        }
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, object>> GetAllPropertiesAsync(
        DData ddata,
        IobCobReading? iobCob,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var properties = await BuildSandboxPropertiesAsync(ddata, iobCob, cancellationToken);
            return ApplySecurityFiltering(properties);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting all properties");
            return new Dictionary<string, object>();
        }
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, object>> GetPropertiesAsync(
        IEnumerable<string> propertyNames,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var requested = propertyNames as IReadOnlyCollection<string> ?? propertyNames.ToList();
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var ddata = await _ddataService.GetDDataAsync(
                now, PropertyDDataSources.For(requested), cancellationToken);
            var iobCob = requested.Any(OnBoardProperties.Contains)
                ? await ReadIobCobAsync(now, cancellationToken)
                : null;
            var allProperties = await BuildSandboxPropertiesAsync(ddata, iobCob, cancellationToken, requested);
            var filteredProperties = new Dictionary<string, object>();

            foreach (var propertyName in requested)
            {
                if (allProperties.TryGetValue(propertyName, out var value))
                {
                    filteredProperties[propertyName] = value;
                }
            }

            return ApplySecurityFiltering(filteredProperties);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error getting specific properties: {PropertyNames}",
                string.Join(",", propertyNames)
            );
            return new Dictionary<string, object>();
        }
    }

    /// <inheritdoc />
    public Dictionary<string, object> ApplySecurityFiltering(Dictionary<string, object> properties)
    {
        var filtered = new Dictionary<string, object>(properties);

        foreach (var secureProperty in SecureProperties)
        {
            filtered.Remove(secureProperty);
        }

        // Recursively filter nested objects
        foreach (var kvp in filtered.ToList())
        {
            if (kvp.Value is Dictionary<string, object> nestedDict)
            {
                filtered[kvp.Key] = ApplySecurityFiltering(nestedDict);
            }
            else if (
                kvp.Value is JsonElement jsonElement
                && jsonElement.ValueKind == JsonValueKind.Object
            )
            {
                var nestedProperties =
                    JsonSerializer.Deserialize<Dictionary<string, object>>(jsonElement.GetRawText())
                    ?? new Dictionary<string, object>();
                filtered[kvp.Key] = ApplySecurityFiltering(nestedProperties);
            }
        }

        return filtered;
    }

    /// <summary>
    /// Build sandbox properties similar to the legacy JavaScript implementation
    /// This simulates the plugin system that sets properties on the sandbox
    /// </summary>
    /// <remarks>
    /// When <paramref name="requested"/> is set, only those property names were asked for, and
    /// properties whose sources cost extra queries are skipped; null builds everything.
    /// <paramref name="ddata"/> holds only the collections the caller needs: those
    /// <see cref="PropertyDDataSources"/> names, or the ones the caller of
    /// <see cref="GetAllPropertiesAsync(DData, IobCobReading?, CancellationToken)"/> loaded.
    /// </remarks>
    private async Task<Dictionary<string, object>> BuildSandboxPropertiesAsync(
        DData ddata,
        IobCobReading? iobCob,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? requested = null
    )
    {
        var properties = new Dictionary<string, object>();

        try
        {
            // Build properties that would be set by plugins
            var scale = new GlucoseScale(
                (requested == null || requested.Any(GlucoseProperties.Contains))
                && await _glucoseUnits.UsesMmolAsync(cancellationToken));

            // BGNow properties (most recent glucose entry)
            var buckets = DirectionService.BuildBuckets(ddata.Sgvs ?? []);
            SetBgNowPropertiesAsync(properties, ddata, buckets, scale);

            SetBucketsProperties(properties, buckets, scale);

            // Delta properties (change in glucose)
            SetDeltaProperties(properties, ddata, buckets, scale);

            // Direction properties
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            SetDirectionProperties(properties, ddata, now);

            if (iobCob is not null)
            {
                // NIGHTSCOUT-COMPAT: an unknown IOB is left out; see <see cref="IobResult.Iob"/>.
                if (iobCob.Iob.Iob is not null)
                    SetIobProperties(
                        properties, iobCob.Iob, await IobSourceAsync(iobCob.Iob, cancellationToken), ddata, now, iobCob.Inputs.LacksHiddenInsulin);
                if (iobCob.Cob is { ReportedByDevice: true } deviceCob)
                    SetCobProperties(
                        properties, deviceCob, null, ddata, now,
                        await TreatmentCobAsync(iobCob, ddata, now, cancellationToken));
                // Nightscout's cobTotal answers {} when no device COB is current and either the profile lacks
                // a sensitivity or a carb ratio at the time, or there are no treatments at all.
                else if (ddata.Treatments.Count == 0 || !await HasCobProfileAsync(now, cancellationToken))
                    properties["cob"] = new Dictionary<string, object?>();
                // NIGHTSCOUT-COMPAT: an unknown COB is left out. With carbs on board and no carbs_hr,
                // Nightscout's decay arithmetic runs on NaN and reports a COB of 0; see ICobCalculator.
                else if (iobCob.Cob is not null)
                    SetCobProperties(properties, iobCob.Cob, await CarbsPerHourAsync(iobCob.Cob, now, cancellationToken), ddata, now, null);
            }

            // Device status properties
            SetDeviceStatusProperties(properties, ddata);

            // AR2 properties (prediction algorithm)
            await SetAr2PropertiesAsync(properties, ddata, scale);

            // Raw BG properties
            SetRawBgProperties(properties, ddata, scale);

            // Battery properties
            SetBatteryProperties(properties, ddata);

            // Device age properties (cannula / sensor / insulin / battery age). Each is a
            // separate query, so skip them when the caller asked for other properties —
            // clients poll single properties like /api/v2/properties/iob frequently.
            if (requested == null || requested.Any(DeviceAgeProperties.Contains))
            {
                await SetDeviceAgePropertiesAsync(properties, cancellationToken);
            }

            // Profile properties
            SetProfileProperties(properties, ddata);

            var wantsBasal = requested == null || requested.Contains("basal");
            var wantsBwp = requested == null || requested.Contains("bwp");
            var tempBasal = wantsBasal || wantsBwp
                ? await CurrentTempBasalAsync(ddata, now, cancellationToken)
                : null;

            if (wantsBasal && tempBasal is not null)
                SetBasalProperties(properties, tempBasal);

            if (wantsBwp)
                await SetBwpPropertiesAsync(properties, ddata, iobCob, tempBasal, now, scale, cancellationToken);

            SetDeviceStatusPluginProperties(properties, ddata, now, requested);

            // DB Size properties
            SetDbSizeProperties(properties, ddata);

            // Runtime state
            SetRuntimeStateProperties(properties);

            _logger.LogDebug("Built {PropertyCount} sandbox properties", properties.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error building sandbox properties");
        }

        return properties;
    }

    /// <summary>
    /// Sets <c>bgnow</c> to the newest 5 minute bucket, as <c>bgnow.js</c> does (see
    /// <see cref="DirectionService.BuildBuckets"/>). A bucket holding only error codes has no
    /// <c>mean</c>, <c>last</c> or <c>mills</c>, and so no delta or forecast follows it.
    /// </summary>
    private void SetBgNowPropertiesAsync(
        Dictionary<string, object> properties, DData ddata, IReadOnlyList<BgNowBucket> buckets, GlucoseScale scale)
    {
        var currentSgv = ddata.Sgvs?.OrderByDescending(s => s.Mills).FirstOrDefault();
        if (currentSgv == null)
        {
            properties["bgnow"] = new Dictionary<string, object>();
            return;
        }

        var mgdlValue = currentSgv.GlucoseMgdl();
        var bgnow = BucketProperties(buckets[0], scale);
        bgnow["mgdl"] = mgdlValue;
        bgnow["scaled"] = scale.Number(mgdlValue);
        bgnow["displayLine"] = string.Create(CultureInfo.InvariantCulture, $"BG Now: {scale.OnReading(mgdlValue)} {scale.Label}");

        properties["bgnow"] = bgnow;
    }

    /// <summary>
    /// Sets <c>buckets</c>, the 5 minute windows <c>bgnow</c> and <c>delta</c> read, each with its
    /// place and window as <c>bgnow.js</c> keeps them.
    /// </summary>
    private static void SetBucketsProperties(
        Dictionary<string, object> properties, IReadOnlyList<BgNowBucket> buckets, GlucoseScale scale)
    {
        properties["buckets"] = buckets
            .Select((bucket, index) =>
            {
                var result = new Dictionary<string, object?>(BucketProperties(bucket, scale))
                {
                    ["index"] = index,
                    ["fromMills"] = bucket.FromMills,
                    ["toMills"] = bucket.ToMills,
                };
                if (bucket.Entries.Count == 0)
                    result["isEmpty"] = true;
                return result;
            })
            .ToList();
    }

    /// <summary>
    /// The units of the site, which every glucose without a unit in its name follows, as in Nightscout's sandbox:
    /// <c>scaled</c>, <c>delta</c>, the display lines and <c>bwp</c>. A <c>mgdl</c>, <c>mean</c>, <c>last</c>,
    /// <c>absolute</c> or <c>mean5MinsAgo</c> is mg/dL on every site.
    /// </summary>
    private readonly record struct GlucoseScale(bool Mmol)
    {
        public string Label => Mmol ? "mmol/L" : "mg/dl";

        public string Units => Mmol ? GlucoseUnitDefaults.Mmol : GlucoseUnitDefaults.MgDl;

        /// <summary><c>scaleMgdl</c>.</summary>
        public double Number(double mgdl) => Mmol ? LegacyMmol.FromMgdl(mgdl) : mgdl;

        /// <summary>What <c>scaleEntry</c> leaves on a reading: text with one decimal in mmol/L, and a number in mg/dL.</summary>
        public object OnReading(double mgdl) => Mmol ? LegacyMmol.FormatMgdl(mgdl) : mgdl;

        /// <summary>
        /// A sensitivity in the units of the site. The tenth it was uploaded as when it is a stored one, which is a
        /// whole mg/dL; one that a percentage changed is no tenth, and is not rounded.
        /// </summary>
        public double Sensitivity(double mgdl)
        {
            if (!Mmol)
                return mgdl;
            var uploaded = ProfileDecomposer.FromMgdl(mgdl, Units);
            return Math.Round(uploaded * GlucoseConstants.MgdlPerMmol).Equals(mgdl) ? uploaded : mgdl / GlucoseConstants.MgdlPerMmol;
        }

        /// <summary><c>roundBGToDisplayFormat</c>.</summary>
        public double Rounded(double scaled) => Mmol ? LegacyMmol.RoundToTenth(scaled) : Math.Floor(scaled + 0.5);
    }

    private static Dictionary<string, object?> BucketProperties(BgNowBucket bucket, GlucoseScale scale)
    {
        foreach (var entry in bucket.Entries)
            entry.Scaled = scale.OnReading(entry.GlucoseMgdl());

        var result = new Dictionary<string, object?> { ["sgvs"] = bucket.Entries };

        if (bucket.Last != null)
        {
            result["mean"] = bucket.Mean!.Value;
            result["last"] = bucket.Last.GlucoseMgdl();
            result["mills"] = bucket.Last.Mills;
        }

        if (bucket.Errors.Count > 0)
            result["errors"] = bucket.Errors;

        return result;
    }

    /// <summary>
    /// Set delta properties showing glucose change between the two most recent 5 minute buckets
    /// </summary>
    private void SetDeltaProperties(
        Dictionary<string, object> properties, DData ddata, IReadOnlyList<BgNowBucket> buckets, GlucoseScale scale)
    {
        if (ddata.Sgvs == null)
            return;

        var bucketDelta = DirectionService.CalculateBucketDelta(
            buckets,
            scale.Units
        );
        if (bucketDelta == null)
            return;

        var deltaInfo = bucketDelta.Info;
        properties["delta"] = new Dictionary<string, object>
        {
            ["display"] = deltaInfo.Display ?? "",
            ["mgdl"] = deltaInfo.Mgdl ?? 0,
            ["scaled"] = deltaInfo.Scaled ?? 0,
            ["interpolated"] = deltaInfo.Interpolated,
            ["absolute"] = deltaInfo.Absolute,
            ["elapsedMins"] = deltaInfo.ElapsedMins ?? 0,
            ["mean5MinsAgo"] = deltaInfo.Mean5MinsAgo ?? 0,
            ["previous"] = BucketProperties(bucketDelta.Previous, scale),
            ["times"] = deltaInfo.Times,
        };
    }

    /// <summary>
    /// Set direction properties showing trend - exact legacy algorithm
    /// </summary>
    private void SetDirectionProperties(Dictionary<string, object> properties, DData ddata, long now)
    {
        var currentEntry = ddata.Sgvs?.Where(s => s.Mills <= now + DeviceClockSkew.ToleranceMs).MaxBy(s => s.Mills);
        if (currentEntry == null || !BwpSandbox.IsCurrent(currentEntry, now))
            return;

        // Use the DirectionService for exact legacy direction calculation
        var directionInfo = DirectionService.GetDirectionInfo(currentEntry);

        var direction = new Dictionary<string, object?>
        {
            ["display"] = null,
            ["label"] = directionInfo.Label,
            ["entity"] = directionInfo.Entity,
        };
        // Nightscout's direction.js normalizes the spelling of a direction it knows and sends any other as uploaded.
        if (!string.IsNullOrEmpty(currentEntry.Direction))
            direction["value"] = DirectionExtensions.TryParse(currentEntry.Direction, out var known)
                ? known.ToWireString()
                : currentEntry.Direction;
        properties["direction"] = direction;
    }

    private async Task<IobCobReading?> ReadIobCobAsync(long now, CancellationToken cancellationToken)
    {
        try
        {
            return await _iobCobReader.ReadFreshTotalAsync(now, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error reading IOB and COB; leaving both properties out");
            return null;
        }
    }

    /// <summary>
    /// The <c>source</c> of <paramref name="iob"/>. Nightscout names a pump's IOB <c>MM Connect</c> when its status has
    /// a <c>connect</c> object, which is stored apart from the pump snapshot.
    /// </summary>
    private async Task<string> IobSourceAsync(IobResult iob, CancellationToken ct)
    {
        if (iob is { ReportedByDevice: true, Source: DeviceReading.PumpName, DeviceCorrelationId: { } status }
            && (await _statusExtras.GetByCorrelationIdsAsync([status], ct)).Any(e => e.Extras?.ContainsKey("connect") == true))
            return "MM Connect";

        return iob.Source ?? "Care Portal";
    }

    /// <summary>
    /// Set IOB (Insulin on Board) properties. Emitted even with no insulin on board: legacy
    /// clients treat a missing <c>iob</c> as "server doesn't support it" rather than "zero".
    /// </summary>
    private static void SetIobProperties(
        Dictionary<string, object> properties, IobResult iobResult, string source, DData ddata, long now,
        bool lacksHiddenInsulin)
    {
        var lastBolus = iobResult.LastBolus;

        // NIGHTSCOUT-COMPAT: Nightscout derives iob and activity from boluses alone. Here both
        // include the net basal IOB of temp basals, as the chart does, so they can go negative.
        var iob = new Dictionary<string, object?>
        {
            ["iob"] = iobResult.Iob,
            ["display"] = iobResult.Display,
            ["displayLine"] = iobResult.DisplayLine,
            ["timestamp"] = now,
            ["source"] = source,
            // Nightscout's iob.js gives NaN, sent as null, where the activity is unknown.
            ["activity"] = iobResult.ReportedByDevice ? iobResult.DeviceActivity : iobResult.Activity,
            ["lastBolus"] = lastBolus is null
                ? null
                : ChartedTreatment(ddata, lastBolus, t => t.Mills == lastBolus.Mills && t.Insulin == lastBolus.Insulin),
        };
        if (!lacksHiddenInsulin)
            iob["treatmentIob"] = iobResult.TreatmentIob ?? 0;
        if (!iobResult.ReportedByDevice)
        {
            // Legacy calcTotal reports zeros rather than nulls for the numeric parts.
            iob["basalIob"] = iobResult.BasalIob ?? 0;
        }
        else
        {
            if (iobResult.Device is { } device)
                iob["device"] = device;
            iob["mills"] = iobResult.Mills;
            if (iobResult.DeviceBasaliob is { } deviceBasaliob)
                iob["basaliob"] = deviceBasaliob;
        }

        properties["iob"] = iob;
    }

    /// <summary>
    /// Set COB (Carbs on Board) properties, emitted even with no carbs on board, as IOB is.
    /// </summary>
    private static void SetCobProperties(
        Dictionary<string, object> properties, CobResult cobResult, double? carbsHr, DData ddata, long now,
        double? treatmentCob)
    {
        var cob = CobDetail(cobResult, carbsHr, ddata);
        cob["cob"] = cobResult.Cob;
        cob["display"] = cobResult.Display;
        cob["displayLine"] = cobResult.DisplayLine;
        cob["timestamp"] = now;
        cob["source"] = cobResult.Source ?? "Care Portal";
        cob["activity"] = null;
        if (cobResult.ReportedByDevice)
        {
            if (cobResult.Device is { } device)
                cob["device"] = device;
            cob["mills"] = cobResult.Mills;
        }
        if (treatmentCob is not null)
            cob["treatmentCOB"] = treatmentCob;

        properties["cob"] = cob;
    }

    /// <summary>Whether the profile gives both a sensitivity and a carb ratio at <paramref name="now"/>.</summary>
    private async Task<bool> HasCobProfileAsync(long now, CancellationToken ct) =>
        await _sensitivity.FindSensitivityAsync(now, null, ct) is not (null or 0)
        && await _carbRatio.GetCarbRatioAsync(now, null, ct) is not (null or 0);

    /// <summary>
    /// What Nightscout's <c>cobTotal</c> sends as <c>treatmentCOB</c> beside a current device COB: the COB
    /// calculated from the treatments, when the profile and the treatments allow one and it is not zero.
    /// </summary>
    private async Task<double?> TreatmentCobAsync(
        IobCobReading iobCob, DData ddata, long now, CancellationToken ct)
    {
        if (ddata.Treatments.Count == 0 || !await HasCobProfileAsync(now, ct))
            return null;

        var inputs = iobCob.Inputs;
        var calculated = inputs.Whole(await _cobCalculator.CalculateFromTreatmentsAsync(
            inputs.CarbIntakes, inputs.Boluses, inputs.TempBasals, inputs.Suspensions, now, ct: ct));
        return calculated is { Cob: var cob } && cob != 0 && !double.IsNaN(cob) ? cob : null;
    }

    /// <summary>
    /// The absorption rate Nightscout's <c>carbs_hr</c> shows beside a COB with no carbs, which the
    /// calculator leaves unread; null for a device-reported COB, which has no decay fields.
    /// </summary>
    private async Task<double?> CarbsPerHourAsync(CobResult cob, long now, CancellationToken ct)
    {
        if (cob.IsDecaying is null)
            return null;
        if (cob.CarbsHr is { } carbsHr)
            return carbsHr;
        return await _therapySettings.GetCarbAbsorptionRateAsync(now, null, ct);
    }

    /// <summary>
    /// The decay fields of Nightscout's <c>cob.fromTreatments</c>, none of which a device-reported
    /// COB has.
    /// </summary>
    private static Dictionary<string, object?> CobDetail(CobResult cobResult, double? carbsHr, DData ddata)
    {
        var detail = new Dictionary<string, object?>();
        if (cobResult.IsDecaying is not { } isDecaying)
            return detail;

        var decayedBy = cobResult.DecayedBy ?? 0;
        detail["decayedBy"] = decayedBy > 0
            ? IsoTimestamp.Format(DateTimeOffset.FromUnixTimeMilliseconds(decayedBy))
            : 0;
        detail["isDecaying"] = isDecaying;
        // With no carbs_hr Nightscout's carbs_hr is undefined, which JSON leaves out, and its carb impact is NaN, sent as null.
        if (carbsHr is not null)
            detail["carbs_hr"] = carbsHr;
        detail["rawCarbImpact"] = carbsHr is null ? null : cobResult.RawCarbImpact ?? 0;
        var lastCarbs = cobResult.LastCarbs;
        detail["lastCarbs"] = lastCarbs is null
            ? null
            : ChartedTreatment(ddata, lastCarbs, t => t.Mills == lastCarbs.Mills && t.Carbs == lastCarbs.Carbs);

        return detail;
    }

    private static readonly JsonSerializerOptions ChartedTreatmentJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new FiniteDoubleConverter() },
    };

    /// <summary>
    /// The legacy treatment behind <paramref name="record"/>, carrying the <c>mgdl</c> Nightscout's
    /// data loader gives a treatment without a glucose (<see cref="GlucoseCurve"/>).
    /// </summary>
    private static JsonObject? ChartedTreatment(
        DData ddata, IV4Record record, Func<Treatment, bool> sameRecord)
    {
        var treatment =
            ddata.Treatments.FirstOrDefault(t =>
                t.Id == record.Id.ToString() || (record.LegacyId is not null && t.Id == record.LegacyId))
            ?? ddata.Treatments.FirstOrDefault(sameRecord);
        if (treatment is null)
            return null;

        var node = JsonSerializer.SerializeToNode(treatment, ChartedTreatmentJson)!.AsObject();
        if (treatment.Glucose is null)
            node["mgdl"] = new GlucoseCurve(ddata.Sgvs).MgdlAt(treatment.Mills);

        return node;
    }

    /// <summary>
    /// Set device status properties
    /// </summary>
    private void SetDeviceStatusProperties(Dictionary<string, object> properties, DData ddata)
    {
        var latestDeviceStatus = ddata
            .DeviceStatus?.OrderByDescending(d => d.Mills)
            .FirstOrDefault();
        if (latestDeviceStatus == null)
            return;

        properties["devicestatus"] = new Dictionary<string, object?>
        {
            ["device"] = latestDeviceStatus.Device ?? "unknown",
            ["mills"] = latestDeviceStatus.Mills,
            ["uploaderBattery"] = latestDeviceStatus.Uploader?.Battery,
            ["created_at"] = latestDeviceStatus.CreatedAt,
        };
    }

    private static readonly string[] DeviceStatusPluginProperties = ["pump", "loop", "openaps"];

    /// <summary>
    /// Sets <c>pump</c>, <c>loop</c> and <c>openaps</c>. Nightscout offers all three on every
    /// request, and the pump status carries the stamps the other two leave, so all three are
    /// built whenever one is asked for.
    /// </summary>
    private void SetDeviceStatusPluginProperties(
        Dictionary<string, object> properties, DData ddata, long now, IReadOnlyCollection<string>? requested)
    {
        var wanted = DeviceStatusPluginProperties
            .Where(name => requested == null || requested.Contains(name))
            .ToList();
        if (wanted.Count == 0)
            return;

        try
        {
            var offline = _openAps.FindOfflineMarker(
                ddata.Treatments ?? [], now.ToUtcDateTime()) is not null;
            var built = DeviceStatusProperties.Build(ddata.DeviceStatus ?? [], now, new PumpPreferences(), offline);
            var byName = new Dictionary<string, object>
            {
                ["pump"] = built.Pump,
                ["loop"] = built.Loop,
                ["openaps"] = built.OpenAps,
            };
            foreach (var name in wanted)
                properties[name] = byName[name];
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting pump, loop and openaps properties");
        }
    }

    /// <summary>
    /// Set AR2 prediction properties with full 1:1 legacy compatibility
    /// </summary>
    private async Task SetAr2PropertiesAsync(
        Dictionary<string, object> properties, DData ddata, GlucoseScale scale)
    {
        try
        {
            var bgNowProperties = properties.GetValueOrDefault("bgnow") as Dictionary<string, object> ?? [];
            var deltaProperties = properties.GetValueOrDefault("delta") as Dictionary<string, object> ?? [];

            // Get settings for thresholds (use defaults if not available)
            var settings = new Dictionary<string, object>
            {
                ["bgTargetTop"] = ApplicationConstants.Web.Thresholds.BgTargetTop,
                ["bgTargetBottom"] = ApplicationConstants.Web.Thresholds.BgTargetBottom,
                ["alarmHigh"] = true,
                ["alarmLow"] = true,
                ["units"] = scale.Units,
            };

            // Calculate AR2 forecast using the full algorithm
            var ar2Properties = await _ar2Service.CalculateForecastAsync(
                ddata,
                bgNowProperties,
                deltaProperties,
                settings
            );

            // Convert to legacy-compatible format
            var ar2Dict = new Dictionary<string, object>();

            if (ar2Properties.Forecast != null)
            {
                ar2Dict["forecast"] = new Dictionary<string, object>
                {
                    ["predicted"] = ar2Properties
                        .Forecast.Predicted.Select(p => new
                        {
                            mills = p.Mills,
                            mgdl = p.Mgdl,
                            color = p.Color,
                            scaled = scale.OnReading(p.Mgdl),
                        })
                        .ToArray(),
                    ["avgLoss"] = ar2Properties.Forecast.AvgLoss,
                };
            }

            if (ar2Properties.Level is { } level)
            {
                ar2Dict["level"] = level;
                ar2Dict["eventName"] = ar2Properties.EventName ?? "";
            }

            if (!string.IsNullOrEmpty(ar2Properties.DisplayLine))
                ar2Dict["displayLine"] = ar2Properties.DisplayLine;

            properties["ar2"] = ar2Dict;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to calculate AR2 properties");
            // Don't add AR2 properties if calculation fails
        }
    }

    /// <summary>
    /// Set raw BG properties
    /// </summary>
    private void SetRawBgProperties(Dictionary<string, object> properties, DData ddata, GlucoseScale scale)
    {
        // Look for raw glucose data in entries
        var rawEntry = ddata
            .Sgvs?.OrderByDescending(s => s.Mills)
            .FirstOrDefault(s => s.Noise.HasValue);
        if (rawEntry == null)
            return;

        var mgdlValue = rawEntry.GlucoseMgdl();

        properties["rawbg"] = new Dictionary<string, object?>
        {
            ["mgdl"] = mgdlValue,
            ["noise"] = rawEntry.Noise,
            ["displayLine"] = string.Create(CultureInfo.InvariantCulture, $"Raw BG: {scale.Number(mgdlValue)} {scale.Label}"),
        };
    }

    private void SetBatteryProperties(Dictionary<string, object> properties, DData ddata) =>
        properties["upbat"] = UploaderBatteryProperty.Build(
            ddata.DeviceStatus ?? [], _time.GetUtcNow().ToUnixTimeMilliseconds());

    /// <summary>
    /// Set the legacy device-age plugin properties: cannula (cage), sensor (sage),
    /// insulin (iage) and pump battery (bage) age.
    /// </summary>
    private async Task SetDeviceAgePropertiesAsync(
        Dictionary<string, object> properties,
        CancellationToken cancellationToken
    )
    {
        try
        {
            // Thresholds/display are per-plugin settings in legacy Nightscout; the
            // properties endpoint reports the service defaults.
            var prefs = new DeviceAgePreferences();
            var daysPrefs = new DeviceAgePreferences { Display = "days" };

            // The sage plugin always shows days and hours.
            var sensor = await _deviceAgeService.GetSensorAgeAsync(daysPrefs, ct: cancellationToken);

            properties["cage"] = ToAgeDictionary(
                await _deviceAgeService.GetCannulaAgeAsync(prefs, ct: cancellationToken));
            properties["sage"] = new Dictionary<string, object?>
            {
                [TreatmentTypes.SensorStart] = ToSensorDictionary(sensor.SensorStart, sensor.Min == TreatmentTypes.SensorStart),
                [TreatmentTypes.SensorChange] = ToSensorDictionary(sensor.SensorChange, sensor.Min == TreatmentTypes.SensorChange),
                ["min"] = sensor.Min,
            };
            properties["iage"] = ToAgeDictionary(
                await _deviceAgeService.GetInsulinAgeAsync(daysPrefs, ct: cancellationToken));
            properties["bage"] = ToAgeDictionary(
                await _deviceAgeService.GetBatteryAgeAsync(daysPrefs, ct: cancellationToken));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error setting device age properties");
            // Don't throw, just skip setting device age properties
        }
    }

    /// <summary>
    /// Projects a <see cref="DeviceAgeInfo"/> into a dictionary so every field reaches the
    /// wire. The Nightscout response filter serializes with
    /// <see cref="System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault"/>,
    /// which drops zero/false properties off typed objects — that would hide
    /// <c>age</c>/<c>days</c>/<c>level</c> exactly when a site was just changed, and never
    /// emit <c>found: false</c>. Dictionary values are exempt from that condition.
    /// </summary>
    private static Dictionary<string, object?> ToAgeDictionary(DeviceAgeInfo age)
    {
        if (!age.Found)
        {
            return new()
            {
                ["found"] = false,
                ["age"] = 0,
                ["treatmentDate"] = null,
                ["checkForAlert"] = false,
                ["level"] = age.Level,
                // Nightscout's trailing space.
                ["display"] = "n/a ",
            };
        }

        var result = AgeFields(age);
        result["checkForAlert"] = false;
        result["level"] = age.Level;
        result["display"] = age.Display;
        if (age.Notification is not null)
            result["notification"] = age.Notification;
        return result;
    }

    /// <summary>
    /// Projects one sage entry. Nightscout sets <c>level</c> and <c>notification</c> only on the
    /// entry named by <c>min</c>, and gives an entry with no event no other field but the <c>display</c> of the
    /// one named by <c>min</c>. A start that a later change replaced is not <c>found</c>, and keeps its age fields.
    /// </summary>
    private static Dictionary<string, object?> ToSensorDictionary(DeviceAgeInfo age, bool isMin)
    {
        var dated = age.TreatmentDate is not null;
        var result = dated ? AgeFields(age) : new Dictionary<string, object?> { ["found"] = false };
        if (dated)
        {
            result["display"] = age.Display;
            result["displayLong"] = age.Age >= 24
                ? $"{age.Days} days {age.Hours} hours"
                : $"{age.Hours} hours";
        }

        if (!isMin)
            return result;

        if (!age.Found)
        {
            // Nightscout's trailing space.
            result["display"] = "n/a ";
        }

        result["level"] = age.Level;
        if (age.Notification is not null)
            result["notification"] = age.Notification;
        return result;
    }

    private static Dictionary<string, object?> AgeFields(DeviceAgeInfo age)
    {
        var fields = new Dictionary<string, object?>
        {
            ["found"] = age.Found,
            ["treatmentDate"] = age.TreatmentDate,
            ["age"] = age.Age,
            ["days"] = age.Days,
            ["hours"] = age.Hours,
            ["minFractions"] = age.MinFractions,
        };
        if (age.Notes is not null)
            fields["notes"] = age.Notes;
        return fields;
    }

    /// <summary>
    /// Set profile properties
    /// </summary>
    private void SetProfileProperties(Dictionary<string, object> properties, DData ddata)
    {
        var currentProfile = ddata.Profiles?.OrderByDescending(p => p.Mills).FirstOrDefault();
        if (currentProfile == null)
            return;

        properties["profile"] = new Dictionary<string, object?>
        {
            ["name"] = currentProfile.DefaultProfile ?? "Default",
            ["mills"] = currentProfile.Mills,
            ["created_at"] = currentProfile.CreatedAt,
        };
    }

    /// <summary>
    /// Nightscout's <c>profile.getTempBasal</c> now, from the schedule the active profile reads (see
    /// <see cref="IBasalRateResolver"/>); null when none is in force or it is 0, as <c>basalprofile.js</c> offers no
    /// <c>basal</c> then.
    /// </summary>
    private async Task<TempBasalResult?> CurrentTempBasalAsync(
        DData ddata, long now, CancellationToken cancellationToken)
    {
        try
        {
            return await _basalRates.GetBasalRateAsync(now, ct: cancellationToken) is { } basal and not 0
                ? CalculateTempBasal(now, basal, ddata.Treatments ?? new List<Treatment>())
                : null;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogError(ex, "Error calculating the current temp basal");
            return null;
        }
    }

    /// <summary>
    /// Set basal properties - exact 1:1 match with legacy basalprofile.js
    /// Provides current basal rate information including temp basal and combo bolus treatments
    /// </summary>
    private static void SetBasalProperties(Dictionary<string, object> properties, TempBasalResult tempBasalResult)
    {
        // Build temp markers like legacy: T for temp basal, C for combo bolus
        var tempMark = "";
        tempMark += tempBasalResult.Treatment != null ? "T" : "";
        tempMark += tempBasalResult.ComboBolusTreatment != null ? "C" : "";
        tempMark += !string.IsNullOrEmpty(tempMark) ? ": " : "";

        properties["basal"] = new Dictionary<string, object>
        {
            ["display"] = $"{tempMark}{tempBasalResult.TotalBasal:F3}U",
            ["current"] = new Dictionary<string, object>
            {
                ["basal"] = tempBasalResult.Basal,
                ["treatment"] = tempBasalResult.Treatment ?? (object)null!,
                ["combobolustreatment"] = tempBasalResult.ComboBolusTreatment ?? (object)null!,
                ["tempbasal"] = tempBasalResult.TempBasal,
                ["combobolusbasal"] = tempBasalResult.ComboBolusBasal,
                ["totalbasal"] = tempBasalResult.TotalBasal,
            },
        };
    }

    /// <summary>
    /// Sets <c>bwp</c> as <c>boluswizardpreview.js</c> does. With an error Nightscout builds the "0"
    /// display fields before it returns; Nocturne sends only the totals, the reading and the errors.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: the glucose fields (<c>scaledSGV</c>, <c>effect</c>, <c>outcome</c>, their displays and
    /// <c>aimTarget</c>) are in the units of the site. The estimate and <c>belowLowTarget</c> are worked out in mg/dL,
    /// where Nightscout takes the reading rounded to those units, so on a mmol/L site they can differ a little.
    /// <para>
    /// NIGHTSCOUT-COMPAT: on a bolus wizard error Nightscout sends the display fields (<c>bolusEstimateDisplay</c>,
    /// <c>outcomeDisplay</c>, <c>displayIOB</c>, <c>effectDisplay</c>) as "0" and <c>displayLine</c> as "BWP: 0U". Nocturne
    /// omits them, so a client cannot show a zero dose as a result of a wizard that could not calculate.
    /// </para>
    /// </remarks>
    private async Task SetBwpPropertiesAsync(
        Dictionary<string, object> properties,
        DData ddata,
        IobCobReading? iobCob,
        TempBasalResult? tempBasal,
        long now,
        GlucoseScale scale,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _bolusWizardPreview.ReadAsync(
                ddata.Sgvs?.MaxBy(s => s.Mills),
                iobCob,
                tempBasal?.Basal ?? 0,
                now,
                cancellationToken);
            var effect = scale.Mmol ? result.Iob * scale.Sensitivity(result.Sensitivity) : result.Effect;
            var outcome = scale.Mmol && result.Errors is not { Count: > 0 } && result.ScaledSGV is { } reading
                ? scale.Number(reading) - effect
                : result.Outcome;
            var bwp = new Dictionary<string, object>
            {
                ["effect"] = effect,
                ["outcome"] = outcome,
                ["bolusEstimate"] = result.BolusEstimate,
            };
            if (result.ScaledSGV is { } scaled)
                bwp["scaledSGV"] = scale.Number(scaled);

            if (result.Errors is { Count: > 0 } errors)
            {
                // NIGHTSCOUT-COMPAT: the display fields are omitted; see the remarks.
                bwp["errors"] = errors;
                properties["bwp"] = bwp;
                return;
            }

            bwp["iob"] = result.Iob;
            bwp["belowLowTarget"] = result.BelowLowTarget;
            bwp["bolusEstimateDisplay"] = result.BolusEstimateDisplay;
            bwp["outcomeDisplay"] = scale.Rounded(outcome);
            bwp["displayIOB"] = result.DisplayIOB;
            bwp["effectDisplay"] = scale.Rounded(effect);
            bwp["displayLine"] = result.DisplayLine;
            if (result.AimTarget is { } aimTarget)
            {
                bwp["aimTarget"] = ProfileDecomposer.FromMgdl(aimTarget, scale.Units);
                bwp["aimTargetString"] = result.AimTargetString!;
            }
            if (result.RecentCarbs is { } carbs
                && ChartedTreatment(ddata, carbs, t => t.Mills == carbs.Mills && t.Carbs == carbs.Carbs) is { } treatment)
                bwp["recentCarbs"] = treatment;
            if (result.TempBasalAdjustment is { } adjustment)
            {
                bwp["tempBasalAdjustment"] = new Dictionary<string, object>
                {
                    ["thirtymin"] = adjustment.ThirtyMin,
                    ["onehour"] = adjustment.OneHour,
                };
            }

            properties["bwp"] = bwp;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error setting bwp properties");
        }
    }

    /// <summary>
    /// Calculate temp basal result - matches legacy profile.getTempBasal() logic exactly
    /// </summary>
    private TempBasalResult CalculateTempBasal(long time, double basal, List<Treatment> treatments)
    {
        var result = new TempBasalResult();

        result.Basal = basal;
        result.TempBasal = result.Basal;
        result.TotalBasal = result.Basal;

        // Find active temp basal treatment - exact legacy search logic
        var tempBasalTreatment = treatments
            .Where(t =>
                !string.IsNullOrEmpty(t.EventType)
                && t.EventType.Equals(TreatmentTypes.TempBasal, StringComparison.OrdinalIgnoreCase)
                && t.Mills <= time
                && t.LengthInMilliseconds > time - t.Mills
            )
            .OrderByDescending(t => t.Mills)
            .FirstOrDefault();

        if (tempBasalTreatment != null)
        {
            result.Treatment = tempBasalTreatment;

            if (tempBasalTreatment.Absolute is { } absolute)
                result.TempBasal = absolute;
            else if (tempBasalTreatment.Percent is { } percent and not 0)
                result.TempBasal = Nocturne.Core.Models.V4.TempBasal.RateRelativeTo(result.Basal, percent);

            result.TotalBasal = result.TempBasal;
        }

        // Find active combo bolus treatment - exact legacy search logic
        var comboBolusTreatment = treatments
            .Where(t =>
                !string.IsNullOrEmpty(t.EventType)
                && t.EventType.Equals(TreatmentTypes.ComboBolus, StringComparison.OrdinalIgnoreCase)
                && t.Mills <= time
                && t.LengthInMilliseconds > time - t.Mills
            )
            .OrderByDescending(t => t.Mills)
            .FirstOrDefault();

        if (comboBolusTreatment != null)
        {
            result.ComboBolusTreatment = comboBolusTreatment;

            // Add combo bolus basal component - exact legacy logic
            if (comboBolusTreatment.SetRelative is { } relative)
            {
                result.ComboBolusBasal = relative;
                result.TotalBasal += result.ComboBolusBasal;
            }
        }

        return result;
    }

    /// <summary>
    /// Set database size properties
    /// </summary>
    private void SetDbSizeProperties(Dictionary<string, object> properties, DData ddata)
    {
        var dbStats = ddata.DbStats;
        if (dbStats == null)
            return;

        var totalSize = dbStats.DataSize + dbStats.IndexSize;
        var percentage = totalSize > 0 ? (int)(totalSize * 100.0 / _dbSize.MaxBytes) : 0;

        const double bytesPerMiB = 1024.0 * 1024.0;
        var totalMiB = totalSize / bytesPerMiB;
        var maxMiB = (double)Math.Max(_dbSize.MaxMiB, 1);
        var (status, level) =
            totalMiB >= Math.Floor(0.75 * maxMiB) ? ("urgent", DeviceAgeLevel.Urgent)
            : totalMiB >= Math.Floor(0.60 * maxMiB) ? ("warn", DeviceAgeLevel.Warn)
            : ("current", DeviceAgeLevel.Info);

        properties["dbsize"] = new Dictionary<string, object>
        {
            ["size"] = totalSize,
            ["percentage"] = percentage,
            ["display"] = $"{percentage}%",
            ["status"] = status,
            ["dataPercentage"] = percentage,
            ["totalDataSize"] = totalMiB,
            ["notificationLevel"] = level,
            ["details"] = new Dictionary<string, object>
            {
                ["dataSize"] = ScaledRounding.Round(totalMiB, 2, MidpointRounding.AwayFromZero),
                ["maxSize"] = maxMiB,
            },
        };
    }

    /// <summary>
    /// Set runtime state properties
    /// </summary>
    private void SetRuntimeStateProperties(Dictionary<string, object> properties)
    {
        properties["runtimestate"] = new Dictionary<string, object> { ["state"] = "loaded" };
    }
}
