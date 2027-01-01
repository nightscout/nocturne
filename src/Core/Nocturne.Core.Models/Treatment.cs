using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Attributes;
using Nocturne.Core.Models.Serializers;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Nightscout treatment entry with 1:1 legacy JavaScript compatibility.
/// Compatible with both the API and Connect projects.
/// </summary>
/// <remarks>
/// <para>Follows the mills-first timestamp pattern: <see cref="Mills"/> is computed from
/// <see cref="Created_at"/> if not explicitly set. <see cref="Created_at"/> is likewise
/// computed from Mills when not set.</para>
/// <para><see cref="Rate"/> derives from Insulin ÷ Duration and <see cref="Duration"/> from
/// Insulin ÷ Rate when not set, but for a dose sent with a temp basal (<see cref="InsulinIsDoseBesideTempBasal"/>);
/// <see cref="Insulin"/> is never derived from the other two (see its remarks). <see cref="Absolute"/> and <see cref="Amount"/> are synonyms for Rate and Insulin
/// respectively.</para>
/// </remarks>
/// <seealso cref="ProcessableDocumentBase"/>
/// <seealso cref="Entry"/>
/// <seealso cref="DeviceStatus"/>
/// <seealso cref="CalculationType"/>
public class Treatment : ProcessableDocumentBase
{
    /// <summary>
    /// MongoDB ObjectId
    /// </summary>
    [JsonPropertyName("_id")]
    [JsonConverter(typeof(ObjectIdJsonConverter))]
    public override string? Id { get => _id; set => _id = LegacyIdCase.Stored(value); }

    private string? _id;

    /// <summary>
    /// The legacy id the stored record is keyed by: the <c>_id</c>, <c>syncIdentifier</c> or
    /// content-derived id it was uploaded under. <see cref="Id"/> carries the id the record is served
    /// by, so this is the only place an upstream instance's own id for the record survives. Never on
    /// the wire.
    /// </summary>
    [JsonIgnore]
    public string? LegacyId { get => _legacyId; set => _legacyId = LegacyIdCase.Stored(value); }

    private string? _legacyId;

    /// <summary>
    /// The uuid of the stored record the treatment is served from, which <see cref="Id"/> does not
    /// carry once an update path re-keys it to the legacy id. Earlier write-backs sent some
    /// treatments upstream under its 24-hex prefix, so write-back looks for a copy under it. Never on
    /// the wire.
    /// </summary>
    [JsonIgnore]
    public Guid? RecordId { get; set; }

    /// <summary>
    /// The uuid of the stored carb intake a meal is served with, when <see cref="RecordId"/> is its bolus. Never on
    /// the wire.
    /// </summary>
    [JsonIgnore]
    public Guid? CarbsRecordId { get; set; }

    /// <summary>
    /// The uuids of the stored calculations and extended parts of the dose the treatment is served from, also of those
    /// it does not show, as it has the fields of one. None is a treatment of its own. Never on the wire.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<Guid> DosePartIds { get; set; } = [];

    /// <summary>
    /// Whether v3 clients are not told of the treatment: a loop app that recorded the dose keeps its own record. Never on
    /// the wire.
    /// </summary>
    [JsonIgnore]
    public bool WithheldFromLoops { get; set; }

    /// <summary>
    /// The duplicate group the treatment is served for, on a temp basal found by its id. Null on one with no copy, on
    /// every other treatment, and on those of a list. Never on the wire.
    /// </summary>
    [JsonIgnore]
    public TreatmentCopies? Copies { get; set; }

    /// <summary>The id of the record the treatment is read from, while <see cref="Id"/> names the whole duplicate group.</summary>
    public string? OwnId() =>
        Copies is { } copies && RecordId is { } record && copies.Ids.TryGetValue(record, out var own) ? own : Id;

    /// <summary>
    /// The carbs a meal is served with that were not sent in one document with its insulin: a person or another upload
    /// put the two together. Null for a meal sent as one. Never on the wire.
    /// </summary>
    [JsonIgnore]
    public V4.CarbIntake? CarbsSentApart { get; set; }

    /// <summary>
    /// For the carbs <see cref="PreBolusSplit"/> split off a meal, the meal's legacy id. Never on the wire.
    /// </summary>
    [JsonIgnore]
    public string? PreBolusMealId { get; set; }

    /// <summary>
    /// The time a meal was sent with, when <see cref="PreBolusSplit"/> moved it or its notes to its carbs: an
    /// announcement is made as it was sent. Never on the wire.
    /// </summary>
    [JsonIgnore]
    public long? MillsBeforeSplit { get; set; }

    /// <summary>The notes it was sent with, beside <see cref="MillsBeforeSplit"/>.</summary>
    [JsonIgnore]
    public string? NotesBeforeSplit { get; set; }

    /// <summary>
    /// V3 API identifier - alias for Id for Nightscout V3 compatibility.
    /// Nightscout V3 API returns both _id and identifier fields with the same value.
    /// </summary>
    [JsonPropertyName("identifier")]
    [JsonConverter(typeof(ObjectIdJsonConverter))]
    public string? Identifier => Id;

    /// <summary>A copy whose reference members, such as <see cref="AdditionalProperties"/>, are shared.</summary>
    public Treatment ShallowCopy() => (Treatment)MemberwiseClone();

    /// <summary>
    /// Server-modified timestamp for V3 compatibility.
    /// Falls back to Mills, which already resolves every other timestamp this document
    /// carries. See <see cref="V3Timestamps"/> for why it may never serialize as null.
    /// </summary>
    private long? _srvModified;

    [JsonPropertyName("srvModified")]
    public long? SrvModified
    {
        get => _srvModified ?? V3Timestamps.Resolve(Mills);
        set => _srvModified = value;
    }

    /// <summary>
    /// Server-created timestamp for V3 compatibility.
    /// </summary>
    private long? _srvCreated;

    [JsonPropertyName("srvCreated")]
    public long? SrvCreated
    {
        get => _srvCreated ?? V3Timestamps.Resolve(Mills);
        set => _srvCreated = value;
    }

    /// <summary>
    /// Event type (e.g., "Meal Bolus", "Correction Bolus", "BG Check")
    /// </summary>
    [JsonPropertyName("eventType")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? EventType { get; set; }

    [JsonPropertyName("reason")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Reason { get; set; }

    /// <summary>Where a "Site Change" or "Sensor Change" was placed; see <see cref="V4.SiteWire"/>.</summary>
    [JsonPropertyName("location")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Location { get; set; }

    /// <summary>Which way a "Site Change" or "Sensor Change" points; see <see cref="V4.SiteWire"/>.</summary>
    [JsonPropertyName("arrow")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Arrow { get; set; }

    [JsonPropertyName("glucose")]
    public double? Glucose { get; set; }

    /// <summary>
    /// Glucose type (e.g., "Finger", "Sensor")
    /// </summary>
    [JsonPropertyName("glucoseType")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? GlucoseType { get; set; }

    /// <summary>
    /// Carbohydrates in grams.
    /// Note: Nightscout V1 always includes this field even when null.
    /// </summary>
    [JsonPropertyName("carbs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public double? Carbs { get; set; }

    private double? _insulin;

    /// <summary>
    /// Insulin amount in units. Derives from Amount if null.
    /// </summary>
    /// <remarks>
    /// Never derived from <see cref="Rate"/> × <see cref="Duration"/>: that is what a temp basal
    /// delivers, not a dose, and AAPS classifies any served record carrying <c>insulin &gt; 0</c> as a
    /// bolus before it looks at <c>eventType</c> (nssdk TreatmentMapper.toTreatment), so a temp basal
    /// served with it comes back as a phantom bolus under the temp basal's identifier.
    /// </remarks>
    [JsonPropertyName("insulin")]
    public double? Insulin
    {
        get => _insulin ?? _amount;
        set => _insulin = value;
    }

    /// <summary>
    /// Whether <see cref="Insulin"/> stands in for an <c>amount</c> sent alone, which Nightscout counts as no insulin.
    /// </summary>
    [JsonIgnore]
    public bool InsulinIsAmount => _insulin is null && _amount is not null;

    /// <summary>
    /// Whether <see cref="Insulin"/> is a dose given beside this temp basal and not what the temp basal delivered. It is
    /// then stored as a bolus, so a rate or a length worked out from it would count it as basal too.
    /// </summary>
    [JsonIgnore]
    public bool InsulinIsDoseBesideTempBasal =>
        TreatmentTypes.IsTempBasal(EventType) && (HasDoseBeside || TreatmentFallbackKey.HoldsFood(this));

    /// <summary>Whether <see cref="Rate"/> or <see cref="Duration"/> of this temp basal is worked out from its insulin.</summary>
    [JsonIgnore]
    public bool DeliveryIsFromInsulin =>
        TreatmentTypes.IsTempBasal(EventType) && (Rate != (_rate ?? _absolute) || Duration != (_duration ?? 0));

    /// <summary>
    /// The doses the Nightscout document this was read from holds and this does not. Each reads as null here, as a
    /// dose the document leaves out does. Set by the reads of a Nightscout site alone; never on the wire.
    /// </summary>
    [JsonIgnore]
    public UnreadDoses UnreadDoses { get; set; }

    /// <summary>
    /// The dose fields a write sent as no number, by the name and with the value it sent
    /// (<see cref="UnreadDoseFields.KeepSent"/>), or null when there are none. For the rejected uploads alone, which show
    /// the owner what to enter by hand: never stored with the treatment, never on the wire, never in a log.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, JsonElement>? UnreadDosesAsSent { get; set; }

    /// <summary>The names of the dose fields that write sent and that were read, beside <see cref="UnreadDosesAsSent"/>.</summary>
    [JsonIgnore]
    public IReadOnlyCollection<string> ReadDosesAsSent { get; set; } = [];

    /// <summary>Whether that write named fields of a stored treatment to change, which this holds with the change in it.</summary>
    [JsonIgnore]
    public bool IsSentAsChange { get; set; }

    /// <summary>
    /// Protein content in grams
    /// </summary>
    [JsonPropertyName("protein")]
    // AAPS parses protein as an Int; a fractional value crashes its sync loop
    [JsonConverter(typeof(RoundedNullableDoubleConverter))]
    public double? Protein { get; set; }

    /// <summary>
    /// Fat content in grams
    /// </summary>
    [JsonPropertyName("fat")]
    // AAPS parses fat as an Int; a fractional value crashes its sync loop
    [JsonConverter(typeof(RoundedNullableDoubleConverter))]
    public double? Fat { get; set; }

    [JsonPropertyName("foodType")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? FoodType { get; set; }

    /// <summary>
    /// Units (e.g., "mg/dl", "mmol")
    /// </summary>
    [JsonPropertyName("units")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Units { get; set; }

    /// <summary>
    /// Time in milliseconds since the Unix epoch.
    /// </summary>
    [JsonPropertyName("mills")]
    public override long Mills
    {
        get => ResolveMills();
        set => _mills = value;
    }
    private long _mills;

    /// <summary>
    /// Resolves the event time in Unix milliseconds from the available timestamp fields, in
    /// precedence order: explicit <c>mills</c>, then <c>created_at</c>, then <c>eventTime</c>,
    /// then <c>timestamp</c>, then <c>date</c>. Some clients (e.g. xDrip4iOS) send only
    /// <c>eventTime</c> on certain treatments; without this fallback those records get stamped
    /// with the ingestion time, which is both wrong and defeats identity/dedup.
    /// </summary>
    private long ResolveMills()
    {
        if (_mills != 0)
            return _mills;

        if (TryParseIsoMills(_created_at, out var mills))
            return mills;
        if (TryParseIsoMills(EventTime, out mills))
            return mills;
        if (TryParseIsoMills(Timestamp, out mills))
            return mills;

        if (_date is { } date && (date > 0 || !RepresentableInstant.Holds(date)))
            return date;

        return 0;
    }

    /// <summary>Trio uploads overrides as Exercise treatments with the preset name in notes.</summary>
    public bool IsTrioExercise() =>
        TreatmentTypes.Is(EventType, TreatmentTypes.Exercise)
        && string.Equals(EnteredBy, "Trio", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseIsoMills(string? iso, out long mills)
    {
        mills = 0;
        if (UploaderTimestamp.TryParse(iso, out var parsed))
        {
            mills = parsed.ToUnixTimeMilliseconds();
            return true;
        }
        return false;
    }

    /// <summary>
    /// Created at timestamp as ISO string
    /// </summary>
    [JsonPropertyName("created_at")]
    public string? Created_at
    {
        get
        {
            if (string.IsNullOrEmpty(_created_at))
            {
                var mills = ResolveMills();
                if (mills > 0 && RepresentableInstant.Of(mills) is { } at)
                {
                    return IsoTimestamp.Format(at);
                }
            }
            return _created_at;
        }
        set => _created_at = value;
    }
    private string? _created_at;

    private double? _duration;

    /// <summary>
    /// Treatment duration in minutes.
    /// Calculates from Insulin / Rate if null, unless <see cref="InsulinIsDoseBesideTempBasal"/>, defaults to 0.
    /// Note: Nightscout V1 always includes this field (defaults to 0).
    /// </summary>
    [JsonIgnore]
    public double? Duration
    {
        // Nightscout returns 0 for duration when not set
        get => InsulinIsDoseBesideTempBasal || Insulin is not > 0 ? _duration ?? 0 : DurationWithAnyInsulin;
        set
        {
            if (value != _duration)
                DisownDuration();
            _duration = value;
            DurationIsUnread = false;
        }
    }

    /// <summary>
    /// The value with any insulin taken for what the temp basal delivered. Stored ids and fingerprints were hashed from
    /// it, so those hashes read it for a dose too (<see cref="InsulinIsDoseBesideTempBasal"/>).
    /// </summary>
    [JsonIgnore]
    public double? DurationWithAnyInsulin =>
        _duration ?? (Insulin is { } insulin && (_rate ?? _absolute) is > 0 and var rate ? insulin / rate * 60.0 : 0);

    /// <summary>True when a caller set <see cref="Duration"/> rather than it deriving from insulin and rate.</summary>
    [JsonIgnore]
    public bool HasSetDuration => _duration.HasValue;

    /// <summary>
    /// True when <see cref="Duration"/> was read back as the stored uploaded value, which is then served exactly as
    /// Nightscout serves it, fraction included, whoever reads it. Any other duration is computed here
    /// and serves whole: AAPS parses <c>duration</c> as a Long and throws on a fraction, so Nocturne
    /// adds none of its own. Code that sets <see cref="Duration"/> to another value clears it
    /// (<see cref="DisownDuration"/>).
    /// </summary>
    [JsonIgnore]
    public bool DurationIsUploaded { get; set; }

    /// <summary>
    /// True when a write sent <see cref="Duration"/> through <see cref="DurationOnWire"/>, so it is
    /// stored as uploaded. Code that sets <see cref="Duration"/> sends none. A sent duration serves whole
    /// until it is read back as <see cref="DurationIsUploaded"/>, so a record read from JSON and served
    /// again before it is stored adds no fraction.
    /// </summary>
    [JsonIgnore]
    public bool DurationIsSent { get; private set; }

    /// <summary>
    /// True when a write sent a <c>duration</c> that is there and is not a number. The length is unknown, not
    /// zero, and <see cref="Duration"/> keeps the value it held, so an edit does not change a stored one.
    /// </summary>
    [JsonIgnore]
    public bool DurationIsUnread { get; private set; }

    /// <summary>
    /// The wire form of <see cref="Duration"/>. Setting it is a write sending a duration
    /// (<see cref="DurationIsSent"/>); null derives it again, whatever was uploaded, and
    /// <see cref="double.NaN"/> is one that cannot be read (<see cref="DurationIsUnread"/>).
    /// </summary>
    [JsonPropertyName("duration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonConverter(typeof(UnreadableAsNaNConverter))]
    public double? DurationOnWire
    {
        get => Duration is { } minutes && !DurationIsUploaded ? Math.Round(minutes) : Duration;
        set
        {
            if (value is double.NaN)
            {
                DurationIsUnread = true;
                return;
            }

            Duration = value;
            DurationIsSent = value is not null;
        }
    }

    /// <summary>
    /// Takes <see cref="Duration"/> as one no uploader sent, so it is stored and served as Nocturne's own:
    /// a value code computed, or a connector's copy of another server's record, which is not the
    /// uploader's write.
    /// </summary>
    public void DisownDuration()
    {
        DurationIsSent = false;
        DurationIsUploaded = false;
    }

    /// <summary>
    /// Percent of temporary basal rate
    /// </summary>
    [JsonPropertyName("percent")]
    public double? Percent { get; set; }

    private double? _absolute;

    /// <summary>
    /// Absolute temporary basal rate.
    /// Returns Rate if this is null, unless <see cref="Percent"/> is set.
    /// </summary>
    /// <remarks>
    /// Nightscout takes a temp basal as absolute only when <c>absolute</c> is present, and otherwise
    /// applies <see cref="Percent"/> to the scheduled rate. AAPS sends a percent temp as
    /// <c>percent</c> plus its own conversion in <c>rate</c>, with no <c>absolute</c>.
    /// </remarks>
    [JsonIgnore]
    public double? Absolute
    {
        get => _absolute ?? (Percent is null ? Rate : null);
        set => _absolute = value;
    }

    /// <summary>The wire form of <see cref="Absolute"/>; see <see cref="RateOnWire"/>.</summary>
    [JsonPropertyName("absolute")]
    public double? AbsoluteOnWire
    {
        get => _absolute ?? (Percent is null ? RateOnWire : null);
        set => Absolute = value;
    }

    /// <summary>
    /// The U/h a temp basal delivers as Nocturne stores it, including a rate it resolved from
    /// <see cref="Percent"/>; null when unknown. Not served: a temp basal reads back with only the
    /// rate fields its upload carried.
    /// </summary>
    [JsonIgnore]
    public double? DeliveredRate { get; set; }

    [JsonPropertyName("notes")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Notes { get; set; }

    /// <summary>
    /// Who entered the treatment.
    /// Note: Nightscout V1 always includes this field even when null.
    /// </summary>
    [JsonPropertyName("enteredBy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? EnteredBy { get; set; }

    [JsonPropertyName("targetTop")]
    public double? TargetTop { get; set; }

    [JsonPropertyName("targetBottom")]
    public double? TargetBottom { get; set; }

    [JsonPropertyName("profile")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Profile { get; set; }

    /// <summary>
    /// Whether this entry was split from another
    /// </summary>
    [JsonPropertyName("split")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Split { get; set; }

    private long? _date;

    /// <summary>
    /// When this treatment was created (Unix milliseconds).
    /// Falls back to Mills — which already resolves <c>created_at</c>, <c>eventTime</c> and
    /// <c>timestamp</c> — so a broadcast treatment carries the same <c>date</c> the V3 REST
    /// layer projects. <see cref="ResolveMills"/> reads the backing field directly to avoid
    /// recursing back into this getter.
    /// </summary>
    [JsonPropertyName("date")]
    public long? Date
    {
        get => _date ?? V3Timestamps.Resolve(Mills);
        set => _date = value;
    }

    /// <summary>
    /// Carb time offset
    /// </summary>
    [JsonPropertyName("carbTime")]
    public int? CarbTime { get; set; }

    /// <summary>
    /// Bolus calculator values.
    /// Note: Nightscout V1 API does not include boluscalc when empty.
    /// </summary>
    [JsonPropertyName("boluscalc")]
    public Dictionary<string, object>? BolusCalc { get; set; }

    /// <summary>
    /// UTC offset in minutes.
    /// </summary>
    [JsonPropertyName("utcOffset")]
    public override int? UtcOffset { get; set; }

    /// <summary>
    /// Creation timestamp - alias for Created_at for API compatibility
    /// </summary>
    [JsonIgnore]
    public override string? CreatedAt
    {
        get => Created_at;
        set => Created_at = value;
    }

    private double? _rate;

    /// <summary>
    /// The <c>timestamp</c> exactly as uploaded, a JSON string or number, served back with the same
    /// JSON type as Nightscout does. AAPS's v1 client uploads a temporary target's as epoch
    /// milliseconds; LoopFollow reads <c>timestamp as? String ?? created_at</c>, so a number falls back
    /// to <c>created_at</c> while the same digits as a string fail its date parse.
    /// </summary>
    [JsonPropertyName("timestamp")]
    public JsonElement? RawTimestamp { get; set; }

    /// <summary>
    /// <see cref="RawTimestamp"/> as text: a string's value, or a number's or boolean's literal.
    /// Setting the text it already holds keeps the uploaded JSON type, so a property-by-property copy
    /// does not turn a number into a string.
    /// </summary>
    [JsonIgnore]
    public string? Timestamp
    {
        get => RawTimestamp switch
        {
            { ValueKind: JsonValueKind.String } s => s.GetString(),
            { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } v => v.GetRawText(),
            _ => null,
        };
        set
        {
            if (value != Timestamp)
                RawTimestamp = value is null ? null : JsonSerializer.SerializeToElement(value);
        }
    }

    /// <summary>
    /// Profile name that cut this treatment (used by duration processing)
    /// </summary>
    [JsonPropertyName("cuttedby")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? CuttedBy { get; set; }

    /// <summary>
    /// Profile name that this treatment cut (used by duration processing)
    /// </summary>
    [JsonPropertyName("cutting")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Cutting { get; set; }

    /// <summary>
    /// Event time as ISO string (used by Glooko connector)
    /// </summary>
    [JsonPropertyName("eventTime")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? EventTime { get; set; }

    /// <summary>
    /// Pre-bolus time in minutes (used by Glooko connector)
    /// </summary>
    [JsonPropertyName("preBolus")]
    // AAPS parses preBolus as an Int; a fractional value crashes its sync loop
    [JsonConverter(typeof(RoundedNullableDoubleConverter))]
    public double? PreBolus { get; set; }

    /// <summary>
    /// Basal rate (used for temp basal treatments).
    /// If not explicitly set, checks Absolute, or attempts to calculate from Insulin / (Duration/60), unless
    /// <see cref="InsulinIsDoseBesideTempBasal"/>. NIGHTSCOUT-COMPAT: Nightscout drops an insulin of 0, so it is no
    /// insulin here, not a delivery of nothing.
    /// Setting <see cref="double.NaN"/> marks one that cannot be read (<see cref="RateIsUnread"/>).
    /// </summary>
    [JsonIgnore]
    public double? Rate
    {
        get => InsulinIsDoseBesideTempBasal || Insulin is not > 0 ? _rate ?? _absolute : RateWithAnyInsulin;
        set
        {
            RateIsUnread = value is double.NaN;
            if (!RateIsUnread)
                _rate = value;
        }
    }

    /// <inheritdoc cref="DurationWithAnyInsulin"/>
    [JsonIgnore]
    public double? RateWithAnyInsulin =>
        _rate ?? _absolute
        ?? (!RateIsUnread && Insulin is { } insulin && _duration is > 0 and var minutes ? insulin / (minutes / 60.0) : null);

    /// <summary>
    /// The wire form of <see cref="Rate"/>: a dose given over a time is not a basal rate, so one derived from its
    /// insulin and its duration is served for a temp basal only.
    /// </summary>
    [JsonPropertyName("rate")]
    [JsonConverter(typeof(UnreadableAsNaNConverter))]
    public double? RateOnWire
    {
        get => string.IsNullOrWhiteSpace(EventType) || TreatmentTypes.IsTempBasal(EventType) ? Rate : _rate ?? _absolute;
        set => Rate = value;
    }

    /// <summary>
    /// True when a write sent a <c>rate</c> that is there and is not a number. The rate is unknown, not zero, and
    /// <see cref="Rate"/> keeps the value it held, so an edit does not change a stored one.
    /// </summary>
    [JsonIgnore]
    public bool RateIsUnread { get; private set; }

    /// <summary>
    /// Blood glucose value in mg/dL
    /// </summary>
    [JsonPropertyName("mgdl")]
    public double? Mgdl { get; set; }

    /// <summary>
    /// Blood glucose value in mmol/L
    /// </summary>
    [JsonPropertyName("mmol")]
    public double? Mmol { get; set; }

    /// <summary>
    /// End time in milliseconds for duration treatments
    /// </summary>
    [JsonPropertyName("endmills")]
    public long? EndMills { get; set; }

    /// <summary>
    /// Duration type (e.g., "indefinite")
    /// </summary>
    [JsonPropertyName("durationType")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? DurationType { get; set; }

    [JsonPropertyName("isAnnouncement")]
    [JsonConverter(typeof(FlexibleBooleanJsonConverter))]
    public bool? IsAnnouncement { get; set; }

    /// <summary>
    /// JSON string of profile data for profile switches
    /// </summary>
    [JsonPropertyName("profileJson")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? ProfileJson { get; set; }

    [JsonPropertyName("endprofile")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? EndProfile { get; set; }

    /// <summary>
    /// Insulin scaling factor for adjustments
    /// </summary>
    [JsonPropertyName("insulinNeedsScaleFactor")]
    public double? InsulinNeedsScaleFactor { get; set; }

    /// <summary>
    /// Carb absorption time in minutes
    /// </summary>
    [JsonPropertyName("absorptionTime")]
    public int? AbsorptionTime { get; set; }

    /// <summary>
    /// Manually entered insulin amount (for combo bolus)
    /// </summary>
    [JsonPropertyName("enteredinsulin")]
    public double? EnteredInsulin { get; set; }

    /// <summary>
    /// Percentage of combo bolus delivered immediately
    /// </summary>
    [JsonPropertyName("splitNow")]
    // AAPS parses splitNow as an Int; a fractional value crashes its sync loop
    [JsonConverter(typeof(RoundedNullableDoubleConverter))]
    public double? SplitNow { get; set; }

    /// <summary>
    /// Percentage of combo bolus delivered extended
    /// </summary>
    [JsonPropertyName("splitExt")]
    // AAPS parses splitExt as an Int; a fractional value crashes its sync loop
    [JsonConverter(typeof(RoundedNullableDoubleConverter))]
    public double? SplitExt { get; set; }

    [JsonPropertyName("status")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Status { get; set; }

    private double? _relative;

    /// <summary>
    /// Relative basal rate change
    /// </summary>
    [JsonIgnore]
    public double? Relative
    {
        get => _relative ?? Rate;
        set => _relative = value;
    }

    /// <summary>The wire form of <see cref="Relative"/>; see <see cref="RateOnWire"/>.</summary>
    [JsonPropertyName("relative")]
    public double? RelativeOnWire
    {
        get => _relative ?? RateOnWire;
        set => Relative = value;
    }

    /// <summary>The <see cref="Relative"/> that was set, not one that stands in for it.</summary>
    [JsonIgnore]
    public double? SetRelative => _relative;

    /// <summary>
    /// Carb ratio
    /// </summary>
    [JsonPropertyName("CR")]
    public double? CR { get; set; }

    /// <summary>
    /// Whether this is the first treatment in a series
    /// </summary>
    [JsonPropertyName("first")]
    [JsonConverter(typeof(FlexibleBooleanJsonConverter))]
    public bool? First { get; set; }

    /// <summary>
    /// Whether this is the end treatment in a series
    /// </summary>
    [JsonPropertyName("end")]
    [JsonConverter(typeof(FlexibleBooleanJsonConverter))]
    public bool? End { get; set; }

    /// <summary>
    /// Whether this is a CircadianPercentageProfile treatment
    /// </summary>
    [JsonPropertyName("CircadianPercentageProfile")]
    [JsonConverter(typeof(FlexibleBooleanJsonConverter))]
    public bool? CircadianPercentageProfile { get; set; }

    /// <summary>
    /// Percentage for CircadianPercentageProfile
    /// </summary>
    [JsonPropertyName("percentage")]
    // AAPS parses percentage as an Int; a fractional value crashes its sync loop
    [JsonConverter(typeof(RoundedNullableDoubleConverter))]
    public double? Percentage { get; set; }

    /// <summary>
    /// The timeshift for CircadianPercentageProfile, in the unit it was uploaded in: hours from
    /// Nightscout's careportal, milliseconds from AAPS (<see cref="ProfileSpanMetadata.UnitOfUploadedTimeshift"/>).
    /// </summary>
    [JsonPropertyName("timeshift")]
    // AAPS parses timeshift as a Long; a fractional value crashes its sync loop
    [JsonConverter(typeof(RoundedNullableDoubleConverter))]
    public double? Timeshift { get; set; }

    /// <summary>
    /// Transmitter ID (used by CGM devices)
    /// </summary>
    [JsonPropertyName("transmitterId")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? TransmitterId { get; set; }

    /// <summary>
    /// Remote carb entry amount in grams (for Loop remote commands)
    /// </summary>
    [JsonPropertyName("remoteCarbs")]
    public double? RemoteCarbs { get; set; }

    /// <summary>
    /// Remote carb absorption time in hours (for Loop remote commands)
    /// </summary>
    [JsonPropertyName("remoteAbsorption")]
    public double? RemoteAbsorption { get; set; }

    /// <summary>
    /// Remote bolus amount in units (for Loop remote commands)
    /// </summary>
    [JsonPropertyName("remoteBolus")]
    public double? RemoteBolus { get; set; }

    [JsonPropertyName("reasonDisplay")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? ReasonDisplay { get; set; }

    /// <summary>
    /// One-time password for secure remote operations
    /// </summary>
    [JsonPropertyName("otp")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Otp { get; set; }

    /// <summary>
    /// Sync identifier used by Loop for deduplication.
    /// This is a unique identifier that Loop uses to prevent duplicate treatments.
    /// </summary>
    [JsonPropertyName("syncIdentifier")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// Insulin type (e.g., "Humalog", "Novolog", "Fiasp").
    /// Used by Loop and other AID systems.
    /// </summary>
    [JsonPropertyName("insulinType")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? InsulinType { get; set; }

    /// <summary>
    /// Whether this treatment was automatically administered by an AID system.
    /// True for automatic dosing decisions, false for user-initiated actions.
    /// </summary>
    [JsonPropertyName("automatic")]
    public bool? Automatic { get; set; }

    /// <summary>
    /// Temp basal type ("absolute" or "percentage").
    /// Used by Loop for temp basal treatments.
    /// </summary>
    [JsonPropertyName("temp")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Temp { get; set; }

    private double? _amount;

    /// <summary>
    /// Insulin amount delivered in units.
    /// Returns Insulin if this is null.
    /// Note: Nightscout V1 API does not include amount in treatment responses.
    /// </summary>
    [JsonPropertyName("amount")]
    [NocturneOnly]
    [JsonConverter(typeof(FlexibleNullableDoubleConverter))]
    public double? Amount
    {
        get => _amount ?? Insulin;
        set => _amount = value;
    }

    /// <summary>
    /// Originally programmed insulin dose in units.
    /// May differ from amount if delivery was interrupted.
    /// </summary>
    [JsonPropertyName("programmed")]
    public double? Programmed { get; set; }

    /// <summary>
    /// Unabsorbed insulin from previous boluses.
    /// </summary>
    [JsonPropertyName("unabsorbed")]
    public double? Unabsorbed { get; set; }

    /// <summary>
    /// Bolus type (e.g., "normal", "square", "dual").
    /// Maps to the standard Nightscout "type" field.
    /// </summary>
    [JsonPropertyName("type")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? BolusType { get; set; }

    /// <summary>
    /// Loop-specific bolus type.
    /// Maps to the "bolusType" field sent by Loop.
    /// </summary>
    [JsonPropertyName("bolusType")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? LoopBolusType { get; set; }

    /// <summary>
    /// Data source identifier indicating where this treatment originated from.
    /// Use constants from <see cref="Core.Constants.DataSources"/> for consistent values.
    /// </summary>
    /// <example>
    /// Common values: "demo-service", "dexcom-connector", "manual", "mongodb-import", "nightscout-api-import"
    /// </example>
    [JsonPropertyName("data_source")]
    [NocturneOnly]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? DataSource { get; set; }

    // === APS/Bolus Calculator Fields ===

    /// <summary>
    /// Insulin recommended by bolus calculator specifically for carbohydrate coverage
    /// </summary>
    [JsonPropertyName("insulinRecommendationForCarbs")]
    public double? InsulinRecommendationForCarbs { get; set; }

    /// <summary>
    /// Insulin recommended by bolus calculator for glucose correction
    /// </summary>
    [JsonPropertyName("insulinRecommendationForCorrection")]
    public double? InsulinRecommendationForCorrection { get; set; }

    /// <summary>
    /// Total insulin amount programmed for delivery (may differ from delivered if interrupted)
    /// </summary>
    [JsonPropertyName("insulinProgrammed")]
    public double? InsulinProgrammed { get; set; }

    /// <summary>
    /// Actual insulin amount delivered (may be less than programmed if delivery was interrupted)
    /// </summary>
    [JsonPropertyName("insulinDelivered")]
    public double? InsulinDelivered { get; set; }

    /// <summary>
    /// Insulin on board at the time of this treatment
    /// </summary>
    [JsonPropertyName("insulinOnBoard")]
    public double? InsulinOnBoard { get; set; }

    /// <summary>
    /// Blood glucose input value used for bolus calculation
    /// </summary>
    [JsonPropertyName("bloodGlucoseInput")]
    public double? BloodGlucoseInput { get; set; }

    /// <summary>
    /// Source of blood glucose input (e.g., "Finger", "Sensor", "CGM")
    /// </summary>
    [JsonPropertyName("bloodGlucoseInputSource")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? BloodGlucoseInputSource { get; set; }

    /// <summary>
    /// How this bolus was calculated/initiated
    /// </summary>
    [JsonPropertyName("calculationType")]
    public CalculationType? CalculationType { get; set; }

    /// <inheritdoc cref="OriginalDuration" path="/summary"/>
    [JsonPropertyName("durationInMilliseconds")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? DurationInMilliseconds { get; set; }

    /// <summary>
    /// How long the treatment lasts, never less than zero. The milliseconds count before the minutes, which AAPS cuts
    /// to whole ones, as Nightscout 15.0.9 has it (<c>lib/treatmentDuration.js</c>, <c>lib/data/ddata.js</c>).
    /// </summary>
    [JsonIgnore]
    public long LengthInMilliseconds =>
        DurationInMilliseconds is > 0 and var exact ? exact : Math.Max((long)((Duration ?? 0) * 60 * 1000), 0);

    /// <summary>
    /// Has the length follow an edit that names only one of the two fields that state it, as a v3 PATCH of Nightscout
    /// does; <paramref name="named"/> are the fields the edit names.
    /// </summary>
    public void SettleEditedLength(IReadOnlyCollection<string> named)
    {
        var exactly = named.Contains("durationInMilliseconds");
        if (exactly == named.Contains("duration") || DurationInMilliseconds is null)
            return;

        if (exactly)
            Duration = DurationInMilliseconds / 60_000.0;
        else if (!DurationIsUnread)
            DurationInMilliseconds = (long)((Duration ?? 0) * 60_000);
    }

    [JsonPropertyName("pumpId")]
    public long? PumpId { get; set; }

    [JsonPropertyName("pumpSerial")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? PumpSerial { get; set; }

    [JsonPropertyName("pumpType")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? PumpType { get; set; }

    [JsonPropertyName("endId")]
    public long? EndId { get; set; }

    [JsonPropertyName("isValid")]
    public bool? IsValid { get; set; }

    [JsonPropertyName("isReadOnly")]
    public bool? IsReadOnly { get; set; }

    [JsonPropertyName("isBasalInsulin")]
    public bool? IsBasalInsulin { get; set; }

    [JsonPropertyName("bolusCalculatorResult")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? BolusCalculatorResult { get; set; }

    /// <summary>
    /// In milliseconds. AAPS sends one with no end as the largest long, which comes back from Nightscout rounded past it;
    /// that one reads as missing rather than refuse the treatment.
    /// </summary>
    [JsonPropertyName("originalDuration")]
    [JsonConverter(typeof(FlexibleNullableLongConverter))]
    public long? OriginalDuration { get; set; }

    [JsonPropertyName("originalProfileName")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? OriginalProfileName { get; set; }

    [JsonPropertyName("originalPercentage")]
    public int? OriginalPercentage { get; set; }

    [JsonPropertyName("originalTimeshift")]
    public int? OriginalTimeshift { get; set; }

    [JsonPropertyName("originalCustomizedName")]
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? OriginalCustomizedName { get; set; }

    [JsonPropertyName("originalEnd")]
    public long? OriginalEnd { get; set; }

    /// <summary>
    /// Additional/overflow properties for the treatment.
    /// Captures unknown JSON fields (e.g., Medtronic raw_rate, raw_duration, wizard, bolus,
    /// medtronic URI, _type) so they survive round-trip through the API.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, object>? AdditionalProperties { get; set; }

    /// <summary>Whether the record this is read from keeps the fields <see cref="UploadedRest"/> describes.</summary>
    [JsonIgnore]
    public bool KeepsUploadedRest { get; set; }

    /// <summary>
    /// Whether it goes only to a document upstream holds under its own legacy id: not to another app's document of the
    /// same dose, which any other edit goes to, and not as a new one.
    /// </summary>
    [JsonIgnore]
    public bool StaysUnderItsId { get; set; }

    /// <summary>
    /// Whether it goes to the document of its own legacy id, a new one if upstream has none, also when another app's
    /// document holds its insulin.
    /// </summary>
    [JsonIgnore]
    public bool GoesUnderItsId { get; set; }

    /// <summary>
    /// Whether a document under the id of its own row (<see cref="RecordId"/>) is not the one it goes to, so that it is
    /// looked for under its legacy id alone.
    /// </summary>
    [JsonIgnore]
    public bool IsNotUnderItsRow { get; set; }

    /// <summary>
    /// What stays as it is in the document it is written onto, when that is another app's and Nocturne stores more of it
    /// than this holds. Null when it goes to a document of its own.
    /// </summary>
    [JsonIgnore]
    public LeftInDocument? LeavesThere { get; set; }

    /// <summary>
    /// Whether the record this is read from does not know its <see cref="Duration"/>: it was stored before Nocturne kept
    /// one of its kind, and no edit gave it one or took one away. It is served 0, which may not be true.
    /// </summary>
    [JsonIgnore]
    public bool DurationIsNotKept { get; set; }

    /// <summary>
    /// Whether the write this is sent for took its extended part away (<see cref="ExtendedBolusPart"/>), so the length and
    /// the split the document upstream still has are not lost ones.
    /// </summary>
    [JsonIgnore]
    public bool ExtendedPartIsTakenAway { get; set; }

    /// <summary>
    /// True when <see cref="Carbs"/> is left out because a person deleted the carbs, while the calculation this is read
    /// from still holds the amount it was given, so an edit that states none does not erase it there.
    /// </summary>
    [JsonIgnore]
    public bool CarbsAreTakenAway { get; set; }

    /// <summary>
    /// Whether the treatment was read, to be edited, without carbs stored with its bolus that reads show another source's
    /// copy of. A write of it leaves those: whoever changed it was not shown them. Never on the wire.
    /// </summary>
    [JsonIgnore]
    public bool LeavesHiddenCarbs { get; set; }

    /// <summary>
    /// Whether it is a bolus matched to the stored one by its content (<see cref="TreatmentFallbackKey.LeavesCarbs"/>),
    /// so a write of it leaves the carbs of the meal. Never on the wire.
    /// </summary>
    [JsonIgnore]
    public bool LeavesCarbs { get; set; }

    /// <summary>
    /// Whether it was put together from a dose and the exercise, fingerstick or other event stored beside it, to be
    /// changed in part. What it holds of the dose is then written even alone, which an upload of that event type is not.
    /// </summary>
    [JsonIgnore]
    public bool HasDoseBeside { get; set; }

    /// <summary>
    /// Whether it is served from a bolus and carbs that are not one record of one writer: they have ids of their own,
    /// or a connector other than the Nightscout one stored either.
    /// </summary>
    [JsonIgnore]
    public bool JoinsRecords { get; set; }

    /// <summary>The stored rows whose content it carries upstream, or null when its sender does not say.</summary>
    [JsonIgnore]
    public IReadOnlyCollection<Guid>? CarriedRows { get; set; }

    /// <summary>
    /// Whether it is one half of a meal whose other half has the same legacy id and does not go upstream, so what is
    /// sent is of its own record (<see cref="RecordId"/>) and not of the legacy id.
    /// </summary>
    [JsonIgnore]
    public bool IsHalfOfItsId { get; set; }

    /// <summary>
    /// Snapshot of insulin pharmacokinetic properties at treatment delivery time.
    /// Captures DIA, peak, curve, and concentration so IOB calculations use the correct values
    /// regardless of future changes to the patient's insulin configuration.
    /// </summary>
    [NocturneOnly]
    [JsonPropertyName("insulinContext")]
    public TreatmentInsulinContext? InsulinContext { get; set; }
}

/// <summary>Which parts of another app's document an edit leaves in it (<see cref="Treatment.LeavesThere"/>).</summary>
public sealed record LeftInDocument(bool Insulin, bool Carbs, bool Notes);
