using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IConnectorResetJobRepository"/> over <see cref="NocturneDbContext"/>, one context per
/// call. Each write after the first is one conditional statement.
/// </summary>
/// <remarks>Registered transient, like the factory it holds.</remarks>
public class ConnectorResetJobRepository : IConnectorResetJobRepository
{
    private static readonly string[] s_liveStates = [.. ConnectorResetJobStates.LiveNames];

    private readonly INocturneDbContextFactory _contexts;

    /// <summary>A repository whose calls each open their own context and save what they write.</summary>
    public ConnectorResetJobRepository(INocturneDbContextFactory contexts)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    /// <inheritdoc/>
    public virtual async Task<ConnectorResetJobRecord?> FindAsync(Guid jobId, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        var job = await db.ConnectorResetJobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);
        return job is null ? null : RecordOf(job);
    }

    /// <inheritdoc/>
    public virtual async Task<ConnectorResetJobRecord?> OldestLiveAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        var job = await db.ConnectorResetJobs.AsNoTracking()
            .Where(j => j.TenantId == tenantId && j.RequestJson != null && s_liveStates.Contains(j.State))
            .OrderBy(j => j.CreatedAt).ThenBy(j => j.Id)
            .FirstOrDefaultAsync(ct);
        return job is null ? null : RecordOf(job);
    }

    /// <inheritdoc/>
    public virtual async Task StartAsync(ConnectorResetJobRecord job, string ledgerJob, CancellationToken ct)
    {
        await using var db = await _contexts.CreateForTenantAsync(job.TenantId, ct);
        await db.ExecuteInTransactionAsync(async token =>
        {
            db.ConnectorResetJobs.Add(new ConnectorResetJobEntity
            {
                Id = job.Id,
                TenantId = job.TenantId,
                TenantSlug = job.TenantSlug,
                State = job.State,
                CreatedAt = job.CreatedAt,
                StartedAt = job.StartedAt,
                CompletedAt = job.CompletedAt,
                ErrorMessage = job.ErrorMessage,
                TotalConnectors = job.TotalConnectors,
                CompletedConnectors = job.CompletedConnectors,
                ConnectorsJson = job.ConnectorsJson,
                RequestJson = job.RequestJson,
                Revision = job.Revision,
                Interruptions = job.Interruptions,
            });
            await db.SaveChangesAsync(token);
            await JobLedgerRepository.RequestInTransactionAsync(db, ledgerJob, token);
            return job.Id;
        }, verifySucceeded: (id, token) => db.ConnectorResetJobs.AnyAsync(j => j.Id == id, token), ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> AdvanceAsync(ConnectorResetJobRecord job, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.ConnectorResetJobs
            .Where(j => j.Id == job.Id && j.Revision == job.Revision && s_liveStates.Contains(j.State))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, job.State)
                .SetProperty(j => j.StartedAt, job.StartedAt)
                .SetProperty(j => j.CompletedAt, job.CompletedAt)
                .SetProperty(j => j.ErrorMessage, job.ErrorMessage)
                .SetProperty(j => j.CompletedConnectors, job.CompletedConnectors)
                .SetProperty(j => j.ConnectorsJson, job.ConnectorsJson)
                .SetProperty(j => j.Interruptions, job.Interruptions)
                .SetProperty(j => j.Revision, j => j.Revision + 1),
                ct) > 0;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> EndAsync(
        Guid jobId, ConnectorResetJobState state, string? errorMessage, DateTime endedAt, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        var ended = state.ToString();
        DateTime? completedAt = endedAt;
        return await db.ConnectorResetJobs
            .Where(j => j.Id == jobId && s_liveStates.Contains(j.State))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, ended)
                .SetProperty(j => j.CompletedAt, completedAt)
                .SetProperty(j => j.ErrorMessage, errorMessage)
                .SetProperty(j => j.Revision, j => j.Revision + 1),
                ct) > 0;
    }

    private static ConnectorResetJobRecord RecordOf(ConnectorResetJobEntity job) => new(
        job.Id,
        job.TenantId,
        job.TenantSlug,
        job.State,
        job.CreatedAt,
        job.StartedAt,
        job.CompletedAt,
        job.ErrorMessage,
        job.TotalConnectors,
        job.CompletedConnectors,
        job.ConnectorsJson,
        job.RequestJson,
        job.Revision,
        job.Interruptions);
}
