using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Logging;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing device status extras in the database.
/// </summary>
public class DeviceStatusExtrasRepository : IDeviceStatusExtrasRepository
{
    private readonly INocturneDbContextFactory _contextFactory;
    private readonly IAuditContext _auditContext;
    private readonly ILogger<DeviceStatusExtrasRepository> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceStatusExtrasRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="auditContext">The audit context for tracking mutations.</param>
    /// <param name="logger">The logger instance.</param>
    public DeviceStatusExtrasRepository(
        INocturneDbContextFactory contextFactory,
        IAuditContext auditContext,
        ILogger<DeviceStatusExtrasRepository> logger)
    {
        _contextFactory = contextFactory;
        _auditContext = auditContext;
        _logger = logger;
    }

    /// <summary>
    /// Creates a new device status extras record.
    /// </summary>
    /// <returns>The created device status extras.</returns>
    /// <exception cref="RecreationBlockedException">
    /// The CorrelationId is held by a stored row, per the same
    /// <see cref="SoftDeleteDedupExtensions.GetBlockingCorrelationIdsAsync"/> guard
    /// <see cref="BulkCreateAsync"/> applies.
    /// </exception>
    public async Task<DeviceStatusExtras> CreateAsync(DeviceStatusExtras model, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = DeviceStatusExtrasMapper.ToEntity(model);
        if ((await BlockingCorrelationIdsAsync(ctx, [entity.CorrelationId], ct)).Held.Count > 0)
            throw new RecreationBlockedException(nameof(DeviceStatusExtras), $"correlation id '{entity.CorrelationId}'");

        ctx.DeviceStatusExtras.Add(entity);
        await ctx.SaveChangesAsync(ct);
        return DeviceStatusExtrasMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task<DeviceStatusExtras?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.DeviceStatusExtras.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct);
        return entity is null ? null : DeviceStatusExtrasMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Core.Models.StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct = default)
    {
        if (!MongoObjectId.TryGetUploadedIdRange(id, out var low, out var high))
            return [];

        await using var ctx = await _contextFactory.CreateAsync(ct);
        var table = ctx.Model.FindEntityType(typeof(DeviceStatusExtrasEntity))!.GetTableName()!;
        return await ctx.DeviceStatusExtras.IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt != null && e.Id >= low && e.Id <= high)
            .Select(e => new Core.Models.StoredTombstone(
                table, e.Id, e.CorrelationId, EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty)))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<UploadedStatusExtras>> FindUploadedAsync(
        IReadOnlyCollection<string> uploadedIds, CancellationToken ct = default)
    {
        var ranges = RangesOf(uploadedIds);
        if (ranges.Count == 0)
            return [];

        await using var ctx = await _contextFactory.CreateAsync(ct);
        var blocking = ctx.DeviceStatusExtras.IncludingDeleted().AsNoTracking().WhereBlocksRecreation();
        var found = await ctx.WriteWithHistoryClampLiftedAsync(token => StoredUnderAsync(ctx, blocking, ranges, token), ct);
        return [.. found.GroupBy(row => row.UploadedId, StringComparer.Ordinal).Select(rows => rows.OrderByDescending(row => row.Live).First())];
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetDeletedUploadedIdsAsync(
        IReadOnlyCollection<string> uploadedIds, CancellationToken ct = default)
    {
        var ranges = RangesOf(uploadedIds);
        if (ranges.Count == 0)
            return new HashSet<string>();

        await using var ctx = await _contextFactory.CreateAsync(ct);
        var deleted = ctx.DeviceStatusExtras.IncludingDeleted().AsNoTracking().Where(e => e.DeletedAt != null);
        return (await StoredUnderAsync(ctx, deleted, ranges, ct))
            .Select(row => row.UploadedId)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task StoreDeletedAsync(IReadOnlyCollection<DeviceStatusExtras> records, CancellationToken ct = default)
    {
        if (records.Count == 0)
            return;

        await using var ctx = await _contextFactory.CreateAsync(ct);
        var deletedAt = DateTime.UtcNow;
        foreach (var record in records)
        {
            var row = DeviceStatusExtrasMapper.ToEntity(record);
            row.DeletedAt = deletedAt;
            ctx.DeviceStatusExtras.Add(row);
        }

        await ctx.SaveChangesAsync(ct);
    }

    private static List<(string Id, Guid Low, Guid High)> RangesOf(IReadOnlyCollection<string> uploadedIds)
    {
        var ranges = new List<(string Id, Guid Low, Guid High)>();
        foreach (var id in uploadedIds.Distinct(StringComparer.Ordinal))
        {
            if (MongoObjectId.TryGetUploadedIdRange(id, out var low, out var high))
                ranges.Add((id, low, high));
        }

        return ranges;
    }

    /// <summary>The rows of <paramref name="stored"/>, and the blocks, whose id begins with that of one of <paramref name="ranges"/>.</summary>
    private static async Task<List<UploadedStatusExtras>> StoredUnderAsync(
        NocturneDbContext ctx, IQueryable<DeviceStatusExtrasEntity> stored, List<(string Id, Guid Low, Guid High)> ranges,
        CancellationToken ct)
    {
        var found = new List<UploadedStatusExtras>();
        foreach (var chunk in ranges.Chunk(LegacyWireIdLookups.OwnIdRangesPerQuery))
        {
            // One upload asks for one id, and any more are repeated to a fixed number, so the statement has two shapes.
            var asked = chunk.Length == 1
                ? chunk
                : [.. chunk, .. Enumerable.Repeat(chunk[^1], LegacyWireIdLookups.OwnIdRangesPerQuery - chunk.Length)];
            var rows = await stored
                .Where(LegacyWireIdLookups.IdInAnyRange<DeviceStatusExtrasEntity>(asked))
                .Select(e => new { e.Id, e.CorrelationId, Live = e.DeletedAt == null, Sent = e.WriteBackSentId != null })
                .ToListAsync(ct);
            found.AddRange(rows.SelectMany(row => LegacyWireIdLookups.NamesOf(row.Id, chunk)
                .Select(id => new UploadedStatusExtras(id, row.CorrelationId, row.Live, row.Sent))));
        }

        var table = ctx.Model.FindEntityType(typeof(DeviceStatusExtrasEntity))!.GetTableName()!;
        var byRow = ranges.ToLookup(range => range.Low.ToString()[..RowPrefixLength], range => range.Id, StringComparer.Ordinal);
        string[] prefixes = [.. byRow.Select(ids => ids.Key)];
        var erased = await ctx.RecreationBlocks.AsNoTracking()
            .Where(b => b.RecordTable == table && b.KeyKind == RecreationBlockKind.Id
                && prefixes.Contains(b.Key.Substring(0, RowPrefixLength)))
            .Select(b => b.Key.Substring(0, RowPrefixLength))
            .ToListAsync(ct);
        found.AddRange(erased.SelectMany(prefix => byRow[prefix])
            .Select(id => new UploadedStatusExtras(id, Guid.Empty, Live: false, SentUpstream: false)));
        return found;
    }

    /// <summary>The characters of a uuid, dashes included, that hold the 24 digits an ObjectId takes.</summary>
    private const int RowPrefixLength = 28;

    /// <inheritdoc />
    public async Task<DeviceStatusExtras?> GetByGuidRangeAsync(Guid low, Guid high, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entity = await ctx.DeviceStatusExtras.AsNoTracking()
            .Where(e => e.Id >= low && e.Id <= high)
            .OrderBy(e => e.Id)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : DeviceStatusExtrasMapper.ToDomainModel(entity);
    }

    /// <summary>
    /// Gets device status extras records by correlation IDs.
    /// </summary>
    /// <param name="correlationIds">The correlation IDs to match.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Matching device status extras records.</returns>
    public async Task<IEnumerable<DeviceStatusExtras>> GetByCorrelationIdsAsync(
        IEnumerable<Guid> correlationIds, CancellationToken ct = default)
    {
        var ids = correlationIds.ToList();
        if (ids.Count == 0) return [];

        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entities = await ctx.DeviceStatusExtras
            .AsNoTracking()
            .Where(e => ids.Contains(e.CorrelationId))
            .ToListAsync(ct);
        return entities.Select(DeviceStatusExtrasMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<Guid>> FindChangedAsync(
        IReadOnlyCollection<DeviceStatusExtras> candidates, CancellationToken ct = default)
    {
        if (candidates.Count == 0)
            return [];

        var ids = candidates.Select(c => c.CorrelationId).ToHashSet();
        var alone = candidates.Where(c => c.Id != Guid.Empty).Select(c => c.CorrelationId).ToHashSet();
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var stored = (await ctx.DeviceStatusExtras.AsNoTracking()
                .Where(e => ids.Contains(e.CorrelationId))
                .ToListAsync(ct))
            .ToLookup(e => e.CorrelationId);

        return [.. candidates.Select(DeviceStatusExtrasMapper.ToEntity)
            .Where(sent => stored[sent.CorrelationId].Any(held => !HoldsSame(held, sent) || IsClaimedBy(held, sent)))
            .Select(sent => sent.CorrelationId)
            .Distinct()];

        static bool HoldsSame(DeviceStatusExtrasEntity held, DeviceStatusExtrasEntity sent) =>
            held.Timestamp == sent.Timestamp
            && (held.Device is null || held.Device == SourceFilter.StoredDevice<DeviceStatusExtrasEntity>(sent.Device ?? ""))
            && (held.UtcOffset is null || held.UtcOffset == sent.UtcOffset)
            && JsonbStringComparer.Instance.Equals(held.ExtrasJson, sent.ExtrasJson);

        // The source of a status beside a snapshot is the snapshot's, so a missing one is no reason to write its extras.
        bool IsClaimedBy(DeviceStatusExtrasEntity held, DeviceStatusExtrasEntity sent) =>
            alone.Contains(sent.CorrelationId)
            && held.DataSource != sent.DataSource
            && StoredDataSourceExtensions.UpsertClaims(held.DataSource, sent.DataSource);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<DeviceStatusExtras>> UpdateByCorrelationIdAsync(
        IReadOnlyCollection<DeviceStatusExtras> models, CancellationToken ct = default)
    {
        var byCorrelationId = models.ToDictionary(m => m.CorrelationId);
        await using var ctx = await _contextFactory.CreateAsync(ct);
        var entities = await ctx.DeviceStatusExtras
            .Where(e => byCorrelationId.Keys.Contains(e.CorrelationId))
            .ToListAsync(ct);
        foreach (var entity in entities)
        {
            entity.UpsertKeepingSyncKey(() => DeviceStatusExtrasMapper.UpdateEntity(entity, byCorrelationId[entity.CorrelationId]));
        }

        await ctx.SaveChangesAsync(ct);
        return entities.Select(DeviceStatusExtrasMapper.ToDomainModel);
    }

    /// <inheritdoc />
    public async Task<DeviceStatusExtras?> UpdateAsync(DeviceStatusExtras model, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        if (await ctx.DeviceStatusExtras.FirstOrDefaultAsync(e => e.Id == model.Id, ct) is not { } entity)
            return null;

        entity.EditKeepingSyncKey(() => DeviceStatusExtrasMapper.UpdateEntity(entity, model));
        await ctx.SaveChangesAsync(ct);
        return DeviceStatusExtrasMapper.ToDomainModel(entity);
    }

    /// <summary>
    /// Deletes device status extras records by correlation ID.
    /// </summary>
    /// <param name="correlationId">The correlation ID to match.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The number of deleted records.</returns>
    public async Task<int> DeleteByCorrelationIdAsync(Guid correlationId, CancellationToken ct = default)
    {
        await using var ctx = await _contextFactory.CreateAsync(ct);
        return await ctx.AuditedSoftDeleteAsync(
            ctx.DeviceStatusExtras.Where(e => e.CorrelationId == correlationId), _auditContext,
            $"correlation_id={correlationId}", ct: ct);
    }

    /// <inheritdoc />
    public async Task<LoneStatusExtrasWrite> CreateUnlessHeldAsync(
        IReadOnlyList<DeviceStatusExtras> candidates, WriteOrigin origin, CancellationToken ct = default)
    {
        if (candidates.Count == 0)
            return new([], []);

        await using var ctx = await _contextFactory.CreateAsync(ct);
        var (held, inserted, skippedDeleted) = await ctx.ExecuteInTransactionAsync(
            async token =>
            {
                await ctx.LockStatusExtrasAsync(token);
                var stored = await FindStoredAsync(ctx, candidates, token);
                var (created, skipped) = await InsertUnblockedAsync(
                    ctx, [.. candidates.Where((_, i) => stored[i] is null).Select(DeviceStatusExtrasMapper.ToEntity)], token);
                return (Held: stored, Inserted: created, Skipped: skipped);
            },
            (attempt, token) => ctx.AnyLandedAsync(attempt.Inserted, token),
            ct: ct);

        return new(WrittenOf(inserted, skippedDeleted), held);
    }

    /// <summary>Per candidate, the live row that holds it (<see cref="CreateUnlessHeldAsync"/>), or null.</summary>
    /// <remarks>
    /// Reads with the history clamp lifted, as <see cref="BlockingCorrelationIdsAsync"/> does: a stored row
    /// the clamp hides holds its re-send off as a shown one does. A row stored before its device and the
    /// unmodelled keys of <c>xdripjs</c> and <c>radioAdapter</c> were kept has no device; it is matched by what
    /// was kept then.
    /// </remarks>
    private static async Task<IReadOnlyList<DeviceStatusExtras?>> FindStoredAsync(
        NocturneDbContext ctx, IReadOnlyList<DeviceStatusExtras> candidates, CancellationToken ct)
    {
        var timestamps = candidates.Select(c => c.Timestamp).Distinct().ToList();
        var stored = (await ctx.WriteWithHistoryClampLiftedAsync(
                token => ctx.DeviceStatusExtras.AsNoTracking()
                    .Where(e => timestamps.Contains(e.Timestamp))
                    .ToListAsync(token),
                ct))
            .ToLookup(e => e.Timestamp);

        var uploaded = await StoredUnderIdsOfAsync(ctx, candidates, ct);
        return [.. candidates.Select(candidate =>
        {
            var extras = Parse(DeviceStatusExtrasMapper.ToEntity(candidate).ExtrasJson);
            var modelledOnly = extras?.DeepClone();
            KeepModelled<XDripJsStatus>(modelledOnly?["xdripjs"]);
            KeepModelled<RadioAdapterStatus>(modelledOnly?["radioAdapter"]);

            return stored[candidate.Timestamp].FirstOrDefault(e => e.Device is null
                    ? JsonNode.DeepEquals(Parse(e.ExtrasJson), modelledOnly)
                    : e.Device == SourceFilter.StoredDevice<DeviceStatusExtrasEntity>(candidate.Device ?? "") && JsonNode.DeepEquals(Parse(e.ExtrasJson), extras))
                is { } match ? DeviceStatusExtrasMapper.ToDomainModel(match) : uploaded.GetValueOrDefault(candidate);
        })];

        static JsonNode? Parse(string? json) => json is null ? null : JsonNode.Parse(json);

        static void KeepModelled<T>(JsonNode? section)
        {
            if (section is not JsonObject members)
                return;

            var modelled = typeof(T).GetProperties()
                .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            foreach (var name in members.Select(m => m.Key).Where(name => !modelled.Contains(name)).ToList())
                members.Remove(name);
        }
    }

    /// <summary>
    /// The live row stored under the uploaded id of each of <paramref name="candidates"/> that kept one, where that row has
    /// another correlation id: one that shares it is held by that.
    /// </summary>
    private static async Task<Dictionary<DeviceStatusExtras, DeviceStatusExtras>> StoredUnderIdsOfAsync(
        NocturneDbContext ctx, IReadOnlyList<DeviceStatusExtras> candidates, CancellationToken ct)
    {
        var found = new Dictionary<DeviceStatusExtras, DeviceStatusExtras>(ReferenceEqualityComparer.Instance);
        var byId = candidates.Where(c => c.Id != Guid.Empty).ToLookup(c => MongoObjectId.FromGuid(c.Id), StringComparer.Ordinal);
        foreach (var chunk in RangesOf([.. byId.Select(same => same.Key)]).Chunk(LegacyWireIdLookups.OwnIdRangesPerQuery))
        {
            var rows = await ctx.WriteWithHistoryClampLiftedAsync(
                token => ctx.DeviceStatusExtras.AsNoTracking().Where(LegacyWireIdLookups.IdInAnyRange<DeviceStatusExtrasEntity>(chunk)).ToListAsync(token), ct);
            foreach (var row in rows)
            {
                foreach (var candidate in byId[MongoObjectId.FromGuid(row.Id)].Where(c => c.CorrelationId != row.CorrelationId))
                    found.TryAdd(candidate, DeviceStatusExtrasMapper.ToDomainModel(row));
            }
        }

        return found;
    }

    /// <inheritdoc />
    public async Task<BulkWrite<DeviceStatusExtras>> BulkCreateAsync(
        IEnumerable<DeviceStatusExtras> records,
        WriteOrigin origin, CancellationToken ct = default)
    {
        var entities = records.Select(DeviceStatusExtrasMapper.ToEntity).ToList();
        if (entities.Count == 0)
            return [];

        await using var ctx = await _contextFactory.CreateAsync(ct);
        var (inserted, skippedDeleted) = await ctx.ExecuteInTransactionAsync(
            async token =>
            {
                await ctx.LockStatusExtrasAsync(token);
                return await InsertUnblockedAsync(ctx, entities, token);
            },
            (attempt, token) => ctx.AnyLandedAsync(attempt.Inserted, token),
            ct: ct);

        return WrittenOf(inserted, skippedDeleted);
    }

    private static Task<(List<DeviceStatusExtrasEntity> Inserted, int SkippedDeleted)> InsertUnblockedAsync(
        NocturneDbContext ctx, List<DeviceStatusExtrasEntity> entities, CancellationToken ct) =>
        ctx.InsertUnblockedAsync(
            entities,
            e => e.CorrelationId,
            (correlationIds, t) => BlockingCorrelationIdsAsync(ctx, correlationIds, t),
            ct);

    private BulkWrite<DeviceStatusExtras> WrittenOf(List<DeviceStatusExtrasEntity> inserted, int skippedDeleted)
    {
        _logger.LogSkippedDeleted(nameof(DeviceStatusExtras), skippedDeleted);
        return new BulkWrite<DeviceStatusExtras>(
            inserted.Select(DeviceStatusExtrasMapper.ToDomainModel).ToList(), skippedDeleted);
    }

    /// <summary>
    /// <see cref="SoftDeleteDedupExtensions.GetBlockingCorrelationIdsAsync(NocturneDbContext, HashSet{Guid}, CancellationToken)"/>
    /// with the history clamp lifted: a stored row the clamp hides holds its group's extras off a re-send as
    /// a shown one does. The check only decides whether to insert, and returns no row.
    /// </summary>
    private static Task<RecreationBlocks<Guid>> BlockingCorrelationIdsAsync(
        NocturneDbContext ctx, HashSet<Guid> correlationIds, CancellationToken ct) =>
        ctx.WriteWithHistoryClampLiftedAsync(token => ctx.GetBlockingCorrelationIdsAsync(correlationIds, token), ct);
}
