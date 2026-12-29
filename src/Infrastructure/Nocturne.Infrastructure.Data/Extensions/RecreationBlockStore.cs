using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The data-free blocks (<see cref="RecreationBlockEntity"/>) an erased record leaves in place of its
/// tombstone. A re-creation check treats a blocked identity as it treats a user tombstone
/// (<see cref="SoftDeleteDedupExtensions.WhereBlocksRecreation{TEntity}"/>).
/// </summary>
public static class RecreationBlockStore
{
    /// <summary>
    /// The identities in <paramref name="keys"/> of kind <paramref name="kind"/> that a block holds
    /// against <typeparamref name="TEntity"/>'s table.
    /// </summary>
    public static Task<IReadOnlySet<string>> HeldKeysAsync<TEntity>(
        this NocturneDbContext db,
        string kind,
        IEnumerable<string> keys,
        CancellationToken ct = default)
        where TEntity : class =>
        HeldAsync<TEntity>(db, kind, keys, dataSource: null, ct);

    /// <summary>
    /// The identities in <paramref name="keys"/> of kind <paramref name="kind"/> that a block of a row
    /// from <paramref name="dataSource"/> holds against <typeparamref name="TEntity"/>'s table, for a
    /// table whose identity is unique only within its source.
    /// </summary>
    public static Task<IReadOnlySet<string>> HeldKeysFromAsync<TEntity>(
        this NocturneDbContext db,
        string kind,
        IEnumerable<string> keys,
        string dataSource,
        CancellationToken ct = default)
        where TEntity : class =>
        HeldAsync<TEntity>(db, kind, keys, dataSource, ct);

    /// <summary><see cref="HeldKeysFromAsync{TEntity}"/>, each with the latest time a record of it was deleted.</summary>
    public static Task<IReadOnlyDictionary<string, DateTime>> HeldKeysSinceFromAsync<TEntity>(
        this NocturneDbContext db,
        string kind,
        IEnumerable<string> keys,
        string dataSource,
        CancellationToken ct = default)
        where TEntity : class =>
        HeldSinceAsync<TEntity>(db, kind, keys, dataSource, ct);

    /// <summary>When the record behind each of <paramref name="legacyIds"/> that a block holds was deleted, by the id in its stored form.</summary>
    public static async Task<IReadOnlyDictionary<string, DateTime>> ErasedAtAsync<TEntity>(
        this NocturneDbContext db, IEnumerable<string> legacyIds, CancellationToken ct = default)
        where TEntity : class
    {
        var table = TableOf<TEntity>(db);
        var asked = LegacyKeyCase.LookupForms<TEntity>(legacyIds);
        return (await db.RecreationBlocks.AsNoTracking()
                .Where(b => b.RecordTable == table && b.KeyKind == RecreationBlockKind.LegacyId && asked.Contains(b.Key))
                .Select(b => new { b.Key, b.DeletedAt })
                .ToListAsync(ct))
            .GroupBy(b => LegacyKeyCase.Stored<TEntity>(b.Key)!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Min(b => b.DeletedAt), StringComparer.Ordinal);
    }

    private static async Task<IReadOnlySet<string>> HeldAsync<TEntity>(
        NocturneDbContext db, string kind, IEnumerable<string> keys, string? dataSource, CancellationToken ct)
        where TEntity : class =>
        (await HeldSinceAsync<TEntity>(db, kind, keys, dataSource, ct)).Keys.ToHashSet(StringComparer.Ordinal);

    private static async Task<IReadOnlyDictionary<string, DateTime>> HeldSinceAsync<TEntity>(
        NocturneDbContext db, string kind, IEnumerable<string> keys, string? dataSource, CancellationToken ct)
        where TEntity : class
    {
        var wanted = keys.Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0)
            return new Dictionary<string, DateTime>(StringComparer.Ordinal);

        var table = TableOf<TEntity>(db);
        var asked = kind == RecreationBlockKind.LegacyId ? LegacyKeyCase.LookupForms<TEntity>(wanted) : [.. wanted];
        var blocks = db.RecreationBlocks.AsNoTracking()
            .Where(b => b.RecordTable == table && b.KeyKind == kind && asked.Contains(b.Key));
        if (dataSource is not null)
            blocks = blocks.Where(b => b.DataSource == dataSource);
        var held = (await blocks.Select(b => new { b.Key, b.DeletedAt }).ToListAsync(ct))
            .GroupBy(b => LegacyKeyCase.Stored<TEntity>(b.Key), StringComparer.Ordinal)
            .ToDictionary(key => key.Key!, key => key.Max(b => b.DeletedAt), StringComparer.Ordinal);
        return wanted.Where(key => held.ContainsKey(LegacyKeyCase.Stored<TEntity>(key)!))
            .ToDictionary(key => key, key => held[LegacyKeyCase.Stored<TEntity>(key)!], StringComparer.Ordinal);
    }

    /// <summary>
    /// The ids of the documents of <typeparamref name="TEntity"/>'s table that a block holds, for a table whose
    /// documents are rows keyed <c>"{documentId}:{name}"</c>: a legacy id block names its document by the part
    /// before the first colon, and an id block names the document of a row that had no legacy id by the row's id.
    /// </summary>
    /// <param name="db">The context to read through.</param>
    /// <param name="documentIds">When given, the only documents asked about, which the database filters by in the forms of <see cref="LegacyIdCase.LookupForms(string)"/>.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The document ids under <see cref="LegacyIdCase.Stored"/>.</returns>
    /// <remarks>
    /// The cut at the colon is written in SQL here as <c>TherapySettingsRepository.DocumentRows</c> writes it for a row's
    /// legacy id (<see cref="LegacyIdCase.DocumentIdOf"/> is the same cut): this store is generic over the table and a
    /// block is not a row, so the expression cannot be shared.
    /// </remarks>
    // Stryker disable once Block : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
    public static async Task<IReadOnlySet<string>> BlockedDocumentIdsAsync<TEntity>(
        this NocturneDbContext db, IReadOnlyCollection<string>? documentIds = null, CancellationToken ct = default)
        where TEntity : class
    {
        var table = TableOf<TEntity>(db);
        // Stryker disable once Logical,Equality,Conditional,Boolean,String : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        var documents = db.RecreationBlocks.AsNoTracking()
            .Where(b => b.RecordTable == table && (b.KeyKind == RecreationBlockKind.LegacyId || b.KeyKind == RecreationBlockKind.Id))
            .Select(b => b.KeyKind == RecreationBlockKind.Id || !b.Key.Contains(":")
                ? b.Key
                : b.Key.Substring(0, b.Key.IndexOf(":")));
        // Stryker disable once Equality,Block : the lookup is exercised only by the Postgres integration tests, which Stryker.NET does not run
        if (documentIds is not null)
        {
            var wanted = LegacyIdCase.LookupForms(documentIds);
            documents = documents.Where(id => wanted.Contains(id));
        }

        return (await documents.Distinct().ToListAsync(ct)).Select(LegacyIdCase.Stored).ToHashSet(StringComparer.Ordinal)!;
    }

    /// <summary>
    /// Removes the blocks <paramref name="selector"/> names from <typeparamref name="TEntity"/>'s table,
    /// as a re-import release clears the user tombstones of the same rows, with the blocks of the
    /// status extras that share their correlation id: extras carry no source of their own and are
    /// released with the snapshots they came with, as <c>V4RecordTables.StatusExtrasLeftBy</c> releases
    /// their tombstones.
    /// </summary>
    public static async Task ReleaseAsync<TEntity>(
        this NocturneDbContext db, RecordSelector selector, CancellationToken ct = default)
        where TEntity : class
    {
        // A block holds no time of its record. One released beyond the part's start lets its sender send the record again,
        // and the sender knows where the part starts.
        if (selector is RecordSelector.BySource { Part: { } part }
            && (V4RecordTables.ModelOf(typeof(TEntity)) is not { } model || !part.Kinds.ContainsKey(model)))
            return;

        var table = TableOf<TEntity>(db);
        var blocks = db.RecreationBlocks.Where(b => b.RecordTable == table);
        var released = selector switch
        {
            RecordSelector.BySource s when V4RecordTables.OfKind(V4RecordKind.StateSpan).Any(t => t.Entity == typeof(TEntity)) =>
                FromSpanSource(s.Source),
            RecordSelector.BySource s => FromSource(s.Source, SourceFilter.StoredDevice<TEntity>(s.Source)),
            RecordSelector.ByWriters w => blocks.Where(b => b.WriterGrantId != null && w.GrantIds.Contains(b.WriterGrantId.Value)),
            _ => throw new ArgumentOutOfRangeException(nameof(selector)),
        };

        var extras = TableOf<DeviceStatusExtrasEntity>(db);
        var correlations = released.Where(b => b.KeyKind == RecreationBlockKind.CorrelationId).Select(b => b.Key);
        await db.RecreationBlocks
            .Where(b => b.RecordTable == extras && b.KeyKind == RecreationBlockKind.CorrelationId && correlations.Contains(b.Key))
            .ExecuteDeleteAsync(ct);
        await released.ExecuteDeleteAsync(ct);

        IQueryable<RecreationBlockEntity> FromSource(string source, string device) =>
            blocks.Where(b => b.DataSource == source || b.Device == device);

        IQueryable<RecreationBlockEntity> FromSpanSource(string source)
        {
            var stored = StateSpan.StoredSource(source);
            return blocks.Where(b => b.DataSource == stored);
        }
    }

    private static string TableOf<TEntity>(NocturneDbContext db) =>
        db.Model.FindEntityType(typeof(TEntity))?.GetTableName()
        ?? throw new InvalidOperationException($"{typeof(TEntity).Name} is not mapped to a table.");

    /// <summary>
    /// How the rows of one table become blocks: the SQL of each identity a re-creation check compares,
    /// read from a row aliased <c>d</c>, and the columns that row must carry.
    /// </summary>
    internal sealed class Source
    {
        private Source(string table, IReadOnlyList<(string Kind, string Sql)> keys, string dataSource, string device,
            string writerGrantId, IReadOnlyList<string> columns)
        {
            Table = table;
            Keys = keys;
            DataSource = dataSource;
            Device = device;
            WriterGrantId = writerGrantId;
            Columns = columns;
        }

        public string Table { get; }

        public IReadOnlyList<(string Kind, string Sql)> Keys { get; }

        private string DataSource { get; }

        private string Device { get; }

        private string WriterGrantId { get; }

        /// <summary>The columns, beside <c>id</c>, <c>deleted_at</c> and <c>deleted_by_user</c>, the row must carry.</summary>
        public IReadOnlyList<string> Columns { get; }

        /// <summary>The blocks of <paramref name="type"/>.</summary>
        public static Source For(IEntityType type)
        {
            var table = SqlIdentifier.Require(type.GetTableName()!, nameof(type));
            var columns = new List<string>();

            string? Column(string property)
            {
                if (type.FindProperty(property)?.GetColumnName() is not { } column)
                    return null;
                columns.Add(SqlIdentifier.Require(column, property));
                return "d." + column;
            }

            var keys = new List<(string, string)> { (RecreationBlockKind.Id, "d.id::text") };
            if (Column(nameof(ILegacyIdentified.LegacyId)) is { } legacyId)
                keys.Add((RecreationBlockKind.LegacyId, $"NULLIF({legacyId}, '')"));
            if (typeof(IWireHashedKey).IsAssignableFrom(type.ClrType))
                keys.AddRange(WireNames(Column).Select(name => (RecreationBlockKind.LegacyId, name)));
            if (Column(nameof(IOriginalIdentified.OriginalId)) is { } originalId)
                keys.Add((RecreationBlockKind.OriginalId, $"NULLIF({originalId}, '')"));
            // A sleep session has both, and its key is (Source, OriginalId): its data_source is only the connector.
            var dataSource = typeof(ISourcedEntity).IsAssignableFrom(type.ClrType)
                ? Column(nameof(ISourcedEntity.DataSource))
                : Column("Source") ?? Column(nameof(ISourcedEntity.DataSource)) ?? Column("ExternalSource");
            if (typeof(ISyncDedupable).IsAssignableFrom(type.ClrType)
                && dataSource is not null
                && Column(nameof(ISyncDedupable.SyncIdentifier)) is { } syncIdentifier)
                keys.Add((RecreationBlockKind.SyncKey, $"NULLIF({dataSource}, '') || '|' || NULLIF({syncIdentifier}, '')"));
            if (Column("ExternalSource") is { } externalSource && Column("ExternalId") is { } externalId)
                keys.Add((RecreationBlockKind.ExternalKey, $"NULLIF({externalSource}, '') || '|' || NULLIF({externalId}, '')"));
            if (Column("CorrelationId") is { } correlationId)
                keys.Add((RecreationBlockKind.CorrelationId,
                    $"NULLIF({correlationId}, '00000000-0000-0000-0000-000000000000'::uuid)::text"));

            var device = Column(nameof(ISourcedEntity.Device));
            var writer = Column(nameof(IWriterStamped.WriterGrantId));
            return new Source(table, keys, dataSource ?? "NULL::text", device ?? "NULL::text", writer ?? "NULL::uuid",
                columns.Distinct(StringComparer.Ordinal).ToList());
        }

        /// <summary>
        /// The ids Nightscout may hold a treatment under beside its legacy id: the hash of that id, the prefix of a uuid,
        /// the hash its split-off carbs go under, and the row's own uuid and its prefix. A block of the legacy id kind holds
        /// each, since a pull that finds no row for such an id writes the document under that id itself.
        /// </summary>
        /// <remarks><see cref="Services.WireHashBackfill"/> gives the blocks stored before this the same ids.</remarks>
        private static IEnumerable<string> WireNames(Func<string, string?> column)
        {
            yield return column(nameof(IWireHashedKey.LegacyIdHash))!;
            yield return UuidPrefix(column(nameof(ILegacyIdentified.LegacyId))!);
            yield return "d.id::text";
            yield return UuidPrefix("d.id::text");
            if (column(nameof(CarbIntakeEntity.SplitCarbsHash)) is { } splitCarbs)
                yield return splitCarbs;
        }

        /// <summary><see cref="MongoObjectId.FromGuid"/> of a uuid in either spelling, or null for any other id.</summary>
        /// <remarks>It holds no brace, which the statements around it would read as a parameter.</remarks>
        private static string UuidPrefix(string sql) =>
            $"CASE WHEN length({sql}) IN (32, 36) AND length(replace({sql}, '-', '')) = 32 AND replace({sql}, '-', '') ~* '^[0-9a-f]+$' "
            + $"THEN left(replace(lower({sql}), '-', ''), 24) END";

        /// <summary>
        /// An <c>INSERT</c> of a block for each identity of the rows of <paramref name="from"/>, aliased
        /// <c>d</c>, in the tenant bound as <paramref name="tenantParameter"/>. A block already held is
        /// kept as it was.
        /// </summary>
        /// <param name="from">A relation carrying <see cref="Columns"/>, <c>deleted_at</c> and <c>deleted_by_user</c>.</param>
        /// <param name="tenantParameter">The parameter placeholder of the tenant id, such as <c>{1}</c>.</param>
        /// <param name="userDeletesOnly">Whether only the rows whose latest delete was the user's leave blocks.</param>
        public string InsertFrom(string from, string tenantParameter, bool userDeletesOnly)
        {
            var values = string.Join(", ", Keys.Select(k => $"('{k.Kind}', {k.Sql})"));
            var userOnly = userDeletesOnly ? " AND d.deleted_by_user" : "";
            return $"""
                INSERT INTO recreation_blocks
                    (tenant_id, record_table, key_kind, key, data_source, device, writer_grant_id, deleted_at)
                SELECT {tenantParameter}, '{Table}', k.kind, k.key, {DataSource}, {Device}, {WriterGrantId}, d.deleted_at
                FROM {from} d
                CROSS JOIN LATERAL (VALUES {values}) AS k(kind, key)
                WHERE k.key IS NOT NULL AND d.deleted_at IS NOT NULL{userOnly}
                ON CONFLICT DO NOTHING
                """;
        }
    }
}
