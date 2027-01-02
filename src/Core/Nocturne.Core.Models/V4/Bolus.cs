using System.ComponentModel;
using System.Text.Json.Serialization;
using NJsonSchema.Annotations;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Insulin bolus delivery record representing a single dose of insulin.
/// </summary>
/// <remarks>
/// <para>
/// This is the V4 equivalent of the insulin portion of a legacy <see cref="Treatment"/> record.
/// When a legacy treatment containing both insulin and carbs is decomposed, it produces a
/// <see cref="Bolus"/> and a <see cref="CarbIntake"/> linked by <see cref="IV4Record.CorrelationId"/>.
/// </para>
/// <para>
/// <see cref="Kind"/> distinguishes user-initiated boluses (<see cref="BolusKind.Manual"/>) from
/// algorithm-delivered micro-doses such as SMBs (<see cref="BolusKind.Algorithm"/>).
/// <see cref="BolusType"/> describes the delivery shape (normal, square-wave, or dual-wave).
/// </para>
/// </remarks>
/// <seealso cref="Treatment"/>
/// <seealso cref="IV4Record"/>
/// <seealso cref="CarbIntake"/>
/// <seealso cref="BolusCalculation"/>
/// <seealso cref="BolusKind"/>
/// <seealso cref="BolusType"/>
/// <seealso cref="ApsSnapshot"/>
/// <seealso cref="TempBasal"/>
[JsonSchemaFlatten]
public class Bolus : V4RecordBase, IDeviceAttributed, IInsulinContextHolder, ISyncIdentified, IPersonEditable, ISiteSource, IStandsForCopies
{
    /// <inheritdoc />
    [JsonIgnore]
    public InlineSite? InlineSite { get; set; }

    /// <inheritdoc />
    [JsonIgnore]
    public string[]? EditedFields { get; set; }

    /// <summary>
    /// Insulin units delivered
    /// </summary>
    public double Insulin { get; set; }

    /// <summary>
    /// Original programmed dose before any interruption
    /// </summary>
    public double? Programmed { get; set; }

    /// <summary>
    /// Actual insulin delivered, if different from programmed
    /// </summary>
    public double? Delivered { get; set; }

    /// <summary>
    /// Type of bolus delivery (Normal, Square, Dual).
    /// </summary>
    /// <seealso cref="V4.BolusType"/>
    public BolusType? BolusType { get; set; }

    /// <summary>
    /// Whether this bolus was auto-delivered by an APS system: the same fact as <see cref="Kind"/>.
    /// </summary>
    /// <remarks>
    /// Setting either this or <see cref="Kind"/> makes the bolus automatic, and both then read so, in
    /// whichever order they were set. A source that knows only one of the two (a connector that sets
    /// <see cref="Automatic"/>, a client that sends <see cref="Kind"/>) cannot store a bolus the two
    /// disagree on, and readers that filter by <see cref="Kind"/> see every automatic bolus.
    /// </remarks>
    public bool Automatic
    {
        get => _automatic || _kind == BolusKind.Algorithm;
        set => _automatic = value;
    }

    /// <summary>
    /// How this bolus was initiated: <see cref="BolusKind.Manual"/> for user-initiated,
    /// <see cref="BolusKind.Algorithm"/> for any bolus delivered automatically (SMBs, automatic boluses).
    /// Algorithm whenever <see cref="Automatic"/> is set.
    /// </summary>
    public BolusKind Kind
    {
        get => _automatic ? BolusKind.Algorithm : _kind;
        set => _kind = value;
    }

    private bool _automatic;
    private BolusKind _kind = BolusKind.Manual;

    /// <summary>
    /// How long the extended part of a <see cref="V4.BolusType.Square"/> or <see cref="V4.BolusType.Dual"/> bolus
    /// took to give, in minutes: less than was programmed for one that was stopped (<see cref="RanFor"/>).
    /// </summary>
    public double? Duration { get; set; }

    /// <summary>
    /// The units of <see cref="Insulin"/> a <see cref="V4.BolusType.Dual"/> bolus gave at once; the rest was given
    /// evenly over <see cref="Duration"/>. Null when the source does not say, and for any other type.
    /// </summary>
    public double? ImmediateInsulin { get; set; }

    /// <summary>
    /// A shallow copy that gave <paramref name="insulin"/> units and was stopped <paramref name="duration"/> minutes
    /// into its extended part.
    /// </summary>
    public Bolus StoppedAfter(double insulin, double duration)
    {
        var copy = (Bolus)MemberwiseClone();
        (copy.Insulin, copy.Duration) = (insulin, duration);
        return copy;
    }

    /// <summary>
    /// A shallow copy of a dual bolus that gave <paramref name="extended"/> of its units over <paramref name="minutes"/>
    /// minutes and the rest at once.
    /// </summary>
    public Bolus WithExtendedPart(double extended, double minutes)
    {
        var copy = (Bolus)MemberwiseClone();
        (copy.ImmediateInsulin, copy.Duration) = (Insulin - extended, minutes);
        return copy;
    }

    /// <summary>
    /// How long an extended part ran that was programmed to give <paramref name="programmed"/> units in
    /// <paramref name="programmedMinutes"/>. A pump keeps the programmed rate, so one that gave only
    /// <paramref name="given"/> units was stopped, or still runs, after that share of the time.
    /// </summary>
    public static double? RanFor(double? programmedMinutes, double? given, double? programmed) =>
        programmedMinutes is { } minutes && given is > 0 && programmed > given
            ? ScaledRounding.Round(minutes * given.Value / programmed.Value, 1)
            : programmedMinutes;

    /// <summary>The longest <see cref="Duration"/> read as real; a longer one is taken as not known.</summary>
    public static readonly TimeSpan MaxExtendedDuration = TimeSpan.FromHours(12);

    /// <summary>
    /// APS system sync/deduplication identifier (used by Loop and AAPS)
    /// </summary>
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// Insulin type name (e.g. "Humalog", "Novolog")
    /// </summary>
    public string? InsulinType { get; set; }

    /// <summary>
    /// Snapshot of the patient's insulin pharmacokinetic settings at delivery time.
    /// </summary>
    public TreatmentInsulinContext? InsulinContext { get; set; }

    /// <summary>
    /// Whether a write onto a stored row keeps the <see cref="InsulinContext"/> of the row. Set for a dose sent again by
    /// a writer who may not see the row, since a copy of the settings on this record would be in the answer, and by a
    /// connector that sends stored doses again in each sync, since the person can have other settings by then. It has no
    /// effect on a new row, or on one that holds no settings.
    /// </summary>
    [JsonIgnore]
    public bool KeepsStoredInsulin { get; set; }

    /// <summary>
    /// The <see cref="InsulinType"/> of a bolus that keeps its stored <paramref name="context"/>: what the writer
    /// <paramref name="sent"/> can change the spelling, or give the name when the stored bolus has none.
    /// </summary>
    public static string? KeptInsulinType(string? sent, string? storedType, TreatmentInsulinContext context)
    {
        string?[] names = [.. new[] { storedType, context.InsulinName }.Where(TreatmentInsulinContext.IsInsulinName)];
        sent = sent?.Trim();
        return names.Length == 0 || names.Contains(sent, StringComparer.OrdinalIgnoreCase) ? sent : names[0];
    }

    /// <summary>
    /// Unabsorbed insulin from previous boluses at time of delivery
    /// </summary>
    public double? Unabsorbed { get; set; }

    /// <summary>
    /// Foreign key to the <see cref="Device"/> table.
    /// </summary>
    public Guid? DeviceId { get; set; }

    /// <summary>
    /// Foreign key to the <see cref="PatientDevice"/> table.
    /// </summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Per-record pump counter (AAPS internal identifier)
    /// </summary>
    public string? PumpRecordId { get; set; }

    /// <summary>
    /// FK to the <see cref="BolusCalculation"/> that produced this bolus (null for manual/correction/SMB boluses).
    /// </summary>
    public Guid? BolusCalculationId { get; set; }

    /// <summary>
    /// FK to the <see cref="ApsSnapshot"/> whose algorithm decision triggered this bolus (for SMBs/auto-boluses).
    /// </summary>
    public Guid? ApsSnapshotId { get; set; }

    /// <inheritdoc />
    [Description("The records hidden behind this one, oldest first. Nocturne took these for the same dose. "
        + "That is a guess from the time and the amount. Present only when asked for with includeCopies.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HiddenCopy>? HiddenCopies { get; set; }

    /// <inheritdoc />
    [Description("The ID of the bolus listed in place of this one, when this one is a hidden copy. "
        + "Present only when asked for with includeCopies.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ShownAsId { get; set; }
}
