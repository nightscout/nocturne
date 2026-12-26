using System.Globalization;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing therapy settings in the database. A LegacyId-only type (no SyncId-upsert,
/// no deduplication), so it uses the shared
/// <see cref="V4RepositoryBase{TModel,TEntity}"/> behaviour unchanged plus the therapy-settings-specific
/// queries below.
/// </summary>
public class TherapySettingsRepository : ProfileScopedRepositoryBase<TherapySettings, TherapySettingsEntity>, ITherapySettingsRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TherapySettingsRepository"/> class.
    /// </summary>
    // logger is unused for this LegacyId-only type but retained for DI + direct test construction.
    public TherapySettingsRepository(INocturneDbContextFactory contextFactory, IAuditContext auditContext, ILogger<TherapySettingsRepository> logger, IRecordChangePublisher? changes = null)
        : base(contextFactory, auditContext, logger, changes)
    {
    }

    /// <inheritdoc />
    protected override TherapySettingsEntity ToEntity(TherapySettings model) => TherapySettingsMapper.ToEntity(model);

    /// <inheritdoc />
    protected override TherapySettings ToDomain(TherapySettingsEntity entity) => TherapySettingsMapper.ToDomainModel(entity);

    /// <inheritdoc />
    /// <remarks>
    /// Remote-control fields sent again as stored keep the time they were first written
    /// (<see cref="ProfileUploaderFields.KeepWrittenAtOfUnchanged"/>), so the resend leaves the row unchanged.
    /// </remarks>
    protected override void ApplyUpdate(TherapySettingsEntity target, TherapySettings source)
    {
        ProfileUploaderFields.KeepWrittenAtOfUnchanged(
            source.AdditionalProperties, V4RecordHeaderMapper.ReadAdditionalProperties(target.AdditionalPropertiesJson));
        TherapySettingsMapper.UpdateEntity(target, source);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TherapySettings>> GetDefaultsAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx
            .TherapySettings.AsNoTracking()
            .Where(e => e.IsDefault)
            .OrderByDescending(e => e.Timestamp)
            .ToListAsync(ct);
        return entities.Select(TherapySettingsMapper.ToDomainModel).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProfileStoreRow>> GetStoreIndexAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await StoreIndexOfAsync(ctx, ct);
    }

    /// <summary>As <see cref="GetStoreIndexAsync"/>, on the caller's context and in its transaction.</summary>
    public static async Task<IReadOnlyList<ProfileStoreRow>> StoreIndexOfAsync(NocturneDbContext ctx, CancellationToken ct)
    {
        var rows = await DocumentRows(ctx)
            .Select(d => new ProfileStoreRow(
                d.DocumentId, d.Row.LegacyId != null, d.Row.ProfileName, d.Row.Timestamp, d.Row.IsDefault,
                d.Row.DocumentDefaultProfile))
            .ToListAsync(ct);
        return [.. rows.Select(row => row with { DocumentId = LegacyIdCase.Stored(row.DocumentId)! })];
    }

    /// <inheritdoc />
    public async Task<TherapySettings?> GetNewestDocumentRowAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await ctx
            .TherapySettings.AsNoTracking()
            .OrderByDescending(e => e.Timestamp)
            .ThenByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : TherapySettingsMapper.ToDomainModel(entity);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetDocumentIdsAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await RankedDocumentIds(ctx).ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<string?> GetNewestDocumentIdAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await RankedDocumentIds(ctx).FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProfileDocumentDate>> GetDocumentDatesAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = await StoredDocuments(DocumentRows(ctx))
            .Select(d => new
            {
                d.Key,
                d.Row.IsDefault,
                d.Row.Timestamp,
                d.Row.ProfileName,
                Date = Jsonb.Text(d.Row.AdditionalPropertiesJson, ProfileUploaderFields.DateKey),
            })
            .ToListAsync(ct);

        return
        [
            .. rows.GroupBy(row => row.Key, StringComparer.Ordinal).Select(document =>
            {
                var head = TherapySettings.HeadFirst(document, row => (row.IsDefault, row.Timestamp, row.ProfileName)).First();
                var start = head.Timestamp.ToMills();
                return new ProfileDocumentDate(
                    document.Key,
                    long.TryParse(head.Date, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var date) ? date : start,
                    start);
            }),
        ];
    }

    /// <inheritdoc />
    public async Task<long> CountDocumentsAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await StoredDocuments(DocumentRows(ctx)).Select(d => d.Key).Distinct().LongCountAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<IReadOnlyList<TherapySettings>>> GetDocumentsAsync(
        int limit, int offset, bool descending, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var page = await RankedDocumentIds(ctx, descending).Skip(offset).Take(limit).ToListAsync(ct);

        var rows = (await StoredDocuments(DocumentRows(ctx)).Where(d => page.Contains(d.Key)).ToListAsync(ct))
            .ToLookup(d => d.Key, d => TherapySettingsMapper.ToDomainModel(d.Row), StringComparer.Ordinal);

        return page
            .Where(rows.Contains)
            .Select(id => (IReadOnlyList<TherapySettings>)rows[id].ToList())
            .ToList();
    }

    /// <summary>
    /// The rows decomposed from profile documents, each with the id of its document computed in SQL
    /// as <see cref="TherapySettings.DocumentIdOf"/> computes it, before the case rule a row not yet
    /// lower-cased by the legacy id backfill needs (<see cref="Core.Models.LegacyIdCase.Stored"/>).
    /// </summary>
    private static IQueryable<DocumentRow> DocumentRows(NocturneDbContext ctx) => DocumentRows(ctx.TherapySettings);

    private static IQueryable<DocumentRow> DocumentRows(IQueryable<TherapySettingsEntity> rows) =>
        rows.AsNoTracking()
            .Select(e => new DocumentRow
            {
                DocumentId = e.LegacyId == null
                    ? e.Id.ToString()
                    : e.LegacyId.Contains(":")
                        ? e.LegacyId.Substring(0, e.LegacyId.IndexOf(":"))
                        : e.LegacyId,
                Row = e,
            });

    /// <summary>
    /// <paramref name="rows"/> each with its document id under <see cref="Core.Models.LegacyIdCase.Stored"/>, computed in
    /// SQL, so an upper-case or mixed-case document the legacy id backfill has not reached is one document with its
    /// lower-case copy. A uuid-shaped id is the one <see cref="Core.Models.LegacyIdCase.UuidShapedPattern"/> matches;
    /// <c>StoredDocumentIdTests</c> pins this expression to <see cref="Core.Models.LegacyIdCase.Stored"/>.
    /// </summary>
    private static IQueryable<StoredDocument> StoredDocuments(IQueryable<DocumentRow> rows) =>
        rows.Select(d => new StoredDocument
        {
            Key = Regex.IsMatch(d.DocumentId, Core.Models.LegacyIdCase.UuidShapedPattern) ? d.DocumentId.ToLower() : d.DocumentId,
            Row = d.Row,
        });

    /// <summary>
    /// The document ids under <see cref="Core.Models.LegacyIdCase.Stored"/>, newest first as Nightscout sorts them: by the
    /// document's newest row, then by id descending, compared bytewise as <see cref="StringComparer.Ordinal"/> compares
    /// them. When <paramref name="descending"/> is <c>false</c>, the reverse of that order.
    /// </summary>
    private static IQueryable<string> RankedDocumentIds(NocturneDbContext ctx, bool descending = true)
    {
        var documents = StoredDocuments(DocumentRows(ctx))
            .GroupBy(d => d.Key)
            .Select(g => new { DocumentId = g.Key, Newest = g.Max(d => d.Row.Timestamp) });

        var ordered = descending
            ? documents
                .OrderByDescending(d => d.Newest)
                .ThenByDescending(d => EF.Functions.Collate(d.DocumentId, "C"))
            : documents
                .OrderBy(d => d.Newest)
                .ThenBy(d => EF.Functions.Collate(d.DocumentId, "C"));

        return ordered.Select(d => d.DocumentId);
    }

    private sealed class StoredDocument
    {
        public required string Key { get; init; }

        public required TherapySettingsEntity Row { get; init; }
    }

    private sealed class DocumentRow
    {
        public required string DocumentId { get; init; }

        public required TherapySettingsEntity Row { get; init; }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TherapySettings>> GetDocumentRowsAsync(
        string documentId,
        CancellationToken ct = default
    ) =>
        // Stryker disable once NullCoalescing : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        (await GetNamedRowsAsync([documentId], ct)).GetValueOrDefault(documentId) ?? [];

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<TherapySettings>>> GetNamedRowsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        var named = new Dictionary<string, IReadOnlyList<TherapySettings>>(StringComparer.Ordinal);
        var asked = ids.Distinct(StringComparer.Ordinal).ToList();
        // Stryker disable once Equality : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        if (asked.Count == 0)
            return named;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        // Stryker disable once Block : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        foreach (var chunk in asked.Chunk(LegacyWireIdLookups.OwnIdRangesPerQuery))
        {
            var matchers = chunk.Select(id => new NameMatch(id)).ToList();
            var rows = await ctx.TherapySettings.AsNoTracking()
                .Where(LegacyWireIdLookups.AnyOf(matchers.Select(m => m.Predicate)))
                .ToListAsync(ct);
            foreach (var matcher in matchers)
            {
                var matches = rows.Where(matcher.Matches).Select(TherapySettingsMapper.ToDomainModel).ToList();
                // Stryker disable once Equality,Boolean : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
                if (matches.Count > 0)
                    named[matcher.Id] = matches;
            }
        }

        return named;
    }

    /// <summary>
    /// The rows an id names (see <see cref="ITherapySettingsRepository.GetNamedRowsAsync"/>), as the query
    /// <see cref="Predicate"/> selects them and as <see cref="Matches"/> attributes the rows of a chunk to the
    /// id, ordinally as the query's <c>LIKE</c> matches.
    /// </summary>
    private sealed class NameMatch
    {
        private readonly IReadOnlyList<string> _prefixes;
        private readonly IReadOnlyList<string> _forms;
        private readonly Guid? _rowId;

        public NameMatch(string id)
        // Stryker disable once Block : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        {
            Id = id;
            // Stryker disable once String : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
            _prefixes = Core.Models.LegacyIdCase.DerivedLookupForms(id, form => form + ":");
            _forms = Core.Models.LegacyIdCase.LookupForms(id);
            _rowId = Guid.TryParse(id, out var parsed) ? parsed : null;
        }

        public string Id { get; }

        public Expression<Func<TherapySettingsEntity, bool>> Predicate
        {
            get
            // Stryker disable once Block : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
            {
                var (prefix, upperPrefix) = (_prefixes[0], _prefixes[^1]);
                var forms = _forms;
                var rowId = _rowId;
                // Stryker disable once Conditional,Equality,Logical : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
                return e => e.LegacyId != null
                    ? e.LegacyId.StartsWith(prefix) || e.LegacyId.StartsWith(upperPrefix) || forms.Contains(e.LegacyId)
                    : e.Id == rowId;
            }
        }

        // Stryker disable once Conditional,Equality,Logical : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        public bool Matches(TherapySettingsEntity e) => e.LegacyId != null
            ? e.LegacyId.StartsWith(_prefixes[0], StringComparison.Ordinal) || _forms.Contains(e.LegacyId)
            : e.Id == _rowId;
    }

    /// <inheritdoc />
    /// <remarks>
    /// An ObjectId that names no deleted row by key is matched last against the served
    /// <see cref="Core.Models.MongoObjectId.Coerce"/> form of each deleted document's id, as the live
    /// lookup's last step matches a live one, so a document stored under an id that is not an ObjectId
    /// is found by the identifier it was served under.
    /// </remarks>
    public async Task<IReadOnlyList<Core.Models.StoredTombstone>> GetDocumentTombstonesAsync(
        string id, CancellationToken ct = default)
    {
        var found = await DocumentTombstonesAsync(id, ct);
        // Stryker disable once Equality,Boolean : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        if (found.Count > 0)
            return found;

        return (await GetServedDeletedDocumentIdsAsync([id], ct)).TryGetValue(id, out var documentId)
            ? await DocumentTombstonesAsync(documentId, ct)
            : [];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> GetServedDeletedDocumentIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        // Stryker disable once Logical,Equality : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        var served = ids
            .Where(id => Core.Models.MongoObjectId.TryGetGuidPrefixRange(id, out _, out _) || Core.Models.LegacyIdCase.Stored(id) != id)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // Stryker disable once Equality : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        if (served.Count == 0)
            return new Dictionary<string, string>();

        await using var ctx = await ContextFactory.CreateAsync(ct);
        // Stryker disable once Linq,Equality : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        var deletedDocuments = (await DocumentRows(ctx.TherapySettings.IncludingDeleted().Where(e => e.DeletedAt != null))
                .Select(d => d.DocumentId)
                .Distinct()
                .ToListAsync(ct))
            .Select(Core.Models.LegacyIdCase.Stored)
            .Concat(await ctx.BlockedDocumentIdsAsync<TherapySettingsEntity>(ct: ct))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var byServedForm = new Dictionary<string, string>(StringComparer.Ordinal);
        // Stryker disable once Block : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        foreach (var documentId in deletedDocuments)
        {
            // Stryker disable once Statement : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
            if (Core.Models.MongoObjectId.Coerce(documentId) is { } form)
                byServedForm.TryAdd(form, documentId);
        }

        var deleted = deletedDocuments.ToHashSet(StringComparer.Ordinal);
        // Stryker disable once Logical,Conditional : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        string? Resolve(string id) =>
            deleted.Contains(id) ? id
            : deleted.Contains(Core.Models.LegacyIdCase.Stored(id)!) ? Core.Models.LegacyIdCase.Stored(id)
            : byServedForm.GetValueOrDefault(id);

        // Stryker disable once Linq,Equality : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        return served
            .Select(id => (Id: id, DocumentId: Resolve(id)))
            .Where(r => r.DocumentId is not null)
            .ToDictionary(r => r.Id, r => r.DocumentId!, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetUserDeletedDocumentIdsAsync(
        IReadOnlyCollection<string> documentIds, CancellationToken ct = default)
    {
        var ids = documentIds.Distinct(StringComparer.Ordinal).ToArray();
        // Stryker disable once Equality : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        if (ids.Length == 0)
            return new HashSet<string>(StringComparer.Ordinal);

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var forms = Core.Models.LegacyIdCase.LookupForms(ids);
        var tombstoned = await DocumentRows(ctx.TherapySettings.UserTombstones())
            .Where(d => forms.Contains(d.DocumentId))
            .Select(d => d.DocumentId)
            .Distinct()
            .ToListAsync(ct);
        var blocked = await ctx.BlockedDocumentIdsAsync<TherapySettingsEntity>(ids, ct);
        // Stryker disable once Linq : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        var held = tombstoned.Select(Core.Models.LegacyIdCase.Stored).Concat(blocked).ToHashSet(StringComparer.Ordinal);
        // Stryker disable once Linq : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        return ids.Where(id => held.Contains(Core.Models.LegacyIdCase.Stored(id)!)).ToHashSet(StringComparer.Ordinal);
    }

    private async Task<IReadOnlyList<Core.Models.StoredTombstone>> DocumentTombstonesAsync(
        string id, CancellationToken ct)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var table = ctx.Model.FindEntityType(typeof(TherapySettingsEntity))!.GetTableName()!;
        var rows = await ctx.TherapySettings.IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt != null)
            .Where(new NameMatch(id).Predicate)
            .Select(e => new Core.Models.StoredTombstone(
                table, e.Id, e.CorrelationId, EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty)))
            .ToListAsync(ct);
        return [.. rows.Concat(await GetTombstonesAsync(id, ct)).DistinctBy(t => t.Id)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<TherapySettings>>> GetDocumentRowsAsync(
        IReadOnlyCollection<string> documentIds,
        CancellationToken ct = default
    )
    {
        var ids = documentIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0)
            return new Dictionary<string, IReadOnlyList<TherapySettings>>();

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var byStored = await RowsOfDocumentsAsync(ctx.TherapySettings, ids, ct);
        return ids
            .Select(id => Core.Models.LegacyIdCase.Stored(id)!)
            .Distinct(StringComparer.Ordinal)
            .Where(byStored.Contains)
            .ToDictionary(
                id => id,
                id => (IReadOnlyList<TherapySettings>)byStored[id].Select(TherapySettingsMapper.ToDomainModel).ToList(),
                StringComparer.Ordinal);
    }

    /// <summary>Those of <paramref name="rows"/> that the documents of <paramref name="ids"/> hold, by document id under <see cref="Core.Models.LegacyIdCase.Stored"/>.</summary>
    internal static async Task<ILookup<string, TherapySettingsEntity>> RowsOfDocumentsAsync(
        IQueryable<TherapySettingsEntity> rows, IEnumerable<string> ids, CancellationToken ct)
    {
        var forms = Core.Models.LegacyIdCase.LookupForms(ids);
        return (await DocumentRows(rows).Where(d => forms.Contains(d.DocumentId)).ToListAsync(ct))
            .ToLookup(d => Core.Models.LegacyIdCase.Stored(d.DocumentId)!, d => d.Row, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, TherapySettings>> GetByGuidRangesAsync(
        IReadOnlyCollection<(string Id, Guid Low, Guid High)> ranges, CancellationToken ct = default)
    // Stryker disable once Block : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
    {
        var found = new Dictionary<string, TherapySettings>(StringComparer.Ordinal);
        // Stryker disable once Equality : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        if (ranges.Count == 0)
            return found;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        // Stryker disable once Block : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        foreach (var chunk in ranges.Chunk(LegacyWireIdLookups.OwnIdRangesPerQuery))
        {
            // Stryker disable once Linq : the dropped OrderBy is pinned by GetByGuidRangesAsync_OfARangeHoldingSeveralRows_FindsTheLowestLiveId, a Postgres integration test, which Stryker.NET does not run
            var rows = await ctx.TherapySettings.AsNoTracking()
                .Where(LegacyWireIdLookups.IdInAnyRange<TherapySettingsEntity>(chunk))
                .OrderBy(e => e.Id)
                .ToListAsync(ct);
            foreach (var (id, low, high) in chunk)
            {
                // Stryker disable once Linq,Logical,Equality : Stryker.NET does not run the Postgres integration tests that pin the first live row of a range (GetByGuidRangesAsync_OfARangeHoldingSeveralRows_FindsTheLowestLiveId) and the ranges of every chunk
                if (rows.FirstOrDefault(e => e.Id >= low && e.Id <= high) is { } row)
                    found[id] = TherapySettingsMapper.ToDomainModel(row);
            }
        }

        return found;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The rows are locked before they are read: a delete that holds one of them commits first, and the read then
    /// leaves the deleted row out.
    /// </remarks>
    public async Task<bool> SetDefaultAsync(Guid? id, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        // Kept across attempts: a replay of a commit whose reply was lost finds nothing left to change.
        var changed = false;
        var set = await ctx.ExecuteInTransactionAsync(
            async token =>
            {
                await ctx.LockProfileWritesAsync(token);
                if (ctx.Database.IsNpgsql())
                    await ctx.Database.ExecuteSqlAsync(
                        $"""
                        SELECT 1 FROM therapy_settings
                         WHERE tenant_id = {ctx.TenantId} AND (is_default OR id = {id})
                         FOR UPDATE
                        """, token);
                var affected = await ctx
                    .TherapySettings
                    .Where(e => e.IsDefault || (id != null && e.Id == id))
                    .ToListAsync(token);
                if (id is not null && affected.All(e => e.Id != id))
                    return false;
                foreach (var entity in affected)
                    entity.IsDefault = entity.Id == id;
                changed |= await ctx.SaveChangesAsync(token) > 0;
                return true;
            },
            ct: ct);
        // A connector claims the default on every sync, mostly for the row that holds it already.
        if (changed)
            await ReportWrittenAsync();
        return set;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Stamped as a delete is (<see cref="HistoryHorizon.StampAsync"/>), so no history read before the
    /// statement holds a cursor past it.
    /// </remarks>
    public async Task RaiseModifiedAtAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0)
            return;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        await ctx.ExecuteInTransactionAsync(
            async token => await DuplicateGroupPrimaries.Touch(
                ctx.TherapySettings, [.. ids], await HistoryHorizon.StampAsync(ctx, token), token),
            ct);
        await ReportWrittenAsync();
    }
}
