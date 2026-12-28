using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Devices;

/// <summary>
/// Service to provide device age information using the V4 DeviceEvents system
/// </summary>
public interface IDeviceAgeService
{
    /// <summary>
    /// Get cannula/site age (CAGE). <paramref name="prefs"/> controls the warning and alert thresholds.
    /// <paramref name="patientDeviceId"/> limits the device events read to those of one registered patient
    /// device; null uses the most recent matching event tenant-wide.
    /// </summary>
    Task<DeviceAgeInfo> GetCannulaAgeAsync(DeviceAgePreferences prefs, Guid? patientDeviceId = null, CancellationToken ct = default);

    /// <summary>
    /// Get sensor age (SAGE). Returns a composite with both start and change events.
    /// <paramref name="prefs"/> controls the warning and alert thresholds.
    /// <paramref name="patientDeviceId"/> limits the device events read to those of one registered patient
    /// device; null uses the most recent matching event tenant-wide.
    /// </summary>
    /// <returns>Sensor age information including both the session start and the most recent warm-up.</returns>
    Task<SensorAgeInfo> GetSensorAgeAsync(DeviceAgePreferences prefs, Guid? patientDeviceId = null, CancellationToken ct = default);

    /// <summary>
    /// Get insulin reservoir age (IAGE). <paramref name="prefs"/> controls the warning and alert
    /// thresholds. <paramref name="patientDeviceId"/> limits the device events read to those of one
    /// registered patient device; null uses the most recent matching event tenant-wide.
    /// </summary>
    Task<DeviceAgeInfo> GetInsulinAgeAsync(DeviceAgePreferences prefs, Guid? patientDeviceId = null, CancellationToken ct = default);

    /// <summary>
    /// Get pump battery age (BAGE). <paramref name="prefs"/> controls the warning and alert thresholds.
    /// <paramref name="patientDeviceId"/> limits the device events read to those of one registered patient
    /// device; null uses the most recent matching event tenant-wide.
    /// </summary>
    Task<DeviceAgeInfo> GetBatteryAgeAsync(DeviceAgePreferences prefs, Guid? patientDeviceId = null, CancellationToken ct = default);
}
