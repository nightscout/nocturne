using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Links a <see cref="TreatmentInsulinContext"/> that names an insulin to the person's
/// <see cref="PatientInsulin"/> of that name or formulation. The connector publish path creates the
/// insulin when none is found; the legacy treatment write and the repair of stored doses only link.
/// </summary>
internal static class PatientInsulinLinker
{
    /// <summary>
    /// The context linked to the insulin it names (<see cref="Find"/>), or null when it names none the person has.
    /// </summary>
    public static TreatmentInsulinContext? Link(
        TreatmentInsulinContext context, IReadOnlyList<PatientInsulin> insulins, InsulinRole role) =>
        Find(context, insulins, role) is { } found ? Link(context, found) : null;

    /// <summary>
    /// The context linked to <paramref name="insulin"/>. A context with no curve of its own
    /// (<see cref="TreatmentInsulinContext.HoldsNoCurveOfItsOwn"/>) takes the insulin's, so a record reads the
    /// action time the person set for that insulin (<see cref="PatientInsulin.HoldsACurveThePersonSet"/>); an
    /// insulin without one is linked and the record keeps its own.
    /// </summary>
    public static TreatmentInsulinContext Link(TreatmentInsulinContext context, PatientInsulin insulin) =>
        context.HoldsNoCurveOfItsOwn() && insulin.HoldsACurveThePersonSet()
            ? context with
            {
                PatientInsulinId = insulin.Id,
                Dia = insulin.Dia,
                Peak = insulin.Peak,
                Curve = insulin.Curve,
                Concentration = insulin.Concentration,
            }
            : context with { PatientInsulinId = insulin.Id };

    /// <summary>
    /// The insulin whose name is the context's, else one of the same formulation (its
    /// <see cref="PatientInsulin.FormulationId"/> alone when set, else the formulation its name holds), among those
    /// whose role is <paramref name="role"/> or <see cref="InsulinRole.Both"/>. Of several of one formulation the
    /// current one wins, then the primary, then the oldest, so a repeated sync always links the same insulin and
    /// the one the person has used longest.
    /// </summary>
    public static PatientInsulin? Find(
        TreatmentInsulinContext context, IReadOnlyList<PatientInsulin> insulins, InsulinRole role)
    {
        var name = context.InsulinName;
        if (string.IsNullOrWhiteSpace(name) || name == "Unknown")
            return null;

        var formulation = InsulinCatalog.MatchName(name);
        var compatible = insulins.Where(i => i.Role == role || i.Role == InsulinRole.Both).ToList();

        var byName = compatible.FirstOrDefault(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (byName != null || formulation is null)
            return byName;

        return compatible
            .Where(i => (i.FormulationId ?? InsulinCatalog.MatchName(i.Name)?.Id) == formulation.Id)
            .OrderByDescending(i => i.IsCurrent)
            .ThenByDescending(i => i.IsPrimary)
            .ThenBy(i => i.CreatedAt)
            .ThenBy(i => i.Id)
            .FirstOrDefault();
    }
}
