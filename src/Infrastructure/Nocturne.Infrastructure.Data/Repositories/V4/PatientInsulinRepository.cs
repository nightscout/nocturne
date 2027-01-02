using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing patient insulin records (insulin types used) in the database.
/// </summary>
public class PatientInsulinRepository : IPatientInsulinRepository
{
    private readonly INocturneDbContextFactory _contextFactory;
    private readonly ILogger<PatientInsulinRepository> _logger;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the <see cref="PatientInsulinRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="time">The clock that stamps each write.</param>
    public PatientInsulinRepository(
        INocturneDbContextFactory contextFactory,
        ILogger<PatientInsulinRepository> logger,
        TimeProvider time)
    {
        _contextFactory = contextFactory;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// Gets all patient insulin records.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of patient insulins.</returns>
    public async Task<IEnumerable<PatientInsulin>> GetAllAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entities = await ctx.PatientInsulins
            .AsNoTracking()
            .OrderByDescending(e => e.IsCurrent)
            .ThenByDescending(e => e.StartDate)
            .ToListAsync(ct);

        return entities.Select(PatientInsulinMapper.ToDomainModel);
    }

    /// <summary>
    /// Gets all currently used patient insulins.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of current patient insulins.</returns>
    public async Task<IEnumerable<PatientInsulin>> GetCurrentAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entities = await ctx.PatientInsulins
            .AsNoTracking()
            .Where(e => e.IsCurrent)
            .OrderByDescending(e => e.StartDate)
            .ToListAsync(ct);

        return entities.Select(PatientInsulinMapper.ToDomainModel);
    }

    /// <summary>
    /// Gets a patient insulin record by its unique identifier.
    /// </summary>
    /// <param name="id">The unique identifier.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The patient insulin record, or null if not found.</returns>
    public async Task<PatientInsulin?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientInsulins.FindAsync([id], ct);
        return entity is null ? null : PatientInsulinMapper.ToDomainModel(entity);
    }

    /// <summary>
    /// Creates a new patient insulin record.
    /// </summary>
    /// <returns>The created patient insulin record.</returns>
    public async Task<PatientInsulin> CreateAsync(PatientInsulin model, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = PatientInsulinMapper.ToEntity(model);
        ctx.PatientInsulins.Add(entity);
        await ctx.SaveChangesAsync(ct);
        return PatientInsulinMapper.ToDomainModel(entity);
    }

    /// <summary>
    /// Updates an existing patient insulin record.
    /// </summary>
    /// <returns>The updated patient insulin record.</returns>
    public async Task<PatientInsulin> UpdateAsync(Guid id, PatientInsulin model, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientInsulins.FindAsync([id], ct)
            ?? throw new KeyNotFoundException($"PatientInsulin {id} not found");

        PatientInsulinMapper.UpdateEntity(entity, model);
        await ctx.SaveChangesAsync(ct);
        return PatientInsulinMapper.ToDomainModel(entity);
    }

    /// <summary>
    /// Deletes a patient insulin record by its unique identifier.
    /// </summary>
    public async Task DeleteAsync(Guid id, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientInsulins.FindAsync([id], ct)
            ?? throw new KeyNotFoundException($"PatientInsulin {id} not found");

        entity.DeletedAt = _time.GetUtcNow().UtcDateTime;
        await ctx.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task<PatientInsulin> RestoreAsync(Guid id, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return PatientInsulinMapper.ToDomainModel(await ctx.RestoreDeletedAsync<PatientInsulinEntity>(id, nameof(PatientInsulin), ct));
    }

    /// <inheritdoc />
    public async Task<BulkRestoreResult<PatientInsulin>> BulkRestoreAsync(IEnumerable<Guid> ids, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return (await ctx.RestoreDeletedAsync<PatientInsulinEntity>(ids, nameof(PatientInsulin), ct)).Map(PatientInsulinMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<PatientInsulin>> GetDeletedAsync(int limit, int offset, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return (await ctx.GetDeletedAsync<PatientInsulinEntity>(limit, offset, ct)).Select(PatientInsulinMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<int> CountDeletedAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.CountDeletedAsync<PatientInsulinEntity>(ct);
    }

    /// <summary>
    /// Gets the primary bolus insulin currently in use.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The primary bolus insulin, or null if none found.</returns>
    public Task<PatientInsulin?> GetPrimaryBolusInsulinAsync(CancellationToken ct = default) =>
        HistoryReadWindow.HeldAsync(this, "primary bolus insulin", () => ReadPrimaryBolusInsulinAsync(ct));

    private async Task<PatientInsulin?> ReadPrimaryBolusInsulinAsync(CancellationToken ct)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientInsulins
            .AsNoTracking()
            .Where(e => e.IsCurrent && e.IsPrimary && (e.Role == "Bolus" || e.Role == "Both"))
            // Two hold the mark until SetPrimaryAsync follows the write that stored the second, or after a restore.
            .OrderByDescending(e => e.SysUpdatedAt)
            .ThenBy(e => e.Id)
            .FirstOrDefaultAsync(ct);

        return entity is null ? null : PatientInsulinMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task SetPrimaryAsync(Guid insulinId, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        await ctx.ExecuteInTransactionAsync(async token =>
        {
            await LockForPrimaryAsync(ctx, token);
            var target = await ctx.PatientInsulins.SingleOrDefaultAsync(e => e.Id == insulinId, token)
                ?? throw new KeyNotFoundException($"PatientInsulin {insulinId} not found");

            string[] rolesToClear = target.Role switch
            {
                "Bolus" => ["Bolus", "Both"],
                // One for both stays the primary bolus insulin, which gives insulin on board its action time.
                "Basal" => ["Basal"],
                "Both" => ["Bolus", "Basal", "Both"],
                _ => [target.Role],
            };

            var conflicting = await ctx.PatientInsulins
                .Where(e => e.Id != insulinId && e.IsPrimary && rolesToClear.Contains(e.Role))
                // One that is not in use serves nothing, so it takes the mark from none that is.
                .Where(e => target.IsCurrent || !e.IsCurrent)
                .ToListAsync(token);

            foreach (var entity in conflicting)
            {
                entity.IsPrimary = false;
                entity.SysUpdatedAt = _time.GetUtcNow().UtcDateTime;
            }

            target.IsPrimary = true;
            target.SysUpdatedAt = _time.GetUtcNow().UtcDateTime;

            await ctx.SaveChangesAsync(token);
        }, ct);
    }

    private const int PrimaryLockClass = 0x5049_4E53;

    /// <summary>
    /// Keeps two writes from each clearing the primary that the other sets. Taken before the insulins are read.
    /// </summary>
    private static Task LockForPrimaryAsync(NocturneDbContext ctx, CancellationToken ct) =>
        ctx.LockForTransactionAsync(PrimaryLockClass, ctx.TenantId, ct);

    /// <inheritdoc />
    public async Task<(MirroredRows Rows, int SkippedDeleted)> MirrorAsync(
        IReadOnlyList<PatientInsulin> insulins, IReadOnlyCollection<Guid> copiedBefore, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.ExecuteInTransactionAsync(async token =>
        {
            await LockForPrimaryAsync(ctx, token);
            if (await ctx.FindOrAddCopiesAsync([.. insulins.Select(PatientInsulinMapper.ToEntity)], copiedBefore, token) is not { } mirrored)
                return (MirroredRows.None, 0);

            var own = mirrored.Own.Select(PatientInsulinMapper.ToDomainModel).ToList();
            foreach (var insulin in insulins)
            {
                if (!mirrored.Copies.TryGetValue(insulin.Id, out var copy))
                    continue;

                PatientInsulinMapper.UpdateEntity(copy, insulin);
                copy.IsPrimary = insulin.IsPrimary && !insulin.LeavesPrimaryTo(own);
                if (!copy.IsPrimary)
                    continue;
                foreach (var gone in mirrored.Withdrawn.Where(gone => insulin.SharesRoleWith(PatientInsulinMapper.ToDomainModel(gone))))
                    gone.IsPrimary = false;
            }

            await ctx.SaveChangesAsync(token);
            return (mirrored.Rows, mirrored.SkippedDeleted);
        }, ct: ct);
    }
}
