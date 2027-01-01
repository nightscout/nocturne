namespace Nocturne.Core.Contracts.V4;

/// <summary>
/// Stores the hashes a pulled copy names a treatment's record by, on the rows of the caller's tenant that were written
/// before their columns, table by table in history order, one bounded window per call.
/// </summary>
public interface IWireHashBackfill
{
    /// <summary>
    /// The <c>job_ledger</c> name of the per-tenant job that walks the tables twice and then reads what changed since. Its
    /// cursor's page is the table, and negative once the first walk is done.
    /// </summary>
    const string JobName = "wire-hash-backfill-v3";

    /// <summary>Hashes the legacy ids of the next window of rows from <paramref name="position"/>.</summary>
    Task<TableWalkStep> RunAsync(TableWalkPosition position, CancellationToken ct = default);
}
