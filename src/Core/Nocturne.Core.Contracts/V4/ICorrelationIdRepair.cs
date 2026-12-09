namespace Nocturne.Core.Contracts.V4;

/// <summary>
/// Repairs the correlation ids a batch decomposer wrote across the records of many source records: gives
/// each legacy id its own, and moves the device status extras row that survived each batch onto the
/// status it belongs to.
/// </summary>
public interface ICorrelationIdRepair
{
    /// <summary>
    /// Repairs every correlation id the caller's tenant holds across different legacy ids, none of whose
    /// records a connector wrote, in pages of whole batches, one transaction each. The rows of one source record, in every table, get the same new id. A second run
    /// finds nothing to repair.
    /// </summary>
    Task<CorrelationIdRepairResult> RepairAsync(CancellationToken ct = default);
}

/// <param name="Batches">The correlation ids that were shared across legacy ids, none of them written by a connector.</param>
/// <param name="SourceRecords">The (correlation id, legacy id) pairs, each given an id of its own.</param>
/// <param name="ExtrasMoved">The extras rows moved onto the one status whose snapshots carry their timestamp.</param>
/// <param name="ExtrasWithoutOwner">The extras rows no status of their batch carries the timestamp of, left in place.</param>
/// <param name="ExtrasWithSeveralOwners">The extras rows more than one status carries the timestamp of, left in place.</param>
/// <param name="SensorStateReportsMoved">The sensor state reports that followed their moved extras row.</param>
public sealed record CorrelationIdRepairResult(
    int Batches, int SourceRecords, int ExtrasMoved, int ExtrasWithoutOwner, int ExtrasWithSeveralOwners,
    int SensorStateReportsMoved)
{
    /// <summary>The sum of two page results.</summary>
    public static CorrelationIdRepairResult operator +(CorrelationIdRepairResult a, CorrelationIdRepairResult b) =>
        new(a.Batches + b.Batches, a.SourceRecords + b.SourceRecords, a.ExtrasMoved + b.ExtrasMoved,
            a.ExtrasWithoutOwner + b.ExtrasWithoutOwner, a.ExtrasWithSeveralOwners + b.ExtrasWithSeveralOwners,
            a.SensorStateReportsMoved + b.SensorStateReportsMoved);
}
