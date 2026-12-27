using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Repository for <see cref="SensorStateReport"/> records, what device statuses reported about the
/// CGM sensor. A status's row is keyed by its correlation id, as its <see cref="DeviceStatusExtras"/>
/// row is: a create whose correlation id a stored row holds, live or deleted by the user, is skipped.
/// </summary>
public interface ISensorStateReportRepository : IBulkCreateRepository<SensorStateReport>
{
    /// <summary>
    /// The newest live report that states a sensor state, mapped or not, of <paramref name="device"/> under <paramref name="dataSource"/> stored by
    /// <paramref name="asOf"/>, whose timestamp and arrival are both at or after <paramref name="since"/>,
    /// with its arrival; null when there is none.
    /// </summary>
    /// <remarks>
    /// A report dated ahead of <paramref name="asOf"/>, however far, is read from the write that stores
    /// it, and counts from its arrival. Newest is by arrival
    /// (<see cref="ArrivedSensorStateReport.ArrivedAt"/>), so a report dated ahead does not outrank a
    /// newer one. Of reports that arrived at the same instant, a state that is not ok wins, then no
    /// state, then ok, then the lower id, so the pick never depends on row order. Only a state that is
    /// not ok holds a glucose rule, so a report that flagged the sensor is not outvoted by one that
    /// arrived with it; no state ranks above ok since it claims nothing about the sensor.
    /// </remarks>
    Task<ArrivedSensorStateReport?> GetNewestAsync(
        string device, string dataSource, DateTime since, DateTime asOf, CancellationToken ct = default);

    /// <summary>
    /// The last transmitter battery and sensor life the live reports state, at any age and from any device
    /// and source. Each is looked for on its own, since a status may state only one of them, and newest is by
    /// arrival, as for <see cref="GetNewestAsync"/>.
    /// </summary>
    Task<LastSensorReadings> GetLastReadingsAsync(CancellationToken ct = default);

    /// <summary>
    /// The live reports of every device <see cref="GetNewestAsync"/> can find for a <c>since</c> at or after
    /// <paramref name="since"/> and an <c>asOf</c> at or before <paramref name="asOf"/>, in the order it picks by, so
    /// for each such pair the first that matches it (<see cref="SensorStateReportWindow.NewestOf"/>) is what it returns.
    /// </summary>
    Task<IReadOnlyList<ArrivedSensorStateReport>> GetWindowAsync(DateTime since, DateTime asOf, CancellationToken ct = default);

    /// <summary>
    /// The live reports of a sensor warming up, from any source, dated in
    /// [<paramref name="from"/>, <paramref name="to"/>), oldest first. A report names no patient
    /// device, so what it says of a device is judged by its source.
    /// </summary>
    Task<IReadOnlyList<WarmingUpReport>> GetWarmingUpReportsAsync(DateTime from, DateTime to, CancellationToken ct = default);

    /// <summary>The live reports of the statuses with the given correlation ids.</summary>
    Task<IEnumerable<SensorStateReport>> GetByCorrelationIdsAsync(IEnumerable<Guid> correlationIds, CancellationToken ct = default);

    /// <inheritdoc cref="IV4Repository{T}.UpdateAsync"/>
    Task<SensorStateReport> UpdateAsync(Guid id, SensorStateReport model, WriteOrigin origin, CancellationToken ct = default);

    /// <summary>Delete the report of the status with the given correlation id.</summary>
    /// <returns>Number of records deleted.</returns>
    Task<int> DeleteByCorrelationIdAsync(Guid correlationId, WriteOrigin origin, CancellationToken ct = default);
}

/// <summary>The last known readings of the sensor's hardware, each null when none was ever reported.</summary>
/// <param name="TransmitterBatteryPercent">The transmitter's battery, in percent.</param>
/// <param name="SensorLifeLeftMinutes">The life the sensor said it had left, in minutes.</param>
public sealed record LastSensorReadings(SensorReading? TransmitterBatteryPercent, SensorReading? SensorLifeLeftMinutes);

/// <summary>A value with when it arrived (<see cref="ArrivedSensorStateReport.ArrivedAt"/>).</summary>
public sealed record SensorReading(int Value, DateTime ArrivedAt);

/// <summary>A report of a sensor warming up: when, and the source that reported it.</summary>
/// <param name="Timestamp">When the report is dated.</param>
/// <param name="DataSource">The source that reported it, or null when it names none.</param>
public sealed record WarmingUpReport(DateTime Timestamp, string? DataSource);
