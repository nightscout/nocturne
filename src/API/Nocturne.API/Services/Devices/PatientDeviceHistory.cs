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
    /// Gives each device written just now (<see cref="IPatientDeviceRepository.GetUnexplainedAsync"/>, within
    /// <see cref="IPatientDeviceRepository.ExplainDelay"/>) the records it now explains. The writer calls it once all its
    /// devices are stored: a record that two of them could have sent is given to neither.
    /// </summary>
    /// <remarks>
    /// A failure is logged and does not keep the devices after it from their records. The job tries the device again
    /// (<see cref="ExplainOverdueAsync"/>), so the writer has nothing to do about it.
    /// </remarks>
    Task ExplainWrittenAsync(CancellationToken ct);

    /// <summary>
    /// <see cref="ExplainWrittenAsync"/> for the devices whose writer had its time and did not finish them, which is the
    /// work of <see cref="IPatientDeviceRepository.ExplainRequestedJob"/>.
    /// </summary>
    /// <returns>Whether none is left. One written just now is left to its writer.</returns>
    /// <exception cref="InvalidOperationException">A device could not be finished. The others were gone through.</exception>
    Task<bool> ExplainOverdueAsync(CancellationToken ct);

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

    public async Task ExplainWrittenAsync(CancellationToken ct) =>
        await ExplainEachAsync((await UnexplainedAsync(ct))[false], ct);

    public async Task<bool> ExplainOverdueAsync(CancellationToken ct)
    {
        var devices = await UnexplainedAsync(ct);
        var failed = await ExplainEachAsync(devices[true], ct);
        return failed == 0
            ? !devices[false].Any()
            : throw new InvalidOperationException($"{failed} device(s) could not be given their records.");
    }

    /// <summary>The unexplained devices, by whether they are the job's.</summary>
    private async Task<ILookup<bool, UnexplainedDevice>> UnexplainedAsync(CancellationToken ct)
    {
        var overdue = time.GetUtcNow().UtcDateTime - IPatientDeviceRepository.ExplainDelay;
        return (await patientDevices.GetUnexplainedAsync(ct)).ToLookup(device => device.Since <= overdue);
    }

    /// <returns>How many could not be finished.</returns>
    private async Task<int> ExplainEachAsync(IEnumerable<UnexplainedDevice> devices, CancellationToken ct)
    {
        var failed = 0;
        foreach (var unexplained in devices)
        {
            try
            {
                if (await ExplainAsync(unexplained.Device, ct))
                {
                    await patientDevices.MarkExplainedAsync(unexplained, ct);
                    continue;
                }
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Failed to give device {DeviceId} its records", unexplained.Device.Id);
            }

            failed++;
        }

        return failed;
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
