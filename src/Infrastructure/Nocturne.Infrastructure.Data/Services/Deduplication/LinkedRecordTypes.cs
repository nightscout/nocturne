using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Interceptors;
using static Nocturne.Infrastructure.Data.Services.Deduplication.DuplicateMatching;

namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// The record types deduplication links, each with how its rows read as match inputs, and the reads
/// of rows and links every part of deduplication shares.
/// </summary>
public static class LinkedRecordTypes
{
    /// <summary>
    /// How old a link must be before <see cref="DuplicateReconciler.PruneSingletonLinksAsync"/> may delete it as the only
    /// link of its group, and how old a record with no link must be before matching reads it as that
    /// pruned group (<see cref="UnlinkedAsync"/>). A link is written after its record, so every record
    /// whose link was pruned is older than this. A younger record with no link is one whose own
    /// insert-time pass has not run or has failed (<see cref="MissedLinks"/>), which matching must not see: it would
    /// make the later records of an in-flight batch candidates for its earlier ones.
    /// </summary>
    internal static readonly TimeSpan SingletonLinkRetention = TimeSpan.FromDays(1);

    /// <summary>
    /// The records of <paramref name="recordType"/> with no link that are old enough to have been a
    /// pruned singleton, event time within the optional bounds, each as a primary link of a group of
    /// its own that is not yet stored. A caller that puts one into a group stores it. Read with the
    /// history clamp lifted as <see cref="LoadRecordInfoAsync"/> is: such a record was written more than
    /// a day ago, so its event is nearly always before a clamped caller's window.
    /// </summary>
    internal static Task<List<LinkedRecordEntity>> UnlinkedAsync(
        NocturneDbContext db, RecordType recordType, long? fromMills, long? toMills, CancellationToken ct) =>
        TypePhases.SingleOrDefault(p => p.RecordType == recordType) is { } phase
            ? db.WriteWithHistoryClampLiftedAsync(
                token => phase.Unlinked(db, fromMills, toMills, DateTime.UtcNow - SingletonLinkRetention, token), ct)
            : Task.FromResult(new List<LinkedRecordEntity>());

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction holding the tenant's dedup write lock, which
    /// <see cref="DuplicateReconciler.PruneSingletonLinksAsync"/> also takes. Without it a pass could read a singleton
    /// link as a match, the prune delete it, and the pass then add a record to a group that no longer
    /// has a primary, hiding it from every read.
    /// </summary>
    internal static Task<T> UnderWriteLockAsync<T>(
        NocturneDbContext db, Func<CancellationToken, Task<T>> work, CancellationToken ct) =>
        db.ExecuteInTransactionAsync(async token =>
        {
            await LockWritesAsync(db, token);
            return await work(token);
        }, ct: ct);

    /// <summary>Takes the lock of <see cref="UnderWriteLockAsync"/> in the transaction that is open.</summary>
    internal static async Task LockWritesAsync(NocturneDbContext db, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({WriteLockKey(db.TenantId)}, 0))", ct);
        }
    }

    /// <summary>The text the tenant's dedup write lock is hashed from.</summary>
    internal static string WriteLockKey(Guid tenantId) => $"dedup:{tenantId}";

    /// <summary>
    /// Every member of each of the given canonical groups. The whole group is read rather than just
    /// the links inside a matching window, so a same-source record sitting outside the window still
    /// blocks a wide match. A group in <paramref name="unlinked"/> is not stored and its one record is
    /// its only member.
    /// </summary>
    internal static async Task<Dictionary<Guid, List<GroupMember>>> LoadGroupMembersAsync(
        NocturneDbContext db,
        string recordTypeStr,
        List<Guid> canonicalIds,
        IReadOnlyDictionary<Guid, LinkedRecordEntity> unlinked,
        CancellationToken ct)
    {
        var membersByCanonical = new Dictionary<Guid, List<GroupMember>>();
        void Add(Guid canonicalId, Guid recordId, string dataSource)
        {
            if (!membersByCanonical.TryGetValue(canonicalId, out var members))
            {
                members = [];
                membersByCanonical[canonicalId] = members;
            }

            members.Add(new GroupMember(recordId, dataSource));
        }

        var stored = new List<Guid>();
        foreach (var canonicalId in canonicalIds)
        {
            if (unlinked.TryGetValue(canonicalId, out var link))
                Add(canonicalId, link.RecordId, link.DataSource);
            else
                stored.Add(canonicalId);
        }

        if (stored.Count == 0)
            return membersByCanonical;

        var rows = await db.LinkedRecords
            .AsNoTracking()
            .Where(lr => lr.RecordType == recordTypeStr && stored.Contains(lr.CanonicalId))
            .Select(lr => new { lr.CanonicalId, lr.RecordId, lr.DataSource })
            .ToListAsync(ct);

        foreach (var row in rows)
            Add(row.CanonicalId, row.RecordId, row.DataSource);

        return membersByCanonical;
    }

    /// <summary>When the link of each of <paramref name="ids"/> was stamped; one without a link is absent.</summary>
    internal static Task<Dictionary<Guid, DateTime>> LinkedAtAsync(
        NocturneDbContext db, RecordType recordType, Guid[] ids, CancellationToken ct)
    {
        var key = RecordTypeKeys.Key(recordType);
        return db.LookUpPlannedForAsync(
            ids.Length,
            token => db.LinkedRecords.AsNoTracking()
                .Where(lr => lr.RecordType == key && ids.Contains(lr.RecordId))
                .ToDictionaryAsync(lr => lr.RecordId, lr => lr.SysCreatedAt, token),
            ct);
    }

    /// <summary>A record linked into a canonical group, and the source that wrote it.</summary>
    internal sealed record GroupMember(Guid RecordId, string DataSource);

    /// <summary>
    /// The <see cref="RecordType"/> a <c>linked_records.record_type</c> string names, or null when
    /// the column holds a value outside the enum. The column's surface is broader than the enum —
    /// it carries whatever earlier versions wrote — and one such row must neither fail a read nor
    /// block a tenant's remaining reconcile batches, so every caller skips a null.
    /// </summary>
    internal static RecordType? ParseRecordType(string recordType, ILogger logger)
    {
        if (Enum.TryParse<RecordType>(recordType, ignoreCase: true, out var type))
        {
            return type;
        }

        logger.LogWarning("Skipping linked_records row with unknown RecordType '{RecordType}'", recordType);
        return null;
    }

    /// <summary>
    /// Loads, for each requested record id, its <see cref="MatchCriteria"/> and whether the
    /// underlying record is soft-deleted. Soft-deleted rows are included
    /// (<see cref="HistoryPage.IncludingDeleted{T}"/>); record types without a <c>DeletedAt</c>
    /// column report <see cref="RecordInfo.IsDeleted"/> as <see langword="false"/>.
    /// <para>
    /// Read with the history clamp lifted (<see cref="HistoryClampLiftExtensions"/>): a clamped
    /// caller's upload must still match a copy older than its window.
    /// </para>
    /// </summary>
    internal static async Task<Dictionary<Guid, RecordInfo>> LoadRecordInfoAsync(
        NocturneDbContext db,
        RecordType recordType, HashSet<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
            return new Dictionary<Guid, RecordInfo>();

        return V4RecordTables.Of(recordType) is { } table
            ? await db.WriteWithHistoryClampLiftedAsync(token => table.RecordInfoAsync(db, ids, token), ct)
            : new Dictionary<Guid, RecordInfo>();
    }

    /// <summary>
    /// Reads into <paramref name="info"/> what the audit log holds of persons who edited or restored a record that its
    /// source may hold twice, or that is marked as edited already: when they did
    /// (<see cref="RecordInfo.HeldAt"/>) and what they replaced (<see cref="RecordInfo.Given"/>). No other record is
    /// looked up, as nothing reads this of it.
    /// </summary>
    /// <remarks>
    /// Retention deletes the log. An edit is then still known by <see cref="IPersonEditedEntity.EditedFields"/>, but not
    /// what it replaced, and a restore is not known. The system's own restores are not logged.
    /// </remarks>
    internal static async Task MarkPersonActsAsync(
        NocturneDbContext db, RecordType recordType, Dictionary<Guid, RecordInfo> info, CancellationToken ct)
    {
        var repeatable = info.Where(e => e.Value.Criteria.RepeatableAt is not null)
            .Select(e => (
                Id: e.Key, At: e.Value.Criteria.RepeatableAt!.Value, e.Value.HeldByPerson,
                Source: e.Value.Criteria.RepeatableIn?.ToLowerInvariant(), Reach: RepeatReachMillis(recordType, e.Value.Criteria)))
            .OrderBy(e => e.Source, StringComparer.Ordinal).ThenBy(e => e.At)
            .ToList();
        // The longer reach of the two, since another dose can lie between a dose and its copy.
        bool IsRepeated(int first) => first >= 0 && first + 1 < repeatable.Count
            && repeatable[first].Source == repeatable[first + 1].Source
            && repeatable[first + 1].At - repeatable[first].At <= Math.Max(repeatable[first].Reach, repeatable[first + 1].Reach);
        Guid[] asked = [.. repeatable.Where((e, i) => e.HeldByPerson || IsRepeated(i - 1) || IsRepeated(i)).Select(e => e.Id)];
        if (asked.Length == 0 || V4RecordTables.Of(recordType) is not { } table)
            return;

        var type = MutationAuditInterceptor.EntityName(table.Entity);
        var acts = await db.MutationAuditLog.AsNoTracking()
            .Where(a => a.EntityType == type && a.EntityId != null && asked.Contains(a.EntityId.Value)
                && (a.Action == "restore"
                    || (a.Action == "update" && a.ActorSubjectId != null && PersonEdits.PersonAuthTypes.Contains(a.AuthType!))))
            .OrderBy(a => a.CreatedAt)
            .Select(a => new { Id = a.EntityId!.Value, a.Action, a.ChangesJson, a.CreatedAt })
            .ToListAsync(ct);
        foreach (var record in acts
            .Where(a => a.Action == "restore" || (a.ChangesJson is not null && PersonEdits.ChangesAPersonsField(table.Entity, a.ChangesJson)))
            .GroupBy(a => a.Id))
        {
            var held = info[record.Key];
            var edits = record.Where(a => a.Action == "update").Select(a => a.ChangesJson!).ToList();
            var time = edits.Select(PersonEdits.TimeReplacedBy).FirstOrDefault(at => at is not null);
            double? Replaced(string property) =>
                edits.Select(edit => PersonEdits.NumberReplacedBy(edit, property)).FirstOrDefault(number => number is not null);
            var (insulin, carbs) = (Replaced(nameof(MatchCriteria.Insulin)), Replaced(nameof(MatchCriteria.Carbs)));
            info[record.Key] = held with
            {
                HeldByPerson = true,
                HeldAt = record.Last().CreatedAt,
                Given = held.Criteria.RepeatableChanged && (time ?? (object?)insulin ?? carbs) is not null
                    ? held.Criteria with
                    {
                        RepeatableAt = time?.ToMills() ?? held.Criteria.RepeatableAt,
                        Insulin = insulin ?? held.Criteria.Insulin,
                        Carbs = carbs ?? held.Criteria.Carbs,
                        RepeatableChanged = false,
                    }
                    : held.Criteria,
            };
        }
    }

    /// <summary>
    /// Every requested row of one entity type, soft-deleted included, as <paramref name="info"/> reads it.
    /// </summary>
    internal static async Task<Dictionary<Guid, RecordInfo>> LoadAsync<TEntity>(
        NocturneDbContext db,
        Func<TEntity, RecordInfo> info, HashSet<Guid> ids, CancellationToken ct)
        where TEntity : class, ITenantScoped, ISoftDeletable, IIdentified
    {
        var records = await db.Set<TEntity>().AsNoTracking()
            .IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.InferredSensorSessionFilterKey])
            .Where(e => ids.Contains(e.Id)).ToListAsync(ct);
        return records.ToDictionary(e => e.Id, info);
    }

    /// <summary>Rows <see cref="TypePhase.Pages"/> reads per page.</summary>
    internal const int PageSize = 500;

    /// <summary>
    /// One record type as deduplication reads it. <see cref="TypePhase.Name"/> is reported as
    /// <see cref="DeduplicationProgress.CurrentPhase"/>, so callers observe it.
    /// <see cref="TypePhase.OrphanedLinks"/> is this type's links whose record id is absent from the
    /// type's rows with <see cref="NocturneDbContext.SoftDeleteFilterKey"/> lifted, because a
    /// soft-deleted record is still linked. It is a correlated <c>NOT EXISTS</c>: a negated
    /// <c>Contains</c> translates to <c>NOT IN</c>, which PostgreSQL rescans per link once the record
    /// table outgrows work_mem. Tenant isolation stays on, which the <see cref="ITenantScoped"/>
    /// constraint on <see cref="Phase{TEntity}"/> is what guarantees.
    /// </summary>
    /// <param name="RecordType">The record type this phase reads.</param>
    /// <param name="Name">The phase name reported while this type is processed.</param>
    /// <param name="CountAsync">Counts the type's rows, for the total a run reports progress against.</param>
    /// <param name="OrphanedLinks">This type's links whose record no longer exists, soft-deleted records counted as existing.</param>
    /// <param name="Unlinked">
    /// <see cref="UnlinkedAsync"/> for this type: its records created before the given instant with no
    /// link, event time within the optional bounds, each as the singleton group it would have been.
    /// </param>
    /// <param name="Missed">The type's rows a <see cref="MissedLinks"/> pass links, a page at a time.</param>
    /// <param name="Input">A row of this type as a match input.</param>
    /// <param name="Pages">
    /// The type's rows with event time after the given instant (every row for null), as match inputs in
    /// event time order, a page at a time (<see cref="PagesAsync{TEntity}"/>).
    /// </param>
    internal sealed record TypePhase(
        RecordType RecordType,
        string Name,
        Func<NocturneDbContext, CancellationToken, Task<int>> CountAsync,
        Func<NocturneDbContext, IQueryable<LinkedRecordEntity>> OrphanedLinks,
        Func<NocturneDbContext, long?, long?, DateTime, CancellationToken, Task<List<LinkedRecordEntity>>> Unlinked,
        Func<NocturneDbContext, MissedWindow, CancellationToken, Task<MissedPage>> Missed,
        Func<object, DeduplicationInput> Input,
        Func<NocturneDbContext, DateTime?, CancellationToken, IAsyncEnumerable<InputPage>> Pages);

    /// <summary>
    /// The rows stored from <paramref name="Since"/> to before <paramref name="Until"/> that have no link, at most
    /// <paramref name="Take"/> of them, after the row <paramref name="After"/>.
    /// </summary>
    internal readonly record struct MissedWindow(DateTime Since, DateTime Until, (DateTime UpdatedAt, Guid Id)? After, int Take);

    /// <summary>The rows of a <see cref="MissedWindow"/> as match inputs, in the order they were stored, and the row it ends on.</summary>
    internal sealed record MissedPage(List<DeduplicationInput> Inputs, (DateTime UpdatedAt, Guid Id)? Last);

    /// <summary>A page of <see cref="TypePhase.Pages"/>: its inputs and the event time it ends on.</summary>
    internal sealed record InputPage(List<DeduplicationInput> Inputs, DateTime End);

    /// <summary>
    /// Builds one <see cref="TypePhase"/>. <paramref name="timestamp"/> both orders the query and
    /// supplies the event time, so a type whose event time is not <c>Timestamp</c> states it once;
    /// <paramref name="id"/> serves the same two purposes, and <paramref name="createdAt"/> is the
    /// insert stamp <see cref="SingletonLinkRetention"/> is measured on.
    /// </summary>
    internal static TypePhase Phase<TEntity>(
        RecordType recordType,
        string name,
        Func<NocturneDbContext, IQueryable<TEntity>> set,
        Expression<Func<TEntity, DateTime>> timestamp,
        Expression<Func<TEntity, Guid>> id,
        Expression<Func<TEntity, DateTime>> createdAt,
        Func<TEntity, string?> dataSource,
        Func<TEntity, MatchCriteria> criteria) where TEntity : class, ITenantScoped
    {
        var eventTime = timestamp.Compile();
        var recordId = id.Compile();
        var key = RecordTypeKeys.Key(recordType);
        var timestampName = V4RecordTables.MemberName(timestamp);
        var idName = V4RecordTables.MemberName(id);
        var createdAtName = V4RecordTables.MemberName(createdAt);
        IQueryable<TEntity> live(NocturneDbContext context) =>
            set(context).IgnoreQueryFilters([NocturneDbContext.InferredSensorSessionFilterKey]);
        IQueryable<TEntity> everything(NocturneDbContext context) =>
            set(context).IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.InferredSensorSessionFilterKey]);

        DeduplicationInput ToInput(TEntity e) => new(
            recordId(e),
            eventTime(e).ToMills(),
            dataSource(e) ?? DeduplicationInput.UnknownDataSource,
            criteria(e));

        return new TypePhase(
            recordType,
            name,
            (context, ct) => live(context).CountAsync(ct),
            context =>
            {
                var recordIds = everything(context).Select(id);
                return context.LinkedRecords
                    .Where(lr => lr.RecordType == key && !recordIds.Any(recordId => recordId == lr.RecordId));
            },
            async (context, fromMills, toMills, createdBefore, ct) =>
            {
                // Soft-deleted rows included: a pruned link was a link whatever its record's state,
                // and the merge pass reads deleted primaries as evidence.
                var query = everything(context).AsNoTracking()
                    .Where(e => EF.Property<DateTime>(e, createdAtName) < createdBefore
                        && !context.LinkedRecords.Any(lr =>
                            lr.RecordType == key && lr.RecordId == EF.Property<Guid>(e, idName)))
                    .InWindow(
                        e => EF.Property<DateTime>(e, timestampName),
                        fromMills?.ToUtcDateTime(),
                        toMills?.ToUtcDateTime());

                return (await query.ToListAsync(ct)).Select(e => new LinkedRecordEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = context.TenantId,
                    CanonicalId = Guid.CreateVersion7(),
                    RecordType = key,
                    RecordId = recordId(e),
                    SourceTimestamp = eventTime(e).ToMills(),
                    DataSource = dataSource(e) ?? DeduplicationInput.UnknownDataSource,
                    IsPrimary = true,
                }).ToList();
            },
            async (context, window, ct) =>
            {
                var rows = await MissedOf(live(context), context, key, idName, createdAtName, window).ToListAsync(ct);
                var stored = createdAt.Compile();
                return new MissedPage(
                    [.. rows.OrderBy(r => stored(r.Row)).Select(r => ToInput(r.Row))],
                    rows.Count == 0 ? null : (rows[^1].UpdatedAt, recordId(rows[^1].Row)));
            },
            row => ToInput((TEntity)row),
            (context, after, ct) => PagesAsync(live(context), timestamp, ToInput, after, ct));
    }

    internal sealed record MissedRow<TEntity>(TEntity Row, DateTime UpdatedAt);

    /// <summary>
    /// The rows of <paramref name="set"/> in <paramref name="window"/>. No index covers the insert stamp, and a row is
    /// never updated before it is stored, so the update stamp is bounded too: that ranges the
    /// <c>(tenant_id, sys_updated_at, id)</c> index history reads page on.
    /// </summary>
    internal static IQueryable<MissedRow<TEntity>> MissedOf<TEntity>(
        IQueryable<TEntity> set, NocturneDbContext context, string key, string idName, string createdAtName, MissedWindow window)
        where TEntity : class
    {
        const string updatedAtName = nameof(ISystemTimestamped.SysUpdatedAt);
        var (since, until) = (window.Since, window.Until);
        var from = window.After?.UpdatedAt ?? since;
        var rows = set.AsNoTracking()
            .Where(e => EF.Property<DateTime>(e, updatedAtName) >= from
                && EF.Property<DateTime>(e, createdAtName) >= since
                && EF.Property<DateTime>(e, createdAtName) < until
                && !context.LinkedRecords.Any(lr => lr.RecordType == key && lr.RecordId == EF.Property<Guid>(e, idName)));
        if (window.After is { } after)
        {
            var (at, id) = after;
            rows = rows.Where(e => EF.Property<DateTime>(e, updatedAtName) > at
                || EF.Property<Guid>(e, idName).CompareTo(id) > 0);
        }

        return rows
            .OrderBy(e => EF.Property<DateTime>(e, updatedAtName))
            .ThenBy(e => EF.Property<Guid>(e, idName))
            .Take(window.Take)
            .Select(e => new MissedRow<TEntity>(e, EF.Property<DateTime>(e, updatedAtName)));
    }

    /// <summary>
    /// <paramref name="set"/> in <paramref name="timestamp"/> order, strictly after
    /// <paramref name="after"/>, <see cref="PageSize"/> rows to a page. A page ends on a whole
    /// timestamp (the run of rows sharing the last one is drained with it), so the cursor can advance
    /// strictly past it and no row is read twice or skipped, without needing an order over record ids
    /// that both the database and the CLR agree on.
    /// </summary>
    private static async IAsyncEnumerable<InputPage> PagesAsync<TEntity>(
        IQueryable<TEntity> set,
        Expression<Func<TEntity, DateTime>> timestamp,
        Func<TEntity, DeduplicationInput> toInput,
        DateTime? after,
        [EnumeratorCancellation] CancellationToken ct) where TEntity : class
    {
        var timestampProperty = V4RecordTables.MemberName(timestamp);
        var eventTime = timestamp.Compile();
        var ordered = set
            .AsNoTracking()
            .OrderBy(e => EF.Property<DateTime>(e, timestampProperty));

        var cursor = after;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var page = await (cursor is { } from
                    ? ordered.Where(e => EF.Property<DateTime>(e, timestampProperty) > from)
                    : ordered)
                .Take(PageSize)
                .ToListAsync(ct);

            if (page.Count == 0)
                yield break;

            var pageEnd = eventTime(page[^1]);
            if (page.Count == PageSize)
            {
                var tail = await ordered
                    .Where(e => EF.Property<DateTime>(e, timestampProperty) == pageEnd)
                    .ToListAsync(ct);

                page = [.. page.Where(e => eventTime(e) < pageEnd), .. tail];
            }

            cursor = pageEnd;
            yield return new InputPage([.. page.Select(toInput)], pageEnd);
        }
    }

    /// <summary>
    /// Every record type deduplication links, in the order a full run passes over them
    /// (<see cref="V4RecordTables.Deduplicated"/>).
    /// </summary>
    internal static readonly TypePhase[] TypePhases = [.. V4RecordTables.Deduplicated.Select(static t => t.CreatePhase())];

    /// <summary>
    /// The record types deduplication links, in <see cref="TypePhases"/> order. Internal so a test can
    /// drive itself off the registry instead of restating it.
    /// </summary>
    internal static IReadOnlyList<RecordType> DeduplicatedRecordTypes { get; } =
        [.. TypePhases.Select(static p => p.RecordType)];

    /// <summary>The match inputs of <paramref name="rows"/>, rows of <paramref name="recordType"/>.</summary>
    internal static List<DeduplicationInput> InputsOf<TEntity>(RecordType recordType, IEnumerable<TEntity> rows)
        where TEntity : class
    {
        var phase = TypePhases.Single(p => p.RecordType == recordType);
        return [.. rows.Select(row => phase.Input(row))];
    }

    /// <summary>
    /// The <see cref="RecordTypeKeys"/> key the rows of <paramref name="entityType"/> are linked
    /// under, or null for a type deduplication does not cover. A hard delete of such rows deletes
    /// their links with them (<see cref="RetentionPurgeExtensions.PurgeOlderThanAsync"/>,
    /// <see cref="PurgeExtensions.PurgeAsync{TEntity}(DbSet{TEntity}, Expression{Func{TEntity, bool}}, CancellationToken)"/>).
    /// </summary>
    public static string? LinkedRecordTypeKeyOf(Type entityType) =>
        DuplicateGroupPrimaries.RecordTypeOf(entityType) is { } recordType ? RecordTypeKeys.Key(recordType) : null;

    /// <summary>
    /// Deletes the links of <paramref name="context"/>'s tenant that have nothing left to point at:
    /// a record id no longer in its type's table, and a record type no <see cref="RecordType"/>
    /// member names, which no caller can read back (<see cref="ParseRecordType"/> skips it). A
    /// soft-deleted record is not an orphan. Every hard-delete path deletes a row's links with it
    /// (<see cref="LinkedRecordTypeKeyOf"/>), so this reads every link the tenant owns to find what
    /// those paths cannot have left; a full run (<see cref="DeduplicationAdmin.RunAsync"/>) runs it
    /// first, and nothing runs it on a schedule.
    /// </summary>
    /// <returns>The number of links deleted.</returns>
    internal static async Task<int> DeleteOrphanedLinksAsync(
        NocturneDbContext context, CancellationToken ct = default)
    {
        var namedTypes = Enum.GetValues<RecordType>().Select(RecordTypeKeys.Key).ToList();

        var deleted = await context.LinkedRecords
            .Where(lr => !namedTypes.Contains(lr.RecordType))
            .ExecuteDeleteAsync(ct);

        foreach (var phase in TypePhases)
        {
            deleted += await phase.OrphanedLinks(context).ExecuteDeleteAsync(ct);
        }

        return deleted;
    }

    internal static IQueryable<LinkedRecordEntity> OrphanedLinksOf(
        NocturneDbContext context, RecordType recordType) =>
        TypePhases.Single(p => p.RecordType == recordType).OrphanedLinks(context);
}
