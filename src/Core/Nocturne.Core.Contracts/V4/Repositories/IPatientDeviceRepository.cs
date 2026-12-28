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
    /// <summary>
    /// The on-request job that goes through the devices of <see cref="GetUnexplainedAsync"/>. Each write that lists one
    /// there requests it in its own transaction.
    /// </summary>
    const string ExplainRequestedJob = "patient-device-history";

    /// <summary>
    /// How long after a write its devices are left to the writer, which goes through their history itself once all of
    /// them are stored. From then on they are the job's.
    /// </summary>
    static readonly TimeSpan ExplainDelay = TimeSpan.FromMinutes(5);

    /// <summary>Returns all patient devices, including historical ones.</summary>
    Task<IEnumerable<PatientDevice>> GetAllAsync(CancellationToken ct = default);

    /// <summary>Returns only the patient's currently active devices.</summary>
    Task<IEnumerable<PatientDevice>> GetCurrentAsync(CancellationToken ct = default);

    /// <summary>
    /// Every device that can have been in use between two UTC instants. A device's dates are local days, which
    /// this port cannot place, so the read reaches a day further on either side: a device whose last day was the
    /// day before is returned too, and the caller narrows by the local day where that matters.
    /// </summary>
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
    /// The devices whose history is still to be gone through, in the order they were written: each one that was added,
    /// or changed in what decides which records it explains (its category, catalog entry, dates, manufacturer or serial
    /// number), until <see cref="MarkExplainedAsync"/>. A rename, a note or a new rank is no such change. A deleted
    /// device is listed when it can still have sensor sessions inferred for it.
    /// </summary>
    Task<IReadOnlyList<UnexplainedDevice>> GetUnexplainedAsync(CancellationToken ct = default);

    /// <summary>
    /// Takes <paramref name="device"/> out of <see cref="GetUnexplainedAsync"/>, unless it was changed or deleted since
    /// it was read from there.
    /// </summary>
    /// <returns>Whether it was taken out.</returns>
    Task<bool> MarkExplainedAsync(UnexplainedDevice device, CancellationToken ct = default);

    /// <summary>
    /// Lists the device, a deleted one too, in <see cref="GetUnexplainedAsync"/> again as if it was written now.
    /// </summary>
    Task MarkUnexplainedAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// The id this tenant stores the device under that a connector identifies as <paramref name="sourceId"/>,
    /// an id derived from the source's own record. Two tenants with one source account derive the same one, and
    /// a device's id is unique across tenants, so each tenant's is derived from it and the tenant. A device this
    /// tenant already holds under <paramref name="sourceId"/> itself, a deleted one included, keeps it.
    /// </summary>
    Task<Guid> StoredIdAsync(Guid sourceId, CancellationToken ct = default);

    /// <summary>
    /// Copies <paramref name="devices"/>, the devices of an instance this tenant mirrors, by the rule of
    /// <see cref="MirroredRows"/>, in one write.
    /// </summary>
    /// <param name="devices">
    /// Every device of the other instance in its priority order, each with the id it has there. The copies keep the
    /// order. <see cref="PatientDevice.DeviceId"/> names a row of that instance and is not read: a copy keeps the one
    /// it was given here while its category, manufacturer, model and serial number stay the same. A copy that a person
    /// named the primary CGM here keeps its rank too. One that no earlier sync copied is new to
    /// <see cref="GetUnexplainedAsync"/>, also when the tenant held it already.
    /// </param>
    /// <param name="copiedBefore">The ids an earlier sync copied.</param>
    /// <param name="ct">Cancels the write.</param>
    Task<MirroredDevices> MirrorAsync(
        IReadOnlyList<PatientDevice> devices, IReadOnlyCollection<Guid> copiedBefore, CancellationToken ct = default);

    /// <summary>
    /// Assigns <see cref="PatientDevice.Rank"/> in a single batch from an ordered id→rank list.
    /// Ids absent for this tenant are ignored; devices not listed keep their current rank.
    /// </summary>
    /// <returns>The devices whose rank changed.</returns>
    Task<IEnumerable<PatientDevice>> ReorderAsync(IReadOnlyList<(Guid Id, int Rank)> ranks, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// The CGM a person named the primary, or null. The name stays on a device that has since ended or been deleted,
    /// until a person answers which CGM follows it, so a caller asks whether the device is in use before it acts on it.
    /// </summary>
    Task<NamedPrimaryCgm?> GetNamedPrimaryAsync(CancellationToken ct = default);

    /// <summary>
    /// Names <paramref name="id"/> the primary in place of any other and moves it before every other CGM
    /// (<see cref="MoveFirstAsync"/>), or with null names none and moves nothing.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No live device has <paramref name="id"/>.</exception>
    Task NamePrimaryAsync(Guid? id, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Ranks <paramref name="id"/> before every other CGM, deleted ones included, so a restored one does not pass it.
    /// The other devices keep their ranks.
    /// </summary>
    /// <returns>The device when its rank changed, or null when it was first already.</returns>
    Task<PatientDevice?> MoveFirstAsync(Guid id, WriteOrigin origin, CancellationToken ct = default);
}

/// <summary>What <see cref="IPatientDeviceRepository.MirrorAsync"/> did.</summary>
/// <param name="Rows">What the tenant holds now.</param>
/// <param name="SkippedDeleted">How many were left out because the person had deleted their copy.</param>
/// <param name="Written">Each live copy of a device sent, as it is stored now.</param>
public sealed record MirroredDevices(
    MirroredRows Rows, int SkippedDeleted, IReadOnlyList<PatientDevice> Written);

/// <summary>A device of <see cref="IPatientDeviceRepository.GetUnexplainedAsync"/>.</summary>
/// <param name="Device">The device as it is stored.</param>
/// <param name="Since">The write whose effect on its history is still to do.</param>
/// <param name="IsDeleted">Whether that write deleted it.</param>
public sealed record UnexplainedDevice(PatientDevice Device, DateTime Since, bool IsDeleted = false);

/// <summary>The device a person named the primary CGM, and whether it was deleted since.</summary>
public sealed record NamedPrimaryCgm(PatientDevice Device, bool IsDeleted);
