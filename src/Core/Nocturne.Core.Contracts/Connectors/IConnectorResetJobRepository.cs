using Nocturne.Core.Models.Connectors;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// Stores platform-admin connector cursor reset jobs. A job is its record: what it was asked to do,
/// how far it has come and how it ended, so any process can answer for it, end it or go on with it.
/// </summary>
/// <remarks>
/// <para>
/// <c>connector_reset_jobs</c> is operator metadata, not tenant data: it has no tenant policy and is
/// read across tenants on a platform context.
/// </para>
/// <para>
/// No method here writes a job that has ended. An older version beside this one writes without that
/// check, and only to jobs it started itself. <see cref="AdvanceAsync"/> writes only over the revision its
/// caller last saw, so a holder whose lease was lost cannot overwrite the next one.
/// </para>
/// </remarks>
public interface IConnectorResetJobRepository
{
    /// <summary>The job's record, or null when none is stored.</summary>
    Task<ConnectorResetJobRecord?> FindAsync(Guid jobId, CancellationToken ct);

    /// <summary>
    /// The tenant's oldest live job that <see cref="StartAsync"/> stored, or null when it has none. A
    /// record without a request is an older version's, which only the process that made it can run.
    /// </summary>
    Task<ConnectorResetJobRecord?> OldestLiveAsync(Guid tenantId, CancellationToken ct);

    /// <summary>
    /// Stores <paramref name="job"/> and requests <paramref name="ledgerJob"/> for its tenant in one
    /// transaction, so no job is left waiting for a run nothing asked for.
    /// </summary>
    Task StartAsync(ConnectorResetJobRecord job, string ledgerJob, CancellationToken ct);

    /// <summary>
    /// Stores the state and progress of <paramref name="job"/> under the next revision, if it is still
    /// live at <see cref="ConnectorResetJobRecord.Revision"/>.
    /// </summary>
    /// <returns>Whether it was; false leaves the record as it is.</returns>
    Task<bool> AdvanceAsync(ConnectorResetJobRecord job, CancellationToken ct);

    /// <summary>Ends the job in <paramref name="state"/> if it is still live, whoever runs it.</summary>
    /// <returns>Whether it was live.</returns>
    Task<bool> EndAsync(
        Guid jobId, ConnectorResetJobState state, string? errorMessage, DateTime endedAt, CancellationToken ct);
}
