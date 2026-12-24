using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository port for the patient's own record, which holds profile-level metadata
/// such as name, date of birth, and preferred units.
/// </summary>
/// <remarks>
/// There is exactly one <see cref="PatientRecord"/> per tenant. <see cref="GetOrCreateAsync"/>
/// should be preferred over <see cref="GetAsync"/> when a caller requires a non-null result,
/// as it materialises a default record on first access.
/// </remarks>
/// <seealso cref="PatientRecord"/>
public interface IPatientRecordRepository
{
    /// <summary>Returns the patient record for the current tenant, or null if none exists.</summary>
    Task<PatientRecord?> GetAsync(CancellationToken ct = default);

    /// <summary>
    /// The facts of the current tenant's person a People query filters by, on one context: the record's date of birth
    /// and "no insulin" answer, and with <paramref name="withTherapy"/> the current devices, in their order, and whether
    /// a current insulin is on record.
    /// </summary>
    Task<PatientFacts> GetFactsAsync(bool withTherapy, CancellationToken ct);

    /// <summary>Returns the patient record for the current tenant, creating a default one if none exists.</summary>
    Task<PatientRecord> GetOrCreateAsync(CancellationToken ct = default);

    /// <summary>
    /// Carbs absorbed per hour, in grams, set outside the therapy profile; null when unset. Read only
    /// when the active profile sets no rate of its own.
    /// </summary>
    Task<int?> GetCarbAbsorptionRateAsync(CancellationToken ct = default);

    /// <summary>
    /// Sets <see cref="GetCarbAbsorptionRateAsync"/>, or clears it with null, creating the record when
    /// none exists.
    /// </summary>
    /// <exception cref="InputRefusedException"><paramref name="gramsPerHour"/> is zero or less.</exception>
    Task SetCarbAbsorptionRateAsync(int? gramsPerHour, CancellationToken ct = default);

    /// <summary>The target group the person chose, or null when they chose none.</summary>
    /// <remarks>A public share cannot read the patient record, so a share reads null.</remarks>
    Task<DiabetesPopulation?> GetChosenTargetGroupAsync(CancellationToken ct = default);

    /// <summary>
    /// The population whose consensus targets the person's figures are judged against: the one they chose, else
    /// <see cref="TargetGroups.Default"/>. The one read every judging site uses.
    /// </summary>
    /// <remarks>A public share cannot read the patient record, so a share reads the default group: it never reveals the group.</remarks>
    Task<DiabetesPopulation> GetTargetPopulationAsync(CancellationToken ct = default);

    /// <summary>
    /// Sets <see cref="GetTargetPopulationAsync"/>, or clears it with null, creating the record when none exists.
    /// </summary>
    /// <exception cref="InputRefusedException"><paramref name="group"/> is not one of <see cref="TargetGroups.Choices"/>.</exception>
    Task SetTargetGroupAsync(DiabetesPopulation? group, CancellationToken ct = default);

    /// <summary>
    /// Records whether the patient takes no insulin, adding the record when it is missing and the answer is
    /// yes.
    /// </summary>
    Task SetTakesNoInsulinAsync(bool takesNoInsulin, CancellationToken ct = default);

    /// <summary>Updates the patient record and returns the saved result.</summary>
    Task<PatientRecord> UpdateAsync(PatientRecord model, WriteOrigin origin, CancellationToken ct = default);
}
