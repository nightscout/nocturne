namespace Nocturne.Core.Contracts.V4;

/// <summary>
/// Stores the hashes a pulled copy names a treatment's record by, on the rows of the caller's tenant that were written
/// before their columns, table by table in history order, one bounded window per call.
/// </summary>
public interface IWireHashBackfill
{
    /// <summary>
    /// The <c>job_ledger</c> name of the per-tenant job that walks the tables twice and then reads what changed since. Its
    /// cursor's page is the table, and from the second walk on the complement of it, which is negative.
    /// </summary>
    const string JobName = "wire-hash-backfill-v3";

    /// <summary>Hashes the legacy ids of the next window of rows from <paramref name="position"/>.</summary>
    Task<WireHashBackfillStep> RunAsync(WireHashBackfillPosition position, CancellationToken ct = default);
}

/// <param name="Table">The index of the table the window is in.</param>
/// <param name="At">The <c>sys_updated_at</c> of the row the window starts after.</param>
/// <param name="After">The id of the row the window starts after.</param>
public sealed record WireHashBackfillPosition(int Table, DateTime At, Guid After)
{
    /// <summary>The start of the first table.</summary>
    public static WireHashBackfillPosition Start { get; } = new(0, DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), Guid.Empty);
}

/// <param name="Next">Where the next window starts, or null after the last table.</param>
/// <param name="Hashed">The rows given a hash.</param>
public sealed record WireHashBackfillStep(WireHashBackfillPosition? Next, int Hashed);
