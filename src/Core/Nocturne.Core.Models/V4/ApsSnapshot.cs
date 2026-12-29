using System.Text.Json;
using System.Text.Json.Serialization;
using NJsonSchema.Annotations;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Normalized APS algorithm snapshot extracted from a legacy <see cref="DeviceStatus"/> record.
/// Captures the common fields across OpenAPS/AAPS/Trio and Loop systems.
/// System-specific algorithm details are preserved in JSON blobs.
/// </summary>
/// <remarks>
/// <para>
/// A single legacy <see cref="DeviceStatus"/> is decomposed into up to three V4 records:
/// an <see cref="ApsSnapshot"/>, a <see cref="PumpSnapshot"/>, and an <see cref="UploaderSnapshot"/>,
/// all sharing the same <see cref="IV4Record.CorrelationId"/>.
/// </para>
/// <para>
/// Prediction curves (<see cref="PredictedDefaultJson"/>, <see cref="PredictedIobJson"/>, etc.)
/// are stored as raw JSON arrays of glucose values. <see cref="PredictedStartTimestamp"/> marks
/// the time origin for these arrays; <see cref="PredictedStartMills"/> is its computed
/// Unix-millisecond equivalent.
/// </para>
/// </remarks>
/// <seealso cref="DeviceStatus"/>
/// <seealso cref="IV4Record"/>
/// <seealso cref="PumpSnapshot"/>
/// <seealso cref="UploaderSnapshot"/>
/// <seealso cref="AidAlgorithm"/>
/// <seealso cref="Bolus"/>
/// <seealso cref="TempBasal"/>
[JsonSchemaFlatten]
public class ApsSnapshot : V4RecordBase, IPatientDeviceLinked
{
    /// <summary>
    /// Foreign key to the <see cref="Device"/> table.
    /// </summary>
    public Guid? DeviceId { get; set; }

    /// <summary>
    /// Foreign key to the <see cref="PatientDevice"/> table.
    /// </summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Stable per-source identifier. Records matched on (DataSource, SyncIdentifier) are updated in
    /// place on re-upload instead of duplicated, so uploader retries are idempotent.
    /// </summary>
    public string? SyncIdentifier { get; set; }

    /// <seealso cref="V4.AidAlgorithm"/>
    public AidAlgorithm AidAlgorithm { get; set; }

    /// <summary>Total insulin on board</summary>
    public double? Iob { get; set; }

    public double? BasalIob { get; set; }

    public double? BolusIob { get; set; }

    /// <summary>Carbs on board</summary>
    public double? Cob { get; set; }

    /// <summary>Current blood glucose as seen by the algorithm</summary>
    public double? CurrentBg { get; set; }

    /// <summary>
    /// The side of the sensor's range the reading behind <see cref="CurrentBg"/> was past, so the algorithm dosed from
    /// a stand-in (<see cref="SensorRangeSide"/>). Not stored: the API finds the reading when it returns the snapshot,
    /// for a caller that can read glucose. Null when the reading was measured or is not found.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SensorRangeSide? CurrentBgOutsideSensorRange { get; set; }

    /// <summary>
    /// True when <see cref="EventualBg"/> and the prediction curves rest on such a reading, so they are only an
    /// estimate. Filled as <see cref="CurrentBgOutsideSensorRange"/> is.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ForecastIsEstimate { get; set; }

    /// <summary>Predicted eventual BG if no further action</summary>
    public double? EventualBg { get; set; }

    public double? TargetBg { get; set; }

    /// <summary>Recommended bolus (insulinReq for OpenAPS, recommendedBolus for Loop)</summary>
    public double? RecommendedBolus { get; set; }

    /// <summary>Autosens/dynamic ISF sensitivity ratio</summary>
    public double? SensitivityRatio { get; set; }

    /// <summary>Whether the algorithm's suggestion was enacted (confirmed by pump)</summary>
    public bool Enacted { get; set; }

    /// <summary>
    /// Whether the loop was closed at this cycle. Loop: the <c>loopSettings.dosingEnabled</c> in force,
    /// stamped by <c>IApsSnapshotRepository.StampLoopClosedLoopAsync</c>. Trio and AAPS: what the uploader
    /// reports of its mode (<see cref="OrefClosedLoop"/>), set from each upload; a snapshot labelled
    /// <c>OpenAps</c> reads the AAPS table too. Null where the system or mode is unknown.
    /// </summary>
    /// <remarks>
    /// Loop reports <see cref="Enacted"/> in open loop too, so for Loop it alone cannot tell the two apart.
    /// </remarks>
    public bool? ClosedLoop { get; set; }

    /// <summary>Enacted temp basal rate in U/hr</summary>
    public double? EnactedRate { get; set; }

    /// <summary>Enacted temp basal duration in minutes</summary>
    public int? EnactedDuration { get; set; }

    /// <summary>Enacted auto-bolus volume (SMB for OpenAPS, bolusVolume for Loop)</summary>
    public double? EnactedBolusVolume { get; set; }

    /// <summary>Full suggested/recommended JSON blob from the APS system</summary>
    public string? SuggestedJson { get; set; }

    /// <summary>Full enacted JSON blob from the APS system</summary>
    public string? EnactedJson { get; set; }

    /// <summary>
    /// The algorithm's own explanation of this decision: the <c>reason</c> of the suggestion, else of
    /// the enacted command. Null when neither carries one (Loop reports none).
    /// </summary>
    public string? Reason => ReadReason(SuggestedJson) ?? ReadReason(EnactedJson);

    private static string? ReadReason(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("reason", out var reason)
                && reason.ValueKind == JsonValueKind.String
                && reason.GetString() is { Length: > 0 } text
                ? text
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Default prediction curve (IOB for OpenAPS, values for Loop) as JSON array</summary>
    public string? PredictedDefaultJson { get; set; }

    /// <summary>IOB-only prediction curve (OpenAPS only) as JSON array</summary>
    public string? PredictedIobJson { get; set; }

    /// <summary>Zero-temp prediction curve (OpenAPS only) as JSON array</summary>
    public string? PredictedZtJson { get; set; }

    /// <summary>COB prediction curve (OpenAPS only) as JSON array</summary>
    public string? PredictedCobJson { get; set; }

    /// <summary>UAM prediction curve (OpenAPS only) as JSON array</summary>
    public string? PredictedUamJson { get; set; }

    /// <summary>Timestamp of prediction start as UTC DateTime</summary>
    public DateTime? PredictedStartTimestamp { get; set; }

    /// <summary>
    /// Timestamp of prediction start in Unix milliseconds, computed from <see cref="PredictedStartTimestamp"/>.
    /// Returns <c>null</c> when <see cref="PredictedStartTimestamp"/> is not set.
    /// </summary>
    public long? PredictedStartMills => PredictedStartTimestamp.HasValue ? PredictedStartTimestamp.Value.ToMills() : null;

    /// <summary>Full serialized Loop status object for round-trip fidelity.</summary>
    public string? LoopJson { get; set; }

    /// <summary>The override object Loop uploaded with the status, as it sent it. Null when it sent none.</summary>
    public string? OverrideJson { get; set; }

    /// <summary>Algorithm version string (e.g. Trio app version).</summary>
    public string? AidVersion { get; set; }
}
