using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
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
/// (<see cref="GlucoseStreamFlags"/>). One that changes which records a device explains keeps that on the row and
/// requests <see cref="IPatientDeviceRepository.ExplainRequestedJob"/> the same way, so a writer that ends or fails
/// before it has gone through the history leaves it to the job.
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
    /// <param name="time">The clock that stamps each write.</param>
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
            .InPriorityOrder(EntityPriorityKeys)
            .ToListAsync(ct);

        return entities.Select(PatientDeviceMapper.ToDomainModel);
    }

    /// <summary>
    /// <see cref="PatientDevicePriority"/>'s keys on the stored device. The management list's order is the
    /// priority order, so a reorder, which persists rank = list index, does not snap back on refresh.
    /// </summary>
    private static readonly PatientDevicePriorityKeys<PatientDeviceEntity> EntityPriorityKeys = new(
        e => e.Rank,
        e => e.StartDate,
        e => e.SysCreatedAt,
        e => e.Id);

    /// <summary>The current devices of <paramref name="devices"/>, in priority order.</summary>
    internal static IQueryable<PatientDeviceEntity> InCurrentOrder(IQueryable<PatientDeviceEntity> devices) =>
        devices
            .Where(e => e.IsCurrent)
            .InPriorityOrder(EntityPriorityKeys);

    /// <summary>
    /// Gets all currently used patient devices.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of current patient devices.</returns>
    public async Task<IEnumerable<PatientDevice>> GetCurrentAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entities = await InCurrentOrder(ctx.PatientDevices.AsNoTracking()).ToListAsync(ct);

        return entities.Select(PatientDeviceMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<PatientDevice>> GetByDateRangeAsync(
        DateTime from,
        DateTime to,
        CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var fromDate = ShiftDay(from, -1);
        var toDate = ShiftDay(to, 1);

        var entities = await ctx.PatientDevices
            .AsNoTracking()
            // OverlapsWindow takes a start that is always set; a null StartDate here means started before any range.
            .Where(e =>
                (e.StartDate == null || e.StartDate <= toDate) &&
                (e.EndDate == null || e.EndDate >= fromDate))
            .InPriorityOrder(EntityPriorityKeys)
            .ToListAsync(ct);

        return entities.Select(PatientDeviceMapper.ToDomainModel);
    }

    /// <summary>The UTC day of <paramref name="utc"/> moved by <paramref name="days"/>, within the days a date can hold.</summary>
    private static DateOnly ShiftDay(DateTime utc, int days) =>
        DateOnly.FromDayNumber(Math.Clamp(
            DateOnly.FromDateTime(utc).DayNumber + days, DateOnly.MinValue.DayNumber, DateOnly.MaxValue.DayNumber));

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

    /// <inheritdoc />
    public async Task<bool> IsDeletedAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.PatientDevices.IncludingDeleted().AnyAsync(e => e.Id == id && e.DeletedAt != null, ct)
            || (await ctx.HeldKeysAsync<PatientDeviceEntity>(RecreationBlockKind.Id, [id.ToString()], ct)).Count > 0;
    }

    /// <summary>
    /// Creates a new patient device record.
    /// </summary>
    /// <returns>The created patient device record.</returns>
    public async Task<PatientDevice> CreateAsync(PatientDevice model, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = PatientDeviceMapper.ToEntity(model);
        entity.UnexplainedSince = _time.GetUtcNow().UtcDateTime;
        ctx.PatientDevices.Add(entity);
        await SaveAsync(ctx, IsCgm(entity.DeviceCategory), unexplained: true, ct);
        return PatientDeviceMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task<Guid> StoredIdAsync(Guid sourceId, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var held = await ctx.PatientDevices.IncludingDeleted().AnyAsync(e => e.Id == sourceId, ct)
            || (await ctx.HeldKeysAsync<PatientDeviceEntity>(RecreationBlockKind.Id, [sourceId.ToString()], ct)).Count > 0;
        return held ? sourceId : RecordIdKey.ParseIdToGuid($"patient-device:{ctx.TenantId}:{sourceId}");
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
        var explained = WhatItExplains(entity);
        PatientDeviceMapper.UpdateEntity(entity, model);
        var unexplained = explained != WhatItExplains(entity);
        if (unexplained)
            entity.UnexplainedSince = _time.GetUtcNow().UtcDateTime;
        // Stryker disable once Logical,Equality,Boolean : the job-ledger request is a no-op on any provider but Npgsql, so only GlucoseStreamFlagEquivalenceTests on Postgres, which Stryker.NET does not run, sees whether it was made
        var reranked = (IsCgm(category) || IsCgm(entity.DeviceCategory))
            && (category != entity.DeviceCategory || !before.SequenceEqual(EntityPriorityKeys.Snapshot(entity)));
        await SaveAsync(ctx, reranked, unexplained, ct);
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
        // One still listed can have been a CGM before the change that listed it.
        var unexplained = IsCgm(entity.DeviceCategory) || entity.UnexplainedSince is not null;
        if (unexplained)
            entity.UnexplainedSince = entity.DeletedAt;
        await SaveAsync(ctx, IsCgm(entity.DeviceCategory), unexplained, ct);
    }

    /// <inheritdoc />
    public async Task<MirroredDevices> MirrorAsync(
        IReadOnlyList<PatientDevice> devices, IReadOnlyCollection<Guid> copiedBefore, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        if (await ctx.FindOrAddCopiesAsync([.. devices.Select(PatientDeviceMapper.ToEntity)], copiedBefore, ct) is not { } mirrored)
            return new MirroredDevices(MirroredRows.None, 0, []);

        var (reranked, unexplained) = (false, false);
        var written = new List<PatientDeviceEntity>();
        foreach (var device in devices)
        {
            if (!mirrored.Copies.TryGetValue(device.Id, out var copy))
                continue;

            var added = mirrored.Added.Contains(copy);
            var previous = added ? null : PatientDeviceMapper.ToDomainModel(copy);
            var order = EntityPriorityKeys.Snapshot(copy);
            var rank = copy.Rank;
            var explained = WhatItExplains(copy);
            PatientDeviceMapper.UpdateEntity(copy, device);
            if (!copiedBefore.Contains(device.Id) || added || explained != WhatItExplains(copy))
            {
                copy.UnexplainedSince = _time.GetUtcNow().UtcDateTime;
                unexplained = true;
            }

            if (copy.IsPrimary)
                copy.Rank = rank;
            copy.DeviceId = previous is not null && IsSameHardware(previous, device) ? previous.DeviceId : null;
            reranked |= added
                ? IsCgm(device.DeviceCategory)
                : (IsCgm(previous!.DeviceCategory) || IsCgm(device.DeviceCategory))
                    && (previous.DeviceCategory != device.DeviceCategory || !order.SequenceEqual(EntityPriorityKeys.Snapshot(copy)));
            written.Add(copy);
        }

        await ctx.ExecuteInTransactionAsync(async token =>
        {
            await ctx.SaveChangesAsync(token);

            // Devices with no rank and one start date go by when they were created, the newest first, and then by
            // an id, which a copy does not keep.
            var place = 0;
            foreach (var copy in written.Where(mirrored.Added.Contains))
                copy.SysCreatedAt = copy.SysCreatedAt.AddMicroseconds(-place++);
            if (place > 1)
                await ctx.SaveChangesAsync(token);

            if (reranked)
                await GlucoseStreamFlags.RequestHistoryAsync(ctx, stamp: true, token);
            if (unexplained)
                // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
                await RequestExplainAsync(ctx, token);
        }, ct);

        return new MirroredDevices(
            mirrored.Rows, mirrored.SkippedDeleted, [.. written.Select(PatientDeviceMapper.ToDomainModel)]);
    }

    /// <summary>What decides which records <paramref name="device"/> explains.</summary>
    private static (string, string?, DateOnly?, DateOnly?, string, string?) WhatItExplains(PatientDeviceEntity device) =>
        (device.DeviceCategory, device.CatalogId, device.StartDate, device.EndDate, device.Manufacturer, device.SerialNumber);

    /// <inheritdoc />
    public async Task<IReadOnlyList<UnexplainedDevice>> GetUnexplainedAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entities = await ctx.PatientDevices.IncludingDeleted().AsNoTracking()
            .Where(e => e.UnexplainedSince != null)
            .OrderBy(e => e.UnexplainedSince).ThenBy(e => e.Id)
            .ToListAsync(ct);
        return [.. entities.Select(e => new UnexplainedDevice(
            PatientDeviceMapper.ToDomainModel(e), e.UnexplainedSince!.Value, e.DeletedAt is not null))];
    }

    /// <inheritdoc />
    public async Task<bool> MarkExplainedAsync(UnexplainedDevice device, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.PatientDevices.IncludingDeleted()
            .Where(e => e.Id == device.Device.Id && e.UnexplainedSince == device.Since)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.UnexplainedSince, (DateTime?)null), ct) > 0;
    }

    /// <inheritdoc />
    public async Task MarkUnexplainedAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        await ctx.ExecuteInTransactionAsync(token => ListUnexplainedAsync(ctx, [id], token), ct);
    }

    private async Task ListUnexplainedAsync(NocturneDbContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var since = _time.GetUtcNow().UtcDateTime;
        var listed = await ctx.PatientDevices.IncludingDeleted()
            .Where(e => ids.Contains(e.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.UnexplainedSince, since), ct);
        if (listed > 0)
            // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
            await RequestExplainAsync(ctx, ct);
    }

    private static Task RequestExplainAsync(NocturneDbContext ctx, CancellationToken ct) =>
        JobLedgerRepository.RequestInTransactionAsync(ctx, IPatientDeviceRepository.ExplainRequestedJob, ct);

    private static bool IsSameHardware(PatientDevice stored, PatientDevice sent) =>
        (stored.DeviceCategory, stored.Manufacturer, stored.Model, stored.SerialNumber)
        == (sent.DeviceCategory, sent.Manufacturer, sent.Model, sent.SerialNumber);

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
            await SaveAsync(ctx, changed.Any(d => IsCgm(d.DeviceCategory)), unexplained: false, ct);
        return changed;
    }

    /// <inheritdoc />
    public async Task<NamedPrimaryCgm?> GetNamedPrimaryAsync(CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.PatientDevices.IncludingDeleted().AsNoTracking()
            .Where(e => e.IsPrimary)
            .OrderBy(e => e.Id)
            .FirstOrDefaultAsync(ct);
        return entity is null
            ? null
            : new NamedPrimaryCgm(PatientDeviceMapper.ToDomainModel(entity), entity.DeletedAt is not null);
    }

    /// <inheritdoc />
    public async Task NamePrimaryAsync(Guid? id, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        await ctx.ExecuteInTransactionAsync(async token =>
        {
            var devices = await LockedForPrimaryAsync(ctx, token);
            if (id is not null && !devices.Any(e => e.Id == id && e.DeletedAt is null))
                throw new KeyNotFoundException($"PatientDevice {id} not found");

            foreach (var device in devices)
                device.IsPrimary = device.Id == id;
            await SaveFirstAsync(ctx, devices, id, token);
        }, ct);
    }

    /// <inheritdoc />
    public async Task<PatientDevice?> MoveFirstAsync(Guid id, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.ExecuteInTransactionAsync(async token =>
        {
            var moved = await SaveFirstAsync(ctx, await LockedForPrimaryAsync(ctx, token), id, token);
            return moved is null ? null : PatientDeviceMapper.ToDomainModel(moved);
        }, ct: ct);
    }

    private const int PrimaryLockClass = 0x5043_474D;

    /// <summary>
    /// Every device of the tenant, deleted ones included, under a lock that keeps two requests from each naming a
    /// primary the other does not see.
    /// </summary>
    private static async Task<List<PatientDeviceEntity>> LockedForPrimaryAsync(NocturneDbContext ctx, CancellationToken ct)
    {
        ctx.ChangeTracker.Clear();
        await ctx.LockForTransactionAsync(PrimaryLockClass, ctx.TenantId, ct);
        return await ctx.PatientDevices.IncludingDeleted().ToListAsync(ct);
    }

    /// <summary>Saves <paramref name="devices"/> with <paramref name="first"/> ranked before every other CGM.</summary>
    /// <returns>The device whose rank changed, or null.</returns>
    private static async Task<PatientDeviceEntity?> SaveFirstAsync(
        NocturneDbContext ctx, List<PatientDeviceEntity> devices, Guid? first, CancellationToken ct)
    {
        var leader = devices.Where(e => IsCgm(e.DeviceCategory)).AsQueryable().InPriorityOrder(EntityPriorityKeys).FirstOrDefault();
        var named = devices.FirstOrDefault(e => e.Id == first);
        var passes = named is not null && leader?.Id != first;
        // A leader with no rank would lose its place to the next CGM a connector adds.
        var ranked = passes || named is { Rank: null };
        if (ranked)
            named!.Rank = devices.Min(e => e.Rank) - 1 ?? 0;

        await ctx.SaveChangesAsync(ct);
        if (passes)
            // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
            await GlucoseStreamFlags.RequestHistoryAsync(ctx, stamp: true, ct);
        return ranked ? named : null;
    }

    /// <inheritdoc />
    public async Task<PatientDevice> RestoreAsync(Guid id, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.ExecuteInTransactionAsync(async token =>
        {
            var restored = await ctx.RestoreDeletedAsync<PatientDeviceEntity>(id, nameof(PatientDevice), token);
            if (IsCgm(restored.DeviceCategory))
                // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
                await GlucoseStreamFlags.RequestHistoryAsync(ctx, stamp: true, token);
            await ListUnexplainedAsync(ctx, [id], token);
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
                // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
                await GlucoseStreamFlags.RequestHistoryAsync(ctx, stamp: true, token);
            await ListUnexplainedAsync(ctx, [.. restored.Restored.Select(d => d.Id)], token);
            return restored.Map(PatientDeviceMapper.ToDomainModel);
        }, ct: ct);
    }

    /// <summary>
    /// Saves, and in the same transaction requests the stream recompute when <paramref name="reranked"/> and
    /// <see cref="IPatientDeviceRepository.ExplainRequestedJob"/> when <paramref name="unexplained"/>.
    /// </summary>
    private static Task SaveAsync(NocturneDbContext ctx, bool reranked, bool unexplained, CancellationToken ct) =>
        reranked || unexplained
            ? ctx.ExecuteInTransactionAsync(async token =>
            {
                await ctx.SaveChangesAsync(token);
                if (reranked)
                    // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
                    await GlucoseStreamFlags.RequestHistoryAsync(ctx, stamp: true, token);
                if (unexplained)
                    // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
                    await RequestExplainAsync(ctx, token);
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
