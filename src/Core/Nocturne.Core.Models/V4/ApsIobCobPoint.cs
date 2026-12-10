namespace Nocturne.Core.Models.V4;

/// <summary>
/// Slim projection of an <see cref="ApsSnapshot"/> carrying only the device-reported IOB/COB
/// needed by the chart pipeline. Fetching full snapshots there would round-trip every prediction
/// and decision JSON blob (several KB per row) on each chart-data request.
/// </summary>
/// <param name="Timestamp">Snapshot timestamp (UTC).</param>
/// <param name="Iob">Device-reported total IOB, or <c>null</c> when the snapshot carried none.</param>
/// <param name="Cob">The snapshot's stored COB column, or <c>null</c> when it carried none.</param>
/// <param name="ClosedLoop">The snapshot's <see cref="ApsSnapshot.ClosedLoop"/>.</param>
/// <param name="CobFacts">What beside <paramref name="Cob"/> decides the device COB; read by the device COB rule.</param>
/// <param name="IobMills">When the device computed its IOB (<see cref="ApsStoredColumns.IobMills(AidAlgorithm, string?, string?, string?)"/>).</param>
/// <param name="BolusIob">The snapshot's <see cref="ApsSnapshot.BolusIob"/>.</param>
/// <param name="BasalIob">The snapshot's <see cref="ApsSnapshot.BasalIob"/>.</param>
/// <param name="IobActivity">The insulin activity the device reported with its IOB (<see cref="ApsStoredColumns.IobActivity(AidAlgorithm, string?)"/>).</param>
/// <param name="Device">The device that uploaded the snapshot.</param>
/// <param name="CorrelationId">Shared with the pump snapshot of the same device status.</param>
public readonly record struct ApsIobCobPoint(
    DateTime Timestamp, double? Iob, double? Cob, bool? ClosedLoop, ApsCobFacts CobFacts,
    long? IobMills,
    double? BolusIob,
    double? BasalIob,
    double? IobActivity,
    string? Device,
    Guid? CorrelationId);
