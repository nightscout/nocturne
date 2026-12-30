using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Devices;

/// <summary>
/// Ties a registered patient device to what the tenant already stores: the <see cref="Device"/> its serial number
/// names, the records it explains and, for a CGM, the sensor sessions in them.
/// </summary>
public interface IPatientDeviceHistory
{
    /// <summary>
    /// The <see cref="Device"/> that <paramref name="device"/>'s serial number names, seen at
    /// <paramref name="seenAt"/>, or null for a device with no serial number.
    /// </summary>
    Task<Guid?> ResolveDeviceIdAsync(PatientDevice device, DateTimeOffset seenAt, CancellationToken ct);

    /// <summary>
    /// Gives each device of <paramref name="written"/> that is still to have its history gone through
    /// (<see cref="IPatientDeviceRepository.GetUnexplainedAsync"/>) the records it now explains. The writer calls it once
    /// all its devices are stored: a record that two of them could have sent is given to neither. A deleted device loses
    /// the sensor sessions inferred for it.
    /// </summary>
    /// <remarks>
    /// A failure is logged and does not keep the devices after it from their records. The job tries the device again
    /// (<see cref="ExplainOverdueAsync"/>), so the writer has nothing to do about it, and one that is already the job's
    /// is left to it. For a writer that reads only the last 24 hours, the job does the older records.
    /// </remarks>
    Task ExplainWrittenAsync(IReadOnlyCollection<Guid> written, CancellationToken ct);

    /// <summary>
    /// <see cref="ExplainWrittenAsync"/> for the devices whose writer had its time and did not finish them, which is the
    /// work of <see cref="IPatientDeviceRepository.ExplainRequestedJob"/>.
    /// </summary>
    /// <returns>When the time of the next device's writer ends, or null when no device is left.</returns>
    /// <exception cref="InvalidOperationException">A device could not be finished. The others were gone through.</exception>
    Task<DateTimeOffset?> ExplainOverdueAsync(CancellationToken ct);
}

/// <inheritdoc />
internal sealed class PatientDeviceHistory(
    IDeviceService devices,
    IPatientDeviceRepository patientDevices,
    IDeviceReattributionService reattribution,
    ISensorSessionInferenceRunner sessionInference,
    ITenantAccessor tenants,
    ICategoryReadContext reader,
    TimeProvider time,
    ILogger<PatientDeviceHistory> logger) : IPatientDeviceHistory
{
    public async Task<Guid?> ResolveDeviceIdAsync(PatientDevice device, DateTimeOffset seenAt, CancellationToken ct) =>
        string.IsNullOrWhiteSpace(device.SerialNumber)
            ? null
            : await devices.ResolveAsync(
                device.DeviceCategory,
                device.Manufacturer + " " + device.Model,
                device.SerialNumber,
                seenAt.ToUnixTimeMilliseconds(),
                ct);

    public Task ExplainWrittenAsync(IReadOnlyCollection<Guid> written, CancellationToken ct) =>
        ExplainEachAsync(device => written.Contains(device.Device.Id) && !IsOverdue(device), ct);

    public async Task<DateTimeOffset?> ExplainOverdueAsync(CancellationToken ct)
    {
        var failed = await ExplainEachAsync(IsOverdue, ct);
        if (failed > 0)
            throw new InvalidOperationException($"The history of {failed} device(s) could not be finished.");

        return (await patientDevices.GetUnexplainedAsync(ct)).FirstOrDefault() is { } next
            ? new DateTimeOffset(next.Since, TimeSpan.Zero) + IPatientDeviceRepository.ExplainDelay
            : null;
    }

    private bool IsOverdue(UnexplainedDevice device) =>
        device.Since <= time.GetUtcNow().UtcDateTime - IPatientDeviceRepository.ExplainDelay;

    /// <param name="isOwn">
    /// Which devices are the caller's. Asked again before each one's turn: the devices before it can take minutes, in
    /// which a writer's become the job's.
    /// </param>
    /// <param name="ct">Cancels the work.</param>
    /// <returns>How many could not be finished.</returns>
    private async Task<int> ExplainEachAsync(Func<UnexplainedDevice, bool> isOwn, CancellationToken ct)
    {
        var failed = 0;
        foreach (var device in (await patientDevices.GetUnexplainedAsync(ct)).Where(isOwn).ToList())
        {
            if (isOwn(device) && !await TryExplainAsync(device, ct))
                failed++;
        }

        return failed;
    }

    private async Task<bool> TryExplainAsync(UnexplainedDevice listed, CancellationToken ct)
    {
        try
        {
            if (!await IsStillListedAsync(listed, ct))
                return true;

            var finished = false;
            try
            {
                finished = listed.IsDeleted
                    ? await RunInferenceAsync(listed.Device, (inference, token) => inference.ForgetDeviceAsync(listed.Device, token), ct)
                    : await ExplainAsync(listed.Device, ct);
            }
            finally
            {
                // Also for a run that failed or was canceled, which can have written some of the sessions.
                await SettleAsync(listed, finished && !IsToBeDoneAgain(listed), CancellationToken.None);
            }

            return finished;
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Failed to go through the history of device {DeviceId}", listed.Device.Id);
            return false;
        }
    }

    /// <summary>
    /// Whether the job goes through the device after its writer did: the writer does not read the older records, or the
    /// live inference pass can have read the device before it was deleted and write a session after.
    /// </summary>
    private bool IsToBeDoneAgain(UnexplainedDevice device) =>
        reader.IsHistoryClamped || (device.IsDeleted && !IsOverdue(device));

    /// <summary>
    /// Takes the device out of the list when <paramref name="finished"/>. One that is no longer listed as
    /// <paramref name="listed"/> was changed, deleted or finished by another run meanwhile, so sensor sessions of the
    /// older version can have been written last: it is listed again.
    /// </summary>
    private async Task SettleAsync(UnexplainedDevice listed, bool finished, CancellationToken ct)
    {
        var asListed = finished
            ? await patientDevices.MarkExplainedAsync(listed, ct)
            : await IsStillListedAsync(listed, ct);
        if (!asListed)
            await patientDevices.MarkUnexplainedAsync(listed.Device.Id, ct);
    }

    private async Task<bool> IsStillListedAsync(UnexplainedDevice device, CancellationToken ct) =>
        (await patientDevices.GetUnexplainedAsync(ct)).Any(
            d => (d.Device.Id, d.Since, d.IsDeleted) == (device.Device.Id, device.Since, device.IsDeleted));

    /// <remarks>
    /// The inference runs for a device of every category: one that was a CGM before the change still has sensor
    /// sessions, which it takes back.
    /// </remarks>
    private async Task<bool> ExplainAsync(PatientDevice device, CancellationToken ct)
    {
        var given = await reattribution.ReattributeForDeviceAsync(device, ct) is not null;
        return await RunInferenceAsync(device, (inference, token) => inference.InferHistoryAsync(device, token), ct) && given;
    }

    /// <summary>The device is saved whether or not this works, so a failure is logged and does not reach the caller.</summary>
    private async Task<bool> RunInferenceAsync(
        PatientDevice device, Func<ISensorSessionInferenceService, CancellationToken, Task> work, CancellationToken ct)
    {
        if (tenants.Context is not { } tenant)
            return true;

        try
        {
            await sessionInference.RunAsync(tenant, work, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Sensor session inference failed for device {DeviceId}", device.Id);
            return false;
        }
    }
}
