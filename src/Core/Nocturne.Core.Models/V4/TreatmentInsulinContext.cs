using System.Diagnostics.CodeAnalysis;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Immutable snapshot of insulin pharmacokinetic properties captured at the time a treatment
/// (<see cref="Bolus"/> or <see cref="CarbIntake"/>) was recorded.
/// </summary>
/// <remarks>
/// Preserving these values at record time ensures that historical IOB calculations remain
/// consistent even after a patient's <see cref="PatientInsulin"/> settings are later changed.
/// </remarks>
/// <seealso cref="PatientInsulin"/>
/// <seealso cref="Bolus"/>
public record TreatmentInsulinContext
{
    /// <summary>
    /// Foreign key to the <see cref="PatientInsulin"/> record that was active at delivery time.
    /// </summary>
    public Guid PatientInsulinId { get; init; }

    /// <summary>
    /// Display name of the insulin at delivery time (snapshot copy).
    /// </summary>
    public string InsulinName { get; init => field = value ?? string.Empty; } = string.Empty;

    /// <summary>
    /// Duration of Insulin Action in hours at delivery time.
    /// </summary>
    public double Dia { get; init; }

    /// <summary>
    /// Time to peak activity in minutes at delivery time.
    /// </summary>
    public int Peak { get; init; }

    /// <summary>
    /// Activity curve model name at delivery time (e.g., "rapid-acting", "ultra-rapid", "bilinear"),
    /// or null when the source named none.
    /// </summary>
    public string? Curve { get; init; }

    /// <summary>
    /// Insulin concentration in units per mL at delivery time (e.g., 100, 200),
    /// or null when the source named none.
    /// </summary>
    public int? Concentration { get; init; }

    /// <summary>
    /// Whether the action time is not one a source reported: it is not set, or it is the default of the
    /// <see cref="InsulinCatalog"/> formulation <see cref="InsulinName"/> holds, as a connector that
    /// names an insulin by the catalogue sends it. The action time the person set on their own insulin
    /// replaces such a curve.
    /// </summary>
    public bool HoldsNoCurveOfItsOwn() =>
        Dia == 0 ||
        InsulinCatalog.MatchName(InsulinName) is { } formulation &&
        Dia == formulation.DefaultDia && Peak == formulation.DefaultPeak && Curve == formulation.Curve;

    /// <summary>
    /// Whether <see cref="InsulinName"/> names an insulin (<see cref="IsInsulinName"/>).
    /// </summary>
    public bool NamesAnInsulin() => IsInsulinName(InsulinName);

    /// <summary>
    /// Whether <paramref name="name"/> is neither blank nor the "Unknown" a connector sends when it has none.
    /// </summary>
    public static bool IsInsulinName([NotNullWhen(true)] string? name) =>
        !string.IsNullOrWhiteSpace(name) && name != "Unknown";

    /// <summary>
    /// The snapshot of <paramref name="insulin"/> a record takes when it is written.
    /// </summary>
    public static TreatmentInsulinContext From(PatientInsulin insulin) => new()
    {
        PatientInsulinId = insulin.Id,
        InsulinName = insulin.Name,
        Dia = insulin.Dia,
        Peak = insulin.Peak,
        Curve = insulin.Curve,
        Concentration = insulin.Concentration,
    };
}
