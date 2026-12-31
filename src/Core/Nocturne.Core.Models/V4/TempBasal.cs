using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Temporary basal rate change record -- a time-ranged event
/// representing a deviation from the scheduled basal rate.
/// </summary>
/// <remarks>
/// <para>
/// This is the V4 equivalent of legacy <see cref="Treatment"/> records with event type
/// "Temp Basal". Unlike the other <see cref="IV4Record"/> types, <see cref="TempBasal"/> has
/// both a <see cref="StartTimestamp"/> and an <see cref="EndTimestamp"/> (span-based); its
/// <see cref="IV4Record.Timestamp"/> is the span start, implemented explicitly so the wire shape
/// keeps only the start/end pair.
/// </para>
/// <para>
/// <see cref="Origin"/> indicates whether the temp basal was set by an APS algorithm,
/// manually by the user, or inferred from pump data.
/// </para>
/// </remarks>
/// <seealso cref="Treatment"/>
/// <seealso cref="TempBasalOrigin"/>
/// <seealso cref="Bolus"/>
/// <seealso cref="ApsSnapshot"/>
/// <seealso cref="BasalSchedule"/>
/// <seealso cref="Device"/>
public class TempBasal : IV4Record, IDeviceAttributed, IInsulinContextHolder, ISyncIdentified, IPersonEditable, IPartlyMarkedEdits
{
    /// <inheritdoc />
    [JsonIgnore]
    public string[]? EditedFields { get; set; }

    /// <summary>
    /// Attribution timestamp for device matching — the span start.
    /// </summary>
    DateTime IDeviceAttributed.Timestamp => StartTimestamp;

    /// <summary>The span start.</summary>
    DateTime IV4Record.Timestamp
    {
        get => StartTimestamp;
        set => StartTimestamp = value;
    }

    /// <summary>The span start in Unix milliseconds.</summary>
    long IV4Record.Mills => StartMills;

    /// <summary>The longest temp basal a pump accepts, so the longest a record with no end can still be running.</summary>
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

    /// <summary>
    /// UUID v7 primary key
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Start timestamp as UTC DateTime
    /// </summary>
    public DateTime StartTimestamp { get; set; }

    /// <summary>
    /// End timestamp as UTC DateTime (null if still active)
    /// </summary>
    public DateTime? EndTimestamp { get; set; }

    /// <summary>
    /// Start timestamp in Unix milliseconds, computed from <see cref="StartTimestamp"/>.
    /// </summary>
    public long StartMills => StartTimestamp.ToMills();

    /// <summary>
    /// End timestamp in Unix milliseconds, computed from <see cref="EndTimestamp"/>.
    /// Returns <c>null</c> when <see cref="EndTimestamp"/> is not set.
    /// </summary>
    public long? EndMills => EndTimestamp.HasValue ? EndTimestamp.Value.ToMills() : null;

    /// <summary>
    /// UTC offset in minutes
    /// </summary>
    public int? UtcOffset { get; set; }

    public string? Device { get; set; }

    /// <summary>
    /// Application that uploaded this record
    /// </summary>
    public string? App { get; set; }

    public string? DataSource { get; set; }

    /// <summary>
    /// Links records that were split from the same legacy Treatment
    /// </summary>
    public Guid? CorrelationId { get; set; }

    /// <summary>
    /// Original v1/v3 record ID for migration traceability
    /// </summary>
    public string? LegacyId { get => _legacyId; set => _legacyId = LegacyIdCase.Stored(value); }

    private string? _legacyId;

    public DateTime CreatedAt { get; set; }

    public DateTime ModifiedAt { get; set; }

    /// <summary>
    /// Temporary basal rate in units per hour. Null when the rate is unknown: a temp set by
    /// <see cref="Percent"/> with no uploaded rate and no schedule in force at its start, one uploaded with a
    /// length and no rate, or with a rate or length that could not be read, or one its source reports only as a
    /// difference from a schedule that is not known. Its delivery is unknown, not zero.
    /// </summary>
    public double? Rate { get; set; }

    /// <summary>
    /// Scheduled basal rate that this temp basal overrides
    /// </summary>
    public double? ScheduledRate { get; set; }

    /// <summary>
    /// Sets the <see cref="ScheduledRate"/> of a record that reports none, on a copy for a calculation. A bolus given
    /// beside the basal then runs at that rate plus its own.
    /// </summary>
    public void MeasureAgainst(double? scheduledRate)
    {
        ScheduledRate = scheduledRate;
        if (ExtendedBolusRate is { } extended)
            Rate = (scheduledRate ?? 0) + extended;
    }

    /// <summary>
    /// For a temp basal set relative to the schedule, the change from the scheduled rate in percent
    /// (Nightscout's <c>percent</c>: -50 halves it, 50 adds half again); null for an absolute temp.
    /// <see cref="Rate"/> holds the rate the uploader sent with it, else what it resolves to against
    /// the schedule in force at its start.
    /// </summary>
    public double? Percent { get; set; }

    /// <summary>
    /// The percentage a temp basal was set to on the pump, where the pump and not the percentage says what was
    /// delivered. It has the scale of <see cref="Percent"/> (-50 is half, -100 is no delivery) but no reader works
    /// a rate out of it, because what the pump takes it of is not known: <see cref="Rate"/> is the rate the pump
    /// reported, or null when it reported none.
    /// </summary>
    public double? ReportedPercent { get; set; }

    /// <summary>
    /// Whether Nocturne resolved <see cref="Rate"/> from <see cref="Percent"/> against the schedule,
    /// rather than the uploader sending it. A resolved rate is not served back as the upload's
    /// <c>rate</c>, and is resolved again when the percent changes.
    /// </summary>
    public bool RateFromSchedule { get; set; }

    /// <summary>
    /// For an extended bolus the pump gives beside its basal, the rate of the bolus alone in U/h; null for any other
    /// record, one a pump delivers as a temp basal among them. <see cref="Rate"/> is the scheduled rate at the start
    /// plus this, or this alone where no schedule is in force, and follows the schedule
    /// (<see cref="RateFromSchedule"/>). Such a record sets no basal rate, so it neither ends the temp basal it runs
    /// beside nor is ended by one: in a delivered piece over another temp basal, <see cref="Rate"/> is the rate of
    /// that one plus this.
    /// </summary>
    public double? ExtendedBolusRate { get; set; }

    /// <summary>
    /// For a delivered piece of an extended bolus that ran over another temp basal, that one, which set the basal part
    /// of <see cref="Rate"/>; null for a stored record and for every other piece.
    /// </summary>
    [JsonIgnore]
    public TempBasalBeside? Beside { get; set; }

    /// <summary>
    /// <see cref="ExtendedBolusRate"/> where a schedule was in force, known without the rate of it; null where none
    /// was, since the bolus is then not told from the basal.
    /// </summary>
    [JsonIgnore]
    public double? KnownBolusRate =>
        ScheduledRate is not null || Beside is { ScheduleKnown: true } ? ExtendedBolusRate : null;

    /// <summary>
    /// The rate <paramref name="percent"/> sets over <paramref name="scheduledRate"/>, as Nightscout's
    /// <c>getTempBasal</c> computes it: <c>basal * (100 + percent) / 100</c>.
    /// </summary>
    public static double RateRelativeTo(double scheduledRate, double percent) =>
        Math.Max(0, scheduledRate * (100 + percent) / 100);

    private long? _recordStartMills;

    /// <summary>
    /// The start of the stored record this is a piece of, which is <see cref="StartMills"/> for a
    /// record that has not been cut by <see cref="WithSpan"/>.
    /// </summary>
    [JsonIgnore]
    public long RecordStartMills => _recordStartMills ?? StartMills;

    private long? _recordEndMills;

    /// <summary>
    /// Whether the record this is, or is a piece of, says it ran for less than a minute. A connector can store a
    /// delivery at its true length, so the rate of one that took a second can be a peak no pump is set to: it neither
    /// scales a chart nor is a highest rate. A longer record that clipping cut this short is not one.
    /// </summary>
    [JsonIgnore]
    public bool IsMomentary =>
        (_recordStartMills is null ? EndMills : _recordEndMills) - RecordStartMills is > 0 and < 60_000;

    /// <summary>
    /// A shallow copy over <paramref name="startMills"/> to <paramref name="endMills"/>. Reference
    /// members such as <see cref="AdditionalProperties"/> are shared with this record.
    /// </summary>
    public TempBasal WithSpan(long startMills, long endMills)
    {
        var copy = (TempBasal)MemberwiseClone();
        copy._recordEndMills = _recordStartMills is null ? EndMills : _recordEndMills;
        copy._recordStartMills = RecordStartMills;
        copy.StartTimestamp = startMills.ToUtcDateTime();
        copy.EndTimestamp = endMills.ToUtcDateTime();
        return copy;
    }

    /// <summary>
    /// Whether this is the later part of an extended bolus whose start another record counts, so that a count of boluses
    /// leaves it out. Set on a copy for a calculation, never on a stored record.
    /// </summary>
    [JsonIgnore]
    public bool ContinuesABolus { get; set; }

    /// <summary>
    /// The bolus that counts what this record gave above its schedule, and that rate in U/h; null when this record counts
    /// all it gave. For a reader that shows the two as one delivery: no total reads it.
    /// </summary>
    [JsonIgnore]
    public (Bolus Bolus, double Rate)? CountedByBolus { get; private set; }

    /// <summary>
    /// A shallow copy that ran at the schedule's <paramref name="rate"/>, for a record whose insulin above the schedule
    /// <paramref name="bolus"/> counts. One given beside the basal keeps an <see cref="ExtendedBolusRate"/> of 0, so it
    /// still sets no basal rate where another record does.
    /// </summary>
    public TempBasal AtSchedule(double rate, Bolus bolus)
    {
        var copy = (TempBasal)MemberwiseClone();
        copy.CountedByBolus = (bolus, ExtendedBolusRate ?? Rate!.Value - rate);
        copy.ExtendedBolusRate = ExtendedBolusRate is null ? null : 0;
        (copy.Rate, copy.ScheduledRate, copy.Origin) = (rate, rate, TempBasalOrigin.Scheduled);
        return copy;
    }

    /// <summary>
    /// What initiated or determined this temp basal; see <see cref="TempBasalOrigin"/>.
    /// </summary>
    public TempBasalOrigin Origin { get; set; }

    /// <summary>
    /// How <see cref="Origin"/> was decided. Null on a record stored before it was recorded; see
    /// <see cref="TempBasalOriginProvenance.EvidenceOf(TempBasal)"/>.
    /// </summary>
    public TempBasalOriginEvidence? OriginEvidence { get; set; }

    /// <summary>
    /// Foreign key to the <see cref="Device"/> table.
    /// </summary>
    public Guid? DeviceId { get; set; }

    /// <summary>
    /// Foreign key to the <see cref="PatientDevice"/> table.
    /// </summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Pump-specific record identifier for deduplication.
    /// </summary>
    public string? PumpRecordId { get; set; }

    /// <summary>
    /// Stable per-source identifier. Records matched on (DataSource, SyncIdentifier) are updated in
    /// place on re-upload instead of duplicated, so uploader retries are idempotent.
    /// </summary>
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// FK to the <see cref="ApsSnapshot"/> whose algorithm decision set this temp basal.
    /// </summary>
    public Guid? ApsSnapshotId { get; set; }

    /// <summary>
    /// Snapshot of the insulin pharmacokinetic settings active when this temp basal was set.
    /// Used by the IOB calculator for per-insulin basal IOB decay curves.
    /// When null, falls back to profile-level DIA.
    /// </summary>
    public TreatmentInsulinContext? InsulinContext { get; set; }

    /// <summary>
    /// Catch-all for fields not mapped to dedicated columns
    /// </summary>
    public Dictionary<string, object?>? AdditionalProperties { get; set; }
}

/// <param name="Temp">The temp basal an extended bolus ran over.</param>
/// <param name="ScheduleKnown">Whether that temp basal or the bolus reports a scheduled rate.</param>
public sealed record TempBasalBeside(TempBasal Temp, bool ScheduleKnown);
