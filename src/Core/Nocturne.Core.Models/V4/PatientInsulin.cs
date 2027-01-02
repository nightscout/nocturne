namespace Nocturne.Core.Models.V4;

/// <summary>
/// An insulin formulation prescribed to a patient, with patient-specific pharmacokinetic overrides.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="PatientInsulin"/> records which insulin(s) a patient uses, their usage period, and
/// the pharmacokinetic parameters (DIA, peak, curve, concentration) that APS algorithms should use
/// for IOB calculations. These parameters default to <see cref="InsulinCatalog"/> values but can be
/// overridden per patient.
/// </para>
/// <para>
/// When <see cref="FormulationId"/> is set, the record is linked to a known <see cref="InsulinFormulation"/>
/// from <see cref="InsulinCatalog"/>. An insulin with no formulation has a null <see cref="FormulationId"/>.
/// </para>
/// </remarks>
/// <seealso cref="InsulinFormulation"/>
/// <seealso cref="InsulinCategory"/>
/// <seealso cref="InsulinRole"/>
/// <seealso cref="InsulinCatalog"/>
/// <seealso cref="PatientRecord"/>
public class PatientInsulin
{
    /// <summary>
    /// UUID v7 primary key.
    /// </summary>
    public Guid Id { get; set; }

    /// <summary>
    /// Pharmacokinetic category of this insulin (e.g., <see cref="InsulinCategory.RapidActing"/>).
    /// </summary>
    /// <seealso cref="V4.InsulinCategory"/>
    public InsulinCategory InsulinCategory { get; set; }

    /// <summary>
    /// Display name for this insulin (e.g., "Humalog", "Fiasp (diluted U10)").
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Local calendar date the patient started using this insulin (inclusive).
    /// </summary>
    public DateOnly? StartDate { get; set; }

    /// <summary>
    /// Local calendar date the patient stopped using this insulin (inclusive), or null if still in use.
    /// </summary>
    public DateOnly? EndDate { get; set; }

    /// <summary>
    /// Whether this is the patient's currently active insulin for its <see cref="Role"/>.
    /// </summary>
    public bool IsCurrent { get; set; }

    /// <summary>
    /// Optional free-text notes (e.g., dosing instructions, reason for change).
    /// </summary>
    public string? Notes { get; set; }

    /// <summary>
    /// Identifier in the <see cref="InsulinCatalog"/> (e.g., "humalog", "fiasp").
    /// Null for an insulin not present in the catalog; an empty value is stored as null, so the
    /// formulation match never looks for an id of "". The value <c>"custom"</c> an earlier release
    /// wrote is stored as null too, and sets <see cref="IsOwnInsulin"/>, so a client that still sends it
    /// cannot bring the marker back.
    /// </summary>
    public string? FormulationId
    {
        get;
        set
        {
            if (value == RetiredCustomFormulationId)
                IsOwnInsulin = true;
            field = string.IsNullOrEmpty(value) || value == RetiredCustomFormulationId ? null : value;
        }
    }

    /// <summary>
    /// Whether this is the person's own insulin, not a catalogue one. A person's own insulin is never
    /// matched by name or by formulation, so a diluted or compounded insulin named like a catalogue one
    /// is not taken for it; only its id links to it. A write may set or clear it.
    /// </summary>
    public bool IsOwnInsulin { get; set; }

    private const string RetiredCustomFormulationId = "custom";

    /// <summary>
    /// Duration of Insulin Action in hours; 0 when it is not set.
    /// Overrides the <see cref="InsulinFormulation.DefaultDia"/> from the catalog when changed.
    /// </summary>
    public double Dia { get; set; }

    /// <summary>
    /// Peak activity time in minutes; 0 when it is not set.
    /// Overrides the <see cref="InsulinFormulation.DefaultPeak"/> from the catalog when changed.
    /// </summary>
    public int Peak { get; set; }

    /// <summary>
    /// Activity curve model name used by APS algorithms (e.g., "rapid-acting", "ultra-rapid", "bilinear").
    /// </summary>
    public string Curve { get; set; } = "rapid-acting";

    /// <summary>
    /// Insulin concentration in units per mL (e.g., 100, 200, 300, 500); null when nobody set it.
    /// </summary>
    public int? Concentration { get; set; }

    /// <summary>
    /// Delivery role: bolus only, basal only, or both.
    /// </summary>
    /// <seealso cref="V4.InsulinRole"/>
    public InsulinRole Role { get; set; } = InsulinRole.Both;

    /// <summary>
    /// Whether this is the patient's primary insulin for its <see cref="Role"/> (used by default in calculator suggestions).
    /// </summary>
    public bool IsPrimary { get; set; }

    /// <summary>
    /// When this record was first created (UTC).
    /// </summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// When this record was last modified (UTC).
    /// </summary>
    public DateTime ModifiedAt { get; set; }

    /// <summary>
    /// Whether this insulin, about to be recorded, becomes primary without being asked: it is
    /// current, has an action time, and no current primary in <paramref name="recorded"/> shares its
    /// role. The primary bolus insulin gives insulin on board its DIA, so one with none never takes it.
    /// </summary>
    public bool TakesPrimaryAmong(IEnumerable<PatientInsulin> recorded) =>
        IsCurrent && Dia > 0 && !recorded.Any(i =>
            i.IsCurrent && i.IsPrimary
            && (Role == i.Role || Role == InsulinRole.Both || i.Role == InsulinRole.Both));

    /// <summary>
    /// Whether <paramref name="other"/> stops being primary when this insulin is made primary. A basal one leaves one
    /// used for both, which stays the primary bolus insulin that gives insulin on board its action time. One that is
    /// not current leaves each that is.
    /// </summary>
    public bool TakesPrimaryFrom(PatientInsulin other) =>
        (IsCurrent || !other.IsCurrent)
        && (Role == other.Role || Role == InsulinRole.Both || (Role == InsulinRole.Bolus && other.Role == InsulinRole.Both));

    /// <summary>
    /// Whether this insulin, linked to no formulation, holds one of the action times an earlier
    /// release invented for a Glooko insulin the catalogue did not hold: Humalog's for a bolus
    /// insulin, Lantus's for a basal one. Such a curve was never the person's, so nothing copies it
    /// onto a record. The <c>RetireInventedGlookoInsulinCurves</c> migration clears the insulins that
    /// still hold one and that nobody has touched since.
    /// </summary>
    public bool HoldsAnInventedGlookoCurve() =>
        FormulationId is null && Concentration == 100 &&
        ((Dia == 4.0 && Peak == 75 && Curve == "rapid-acting") ||
         (Dia == 24.0 && Peak == 480 && Curve == "bilinear"));

    /// <summary>
    /// Whether this insulin holds an action time a person set: one above zero (zero is "unknown until
    /// the person sets it") that is not one an earlier release invented
    /// (<see cref="HoldsAnInventedGlookoCurve"/>). Only such a curve is copied onto a record.
    /// </summary>
    public bool HoldsACurveThePersonSet() => Dia > 0 && !HoldsAnInventedGlookoCurve();
}
