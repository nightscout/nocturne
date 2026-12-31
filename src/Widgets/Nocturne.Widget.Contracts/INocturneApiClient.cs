using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Widget.Contracts;

/// <summary>
/// Device ages returned by <c>/api/v4/deviceage/all</c>: cannula (CAGE), sensor (SAGE),
/// insulin reservoir (IAGE), and pump battery (BAGE).
/// </summary>
public class DeviceAgesResponse
{
    /// <summary>Cannula/infusion-site age.</summary>
    public DeviceAgeInfo? Cage { get; set; }

    /// <summary>Sensor age (start and change events).</summary>
    public SensorAgeInfo? Sage { get; set; }

    /// <summary>Insulin reservoir age.</summary>
    public DeviceAgeInfo? Iage { get; set; }

    /// <summary>Pump battery age.</summary>
    public DeviceAgeInfo? Bage { get; set; }
}

/// <summary>
/// The reads of the Nocturne API that <see cref="Live.LiveSummary"/> does not do. Each throws when the server refuses
/// the account (<see cref="AccessRefusal"/>), and gives null on every other failure.
/// </summary>
public interface INocturneApiClient
{
    /// <summary>
    /// Gets multi-period glucose statistics (1/3/7/30/90 days) from the V4 statistics endpoint.
    /// The server caches the result, so frequent widget refreshes are cheap.
    /// </summary>
    /// <returns>Multi-period statistics, or null if unavailable.</returns>
    Task<MultiPeriodStatistics?> GetStatisticsAsync();

    /// <summary>
    /// Gets the current device ages (cannula, sensor, insulin, battery) from the V4 device-age endpoint.
    /// </summary>
    /// <returns>Device ages, or null if unavailable.</returns>
    Task<DeviceAgesResponse?> GetDeviceAgesAsync();

    /// <summary>
    /// Gets the most recent APS/loop algorithm snapshot for loop-status display. The request is given up after
    /// <see cref="Live.LiveSummary.ReadLimit"/>, since the card keeps its old values until it ends.
    /// </summary>
    /// <returns>A single-item page with the latest snapshot, or null if unavailable.</returns>
    Task<PaginatedResponse<ApsSnapshot>?> GetLoopStatusAsync();
}
