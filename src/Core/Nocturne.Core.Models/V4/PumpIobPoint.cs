namespace Nocturne.Core.Models.V4;

/// <summary>
/// Slim projection of a <see cref="PumpSnapshot"/> carrying only the pump-reported IOB, as
/// <see cref="ApsIobCobPoint"/> does for APS snapshots.
/// </summary>
/// <param name="Timestamp">Snapshot timestamp (UTC).</param>
/// <param name="Iob">Pump-reported total IOB, or <c>null</c> when the snapshot carried none.</param>
/// <param name="BolusIob">Pump-reported bolus IOB, or <c>null</c> when the snapshot carried none.</param>
/// <param name="Device">The device that uploaded the snapshot.</param>
/// <param name="CorrelationId">Shared with the APS snapshot of the same device status.</param>
public readonly record struct PumpIobPoint(
    DateTime Timestamp, double? Iob, double? BolusIob, string? Device, Guid? CorrelationId)
{
    /// <summary>
    /// The one domain-side projection; <c>PumpSnapshotRepository.GetIobPointsAsync</c> projects the same fields
    /// in SQL, and an integration test pins the two together.
    /// </summary>
    public static PumpIobPoint Of(PumpSnapshot snapshot) =>
        new(snapshot.Timestamp, snapshot.Iob, snapshot.BolusIob, snapshot.Device, snapshot.CorrelationId);
}
