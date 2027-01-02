using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository port for <see cref="PatientInsulin"/> records that describe the insulin formulations
/// prescribed to the patient, including basal and bolus designations.
/// </summary>
/// <seealso cref="PatientInsulin"/>
/// <seealso cref="PatientRecord"/>
public interface IPatientInsulinRepository
{
    /// <summary>Returns all insulin records for the patient, including discontinued ones.</summary>
    Task<IEnumerable<PatientInsulin>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Returns only the patient's currently prescribed insulins.</summary>
    Task<IEnumerable<PatientInsulin>> GetCurrentAsync(CancellationToken ct = default);

    /// <summary>Returns an insulin record by its ID, or null if not found.</summary>
    Task<PatientInsulin?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task<PatientInsulin> CreateAsync(PatientInsulin model, WriteOrigin origin, CancellationToken ct = default);

    Task<PatientInsulin> UpdateAsync(Guid id, PatientInsulin model, WriteOrigin origin, CancellationToken ct = default);

    Task DeleteAsync(Guid id, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>Returns the insulin designated as the primary bolus insulin, or null if none is set.</summary>
    Task<PatientInsulin?> GetPrimaryBolusInsulinAsync(CancellationToken ct = default);

    /// <summary>
    /// Makes an insulin primary for its role, and no longer primary each one it takes that from
    /// (<see cref="PatientInsulin.TakesPrimaryFrom"/>).
    /// </summary>
    /// <exception cref="KeyNotFoundException">No insulin has the id.</exception>
    Task SetPrimaryAsync(Guid insulinId, CancellationToken ct = default);

    /// <summary>
    /// Copies <paramref name="insulins"/>, the insulins of an instance this tenant mirrors, by the rule of
    /// <see cref="MirroredRows"/>, in one write. A copy is not primary while a current insulin added here, by the person or
    /// by the publish of a dose that named it, is primary and takes that from it
    /// (<see cref="PatientInsulin.TakesPrimaryFrom"/>), and the copy of an insulin that is gone there gives the place to
    /// the one that has it now, by the same rule.
    /// </summary>
    /// <param name="insulins">Every insulin of the other instance, each with the id it has there.</param>
    /// <param name="copiedBefore">The ids an earlier sync copied.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>What the tenant holds now, and how many were left out because the person had deleted their copy.</returns>
    Task<(MirroredRows Rows, int SkippedDeleted)> MirrorAsync(
        IReadOnlyList<PatientInsulin> insulins, IReadOnlyCollection<Guid> copiedBefore, CancellationToken ct = default);
}
