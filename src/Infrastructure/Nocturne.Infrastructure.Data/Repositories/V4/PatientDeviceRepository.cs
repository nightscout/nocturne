using System.Linq.Expressions;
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
/// Repository for managing patient device records (diabetes technology used by the patient) in the database.
/// </summary>
/// <remarks>
/// A CGM's place in the priority order decides which stream each glucose bucket shows, so a write
/// that moves it requests the tenant's stream recompute in the same transaction
/// (<see cref="GlucoseStreamFlags"/>).
/// </remarks>
public class PatientDeviceRepository : IPatientDeviceRepository
{
    private readonly INocturneDbContextFactory _contextFactory;
    private readonly ILogger<PatientDeviceRepository> _logger;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of the <see cref="PatientDeviceRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="logger">The logger instance.</param>
    public PatientDeviceRepository(
        INocturneDbContextFactory contextFactory,
        ILogger<PatientDeviceRepository> logger,
        TimeProvider time)
    {
        _contextFactory = contextFactory;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// Gets all patient device records.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of patient devices.</returns>
    public async Task<IEnumerable<PatientDevice>> GetAllAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entities = await ctx.PatientDevices
            .AsNoTracking()
            .InPriorityOrder(EntityKeysFor(ctx))
            .ToListAsync(ct);

        return entities.Select(PatientDeviceMapper.ToDomainModel);
    }

    /// <summary>
    /// <see cref="PatientDevicePriority"/>'s keys on the stored device. The management list's order is the
    /// priority order, so a reorder, which persists rank = list index, does not snap back on refresh.
    /// </summary>
    private static readonly PatientDevicePriorityKeys<PatientDeviceEntity> EntityPriorityKeys = EntityKeys(
        text => EF.Functions.Collate(text, "C"));

    /// <summary>The same keys for a provider that has no collations, which compares text by code point already.</summary>
    private static readonly PatientDevicePriorityKeys<PatientDeviceEntity> NonRelationalPriorityKeys = EntityKeys(null);

    private static PatientDevicePriorityKeys<PatientDeviceEntity> EntityKeysFor(DbContext ctx) =>
        // Stryker disable once Conditional : only the Postgres and InMemory integration and API tests tell the provider's keys apart, and Stryker.NET does not run them
        ctx.Database.IsRelational() ? EntityPriorityKeys : NonRelationalPriorityKeys;

    private static PatientDevicePriorityKeys<PatientDeviceEntity> EntityKeys(
        Expression<Func<string, string>>? ordinalText) => new(
        e => e.Rank,
        e => e.StartDate,
        e => e.SysCreatedAt,
        e => e.SerialNumber,
        e => e.CatalogId,
        e => e.Model,
        e => e.Id,
        ordinalText);

    /// <summary>The current devices of <paramref name="ctx"/>, in priority order.</summary>
    internal static IQueryable<PatientDeviceEntity> InCurrentOrder(DbContext ctx, IQueryable<PatientDeviceEntity> devices) =>
        devices
            .Where(e => e.IsCurrent)
            .InPriorityOrder(EntityKeysFor(ctx));

    /// <summary>
    /// Gets all currently used patient devices.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of current patient devices.</returns>
    public async Task<IEnumerable<PatientDevice>> GetCurrentAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entities = await InCurrentOrder(ctx, ctx.PatientDevices.AsNoTracking()).ToListAsync(ct);

        return entities.Select(PatientDeviceMapper.ToDomainModel);
    }

    /// <summary>
    /// Gets patient devices that were active within a date range.
    /// </summary>
    /// <param name="from">The start of the date range.</param>
    /// <param name="to">The end of the date range.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of patient devices active in the range.</returns>
    public async Task<IEnumerable<PatientDevice>> GetByDateRangeAsync(
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var fromDate = DateOnly.FromDateTime(from);
        var toDate = DateOnly.FromDateTime(to);

        var entities = await ctx.PatientDevices
            .AsNoTracking()
            // OverlapsWindow takes a start that is always set; a null StartDate here means started before any range.
            .Where(e =>
                (e.StartDate == null || e.StartDate <= toDate) &&
                (e.EndDate == null || e.EndDate >= fromDate))
            .InPriorityOrder(EntityKeysFor(ctx))
            .ToListAsync(ct);

        return entities.Select(PatientDeviceMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PatientDevice>> GetByDeviceIdsAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken ct = default)
    {
        if (deviceIds.Count == 0)
            return [];

        var ids = deviceIds.ToList();
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entities = await ctx.PatientDevices
            .AsNoTracking()
            .Where(e => e.DeviceId != null && ids.Contains(e.DeviceId.Value))
            .OrderByDescending(e => e.StartDate)
            .ToListAsync(ct);

        return entities.Select(PatientDeviceMapper.ToDomainModel).ToList();
    }

    /// <summary>
    /// Gets a patient device record by its unique identifier.
    /// </summary>
    /// <param name="id">The unique identifier.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The patient device, or null if not found.</returns>
    public async Task<PatientDevice?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientDevices.FindAsync([id], ct);
        return entity is null ? null : PatientDeviceMapper.ToDomainModel(entity);
    }

    /// <summary>
    /// Creates a new patient device record.
    /// </summary>
    /// <returns>The created patient device record.</returns>
    public async Task<PatientDevice> CreateAsync(PatientDevice model, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = PatientDeviceMapper.ToEntity(model);
        ctx.PatientDevices.Add(entity);
        await SaveAsync(ctx, IsCgm(entity.DeviceCategory), ct);
        return PatientDeviceMapper.ToDomainModel(entity);
    }

    /// <summary>
    /// Updates an existing patient device record.
    /// </summary>
    /// <returns>The updated patient device record.</returns>
    public async Task<PatientDevice> UpdateAsync(Guid id, PatientDevice model, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientDevices.FindAsync([id], ct)
            ?? throw new KeyNotFoundException($"PatientDevice {id} not found");

        var category = entity.DeviceCategory;
        var before = EntityPriorityKeys.Snapshot(entity);
        PatientDeviceMapper.UpdateEntity(entity, model);
        // Stryker disable once Logical,Equality,Boolean : each operand is pinned by GlucoseStreamFlagEquivalenceTests on Postgres, an integration test Stryker.NET does not run
        var reranked = (IsCgm(category) || IsCgm(entity.DeviceCategory))
            && (category != entity.DeviceCategory || !before.SequenceEqual(EntityPriorityKeys.Snapshot(entity)));
        await SaveAsync(ctx, reranked, ct);
        return PatientDeviceMapper.ToDomainModel(entity);
    }

    /// <summary>
    /// Deletes a patient device record by its unique identifier.
    /// </summary>
    public async Task DeleteAsync(Guid id, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientDevices.FindAsync([id], ct)
            ?? throw new KeyNotFoundException($"PatientDevice {id} not found");

        entity.DeletedAt = _time.GetUtcNow().UtcDateTime;
        await SaveAsync(ctx, IsCgm(entity.DeviceCategory), ct);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<PatientDevice>> ReorderAsync(
        IReadOnlyList<(Guid Id, int Rank)> ranks, WriteOrigin origin, CancellationToken ct = default)
    {
        if (ranks.Count == 0) return [];

        await using var ctx = await _contextFactory.CreateAsync(ct);
        var rankById = ranks.ToDictionary(r => r.Id, r => r.Rank);
        var ids = rankById.Keys.ToList();
        var entities = await ctx.PatientDevices
            .Where(e => ids.Contains(e.Id))
            .ToListAsync(ct);

        var changed = new List<PatientDevice>();
        foreach (var entity in entities)
        {
            var newRank = rankById[entity.Id];
            if (entity.Rank == newRank) continue;
            entity.Rank = newRank;
            changed.Add(PatientDeviceMapper.ToDomainModel(entity));
        }

        if (changed.Count > 0)
            await SaveAsync(ctx, changed.Any(d => IsCgm(d.DeviceCategory)), ct);
        return changed;
    }

    /// <inheritdoc />
    public async Task<PatientDevice> RestoreAsync(Guid id, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.ExecuteInTransactionAsync(async token =>
        {
            var restored = await ctx.RestoreDeletedAsync<PatientDeviceEntity>(id, nameof(PatientDevice), token);
            if (IsCgm(restored.DeviceCategory))
                await GlucoseStreamFlags.RequestHistoryAsync(ctx, token);
            return PatientDeviceMapper.ToDomainModel(restored);
        }, ct: ct);
    }

    /// <inheritdoc />
    public async Task<BulkRestoreResult<PatientDevice>> BulkRestoreAsync(IEnumerable<Guid> ids, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.ExecuteInTransactionAsync(async token =>
        {
            var restored = await ctx.RestoreDeletedAsync<PatientDeviceEntity>(ids, nameof(PatientDevice), token);
            if (restored.Restored.Any(d => IsCgm(d.DeviceCategory)))
                await GlucoseStreamFlags.RequestHistoryAsync(ctx, token);
            return restored.Map(PatientDeviceMapper.ToDomainModel);
        }, ct: ct);
    }

    /// <summary>Saves, and requests the stream recompute in the same transaction when <paramref name="reranked"/>.</summary>
    private static Task SaveAsync(NocturneDbContext ctx, bool reranked, CancellationToken ct) =>
        reranked
            ? ctx.ExecuteInTransactionAsync(async token =>
            {
                await ctx.SaveChangesAsync(token);
                await GlucoseStreamFlags.RequestHistoryAsync(ctx, token);
            }, ct)
            : ctx.SaveChangesAsync(ct);

    private static bool IsCgm(DeviceCategory category) => category == DeviceCategory.CGM;

    /// <summary>A stored category, read as <see cref="PatientDeviceMapper.ToDomainModel"/> reads it.</summary>
    private static bool IsCgm(string category) =>
        !Enum.TryParse<DeviceCategory>(category, ignoreCase: true, out var parsed) || parsed == DeviceCategory.CGM;

    /// <inheritdoc />
    public async Task<IEnumerable<PatientDevice>> GetDeletedAsync(int limit, int offset, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return (await ctx.GetDeletedAsync<PatientDeviceEntity>(limit, offset, ct)).Select(PatientDeviceMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<int> CountDeletedAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.CountDeletedAsync<PatientDeviceEntity>(ct);
    }
}
