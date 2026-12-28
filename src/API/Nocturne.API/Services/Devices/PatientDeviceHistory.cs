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
    /// all its devices are stored: a record that two of them could have sent is given to neither.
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

    /// <summary>
    /// Takes back the sensor sessions inferred for <paramref name="device"/>
    /// (<see cref="ISensorSessionInferenceService.ForgetDeviceAsync"/>), which is about to be deleted.
    /// </summary>
    Task ForgetAsync(PatientDevice device, CancellationToken ct);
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

    public async Task ExplainWrittenAsync(IReadOnlyCollection<Guid> written, CancellationToken ct) =>
        await ExplainEachAsync(
            (await patientDevices.GetUnexplainedAsync(ct)).Where(device => written.Contains(device.Device.Id) && !IsOverdue(device)), ct);

    public async Task<DateTimeOffset?> ExplainOverdueAsync(CancellationToken ct)
    {
        var failed = await ExplainEachAsync((await patientDevices.GetUnexplainedAsync(ct)).Where(IsOverdue), ct);
        if (failed > 0)
            throw new InvalidOperationException($"{failed} device(s) could not be given their records.");

        return (await patientDevices.GetUnexplainedAsync(ct)).FirstOrDefault() is { } next
            ? new DateTimeOffset(next.Since, TimeSpan.Zero) + IPatientDeviceRepository.ExplainDelay
            : null;
    }

    private bool IsOverdue(UnexplainedDevice device) =>
        device.Since <= time.GetUtcNow().UtcDateTime - IPatientDeviceRepository.ExplainDelay;

    /// <returns>How many could not be finished.</returns>
    private async Task<int> ExplainEachAsync(IEnumerable<UnexplainedDevice> devices, CancellationToken ct)
    {
        var failed = 0;
        foreach (var listed in devices.ToList())
        {
            try
            {
                // The devices before it can take minutes, in which this one can be changed, deleted or finished.
                if (!await IsStillListedAsync(listed, ct))
                    continue;

                if (await ExplainAsync(listed.Device, ct))
                {
                    var current = reader.IsHistoryClamped
                        ? await IsStillListedAsync(listed, ct)
                        : await patientDevices.MarkExplainedAsync(listed, ct);
                    if (!current)
                        await RedoAsync(listed.Device, ct);
                    continue;
                }
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Failed to give device {DeviceId} its records", listed.Device.Id);
            }

            failed++;
        }

        return failed;
    }

    private async Task<bool> IsStillListedAsync(UnexplainedDevice device, CancellationToken ct) =>
        (await patientDevices.GetUnexplainedAsync(ct)).Any(d => d.Device.Id == device.Device.Id && d.Since == device.Since);

    /// <summary>
    /// Undoes what was done for <paramref name="device"/> as it was before a write that came meanwhile: that writer can
    /// have finished first, and the sensor sessions inferred here after it would stay.
    /// </summary>
    private async Task RedoAsync(PatientDevice device, CancellationToken ct)
    {
        if (!await patientDevices.MarkUnexplainedAsync(device.Id, ct))
            await ForgetAsync(device, ct);
    }

    /// <remarks>
    /// The inference runs for a device of every category: one that was a CGM before the change still has sensor
    /// sessions, which it takes back.
    /// </remarks>
    private async Task<bool> ExplainAsync(PatientDevice device, CancellationToken ct)
    {
        var given = await reattribution.ReattributeForDeviceAsync(device, ct) is not null;
        return await RunInferenceAsync(device, (inference, token) => inference.InferHistoryAsync(device, token), ct) && given;
    }

    public Task ForgetAsync(PatientDevice device, CancellationToken ct) =>
        device.DeviceCategory == DeviceCategory.CGM
            ? RunInferenceAsync(device, (inference, token) => inference.ForgetDeviceAsync(device, token), ct)
            : Task.CompletedTask;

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
