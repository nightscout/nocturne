using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository port for <see cref="PatientDevice"/> records that track which physical devices
/// (pump, CGM, meter) are associated with the patient and the time ranges they were in use.
/// </summary>
/// <seealso cref="PatientDevice"/>
/// <seealso cref="IDeviceRepository"/>
public interface IPatientDeviceRepository
{
    /// <summary>Returns all patient devices, including historical ones.</summary>
    Task<IEnumerable<PatientDevice>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Returns only the patient's currently active devices.</summary>
    Task<IEnumerable<PatientDevice>> GetCurrentAsync(CancellationToken ct = default);

    /// <summary>Returns devices that were active during the specified date range.</summary>
    Task<IEnumerable<PatientDevice>> GetByDateRangeAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>The patient devices linked to any of <paramref name="deviceIds"/>, latest start first.</summary>
    Task<IReadOnlyList<PatientDevice>> GetByDeviceIdsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default);

    /// <summary>Returns a device by its ID, or null if not found.</summary>
    Task<PatientDevice?> GetByIdAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Whether a deleted device holds <paramref name="id"/>, or held it before its row was erased. A writer that
    /// derives the id from its own record must not create the device again.
    /// </summary>
    Task<bool> IsDeletedAsync(Guid id, CancellationToken ct = default);

    Task<PatientDevice> CreateAsync(PatientDevice model, WriteOrigin origin, CancellationToken ct = default);

    Task<PatientDevice> UpdateAsync(Guid id, PatientDevice model, WriteOrigin origin, CancellationToken ct = default);

    Task DeleteAsync(Guid id, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Assigns <see cref="PatientDevice.Rank"/> in a single batch from an ordered id→rank list.
    /// Ids absent for this tenant are ignored; devices not listed keep their current rank.
    /// </summary>
    /// <returns>The devices whose rank changed.</returns>
    Task<IEnumerable<PatientDevice>> ReorderAsync(IReadOnlyList<(Guid Id, int Rank)> ranks, WriteOrigin origin, CancellationToken ct = default);
}
