using Nocturne.Core.Models.Battery;

namespace Nocturne.Core.Contracts.Devices;

/// <summary>
/// Service for tracking and analyzing device battery status
/// </summary>
public interface IBatteryService
{
    /// <summary>
    /// Get the current battery status for all tracked devices. A reading counts as recent for
    /// <paramref name="recentMinutes"/> minutes.
    /// </summary>
    Task<CurrentBatteryStatus> GetCurrentBatteryStatusAsync(
        int recentMinutes = 30,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get the battery readings of one device, or of all devices when <paramref name="device"/> is null,
    /// from <paramref name="fromMills"/> to <paramref name="toMills"/> in Unix milliseconds. A null bound
    /// is open.
    /// </summary>
    Task<IEnumerable<BatteryReading>> GetBatteryReadingsAsync(
        string? device = null,
        long? fromMills = null,
        long? toMills = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Get the battery statistics of one device, or of all devices when <paramref name="device"/> is null,
    /// from <paramref name="fromMills"/> to <paramref name="toMills"/> in Unix milliseconds. A null
    /// <paramref name="fromMills"/> is 7 days ago and a null <paramref name="toMills"/> is now.
    /// </summary>
    Task<IEnumerable<BatteryStatistics>> GetBatteryStatisticsAsync(
        string? device = null,
        long? fromMills = null,
        long? toMills = null,
        CancellationToken cancellationToken = default
    );

    /// <returns>
    /// At most <paramref name="limit"/> charge cycles of one device, or of all devices when
    /// <paramref name="device"/> is null, from <paramref name="fromMills"/> to <paramref name="toMills"/>
    /// in Unix milliseconds. A null bound is open.
    /// </returns>
    Task<IEnumerable<ChargeCycle>> GetChargeCyclesAsync(
        string? device = null,
        long? fromMills = null,
        long? toMills = null,
        int limit = 100,
        CancellationToken cancellationToken = default
    );

    Task<IEnumerable<string>> GetKnownDevicesAsync(CancellationToken cancellationToken = default);
}
