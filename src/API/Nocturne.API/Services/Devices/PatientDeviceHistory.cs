using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Multitenancy;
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
    /// Gives the records <paramref name="device"/> now explains to it, when it is new (<paramref name="previous"/> is
    /// null) or an edit changed which those are.
    /// </summary>
    /// <returns>
    /// Whether all of it was done. False when records could not be matched or the sensor sessions not be inferred, both
    /// of which are logged. A failure to read or write the records throws.
    /// </returns>
    Task<bool> ExplainAsync(PatientDevice? previous, PatientDevice device, CancellationToken ct);

    /// <summary>
    /// Takes back the sensor sessions inferred for <paramref name="device"/>
    /// (<see cref="ISensorSessionInferenceService.ForgetDeviceAsync"/>), which is about to be deleted.
    /// </summary>
    Task ForgetAsync(PatientDevice device, CancellationToken ct);
}

/// <inheritdoc />
internal sealed class PatientDeviceHistory(
    IDeviceService devices,
    IDeviceReattributionService reattribution,
    ISensorSessionInferenceRunner sessionInference,
    ITenantAccessor tenants,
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

    public async Task<bool> ExplainAsync(PatientDevice? previous, PatientDevice device, CancellationToken ct)
    {
        if (previous is not null && !ChangesWhatItExplains(previous, device))
            return true;

        var given = await reattribution.ReattributeForDeviceAsync(device, ct) is not null;
        var inferred = (previous?.DeviceCategory != DeviceCategory.CGM && device.DeviceCategory != DeviceCategory.CGM)
            || await RunInferenceAsync(device, (inference, token) => inference.InferHistoryAsync(device, token), ct);
        return given && inferred;
    }

    public Task ForgetAsync(PatientDevice device, CancellationToken ct) =>
        device.DeviceCategory == DeviceCategory.CGM
            ? RunInferenceAsync(device, (inference, token) => inference.ForgetDeviceAsync(device, token), ct)
            : Task.CompletedTask;

    /// <summary>
    /// Whether an edit changes which records the device explains, so its attribution and sensor
    /// session history are worth redoing. A rename, a note or a reorder is not.
    /// </summary>
    internal static bool ChangesWhatItExplains(PatientDevice previous, PatientDevice updated) =>
        previous.DeviceCategory != updated.DeviceCategory
        || previous.CatalogId != updated.CatalogId
        || previous.StartDate != updated.StartDate
        || previous.EndDate != updated.EndDate
        || previous.Manufacturer != updated.Manufacturer
        || previous.SerialNumber != updated.SerialNumber;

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
