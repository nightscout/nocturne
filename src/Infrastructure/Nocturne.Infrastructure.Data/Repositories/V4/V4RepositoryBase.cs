using Nocturne.Infrastructure.Data.Interceptors;
using System.Linq.Expressions;
using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Logging;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Shared CRUD, soft-delete, and LegacyId-deduplicated bulk-create implementation for the V4 record
/// repositories. Concrete repositories supply three static-mapper bridges
/// (<see cref="ToEntity"/>, <see cref="ToDomain"/>, <see cref="ApplyUpdate"/>) and keep only their
/// type-specific query methods; everything that was previously copy-pasted across every repository
/// lives here once.
/// </summary>
/// <remarks>
/// Behaviour is intentionally identical to the pre-refactor per-type repositories (the golden suite
/// holds it constant). The per-type strategy point that some types diverge on, SyncId-upsert, is a
/// <see langword="virtual"/> member (<see cref="BulkCreateAsync"/>) for the dedup participants to
/// override; the base implements the LegacyId-only path.
/// </remarks>
/// <typeparam name="TModel">The V4 domain record type.</typeparam>
/// <typeparam name="TEntity">The EF entity type backing <typeparamref name="TModel"/>.</typeparam>
public abstract class V4RepositoryBase<TModel, TEntity>
    where TModel : class, IV4Record
    where TEntity : class, IV4TimeSeriesEntity, IAuditable, ISystemTimestamped
{
    /// <summary>Tenant-scoped context factory. Exposed so subclasses can implement type-specific queries.</summary>
    protected INocturneDbContextFactory ContextFactory { get; }

    /// <summary>
    /// Actor/request metadata for the audited soft-delete path. Exposed so subclasses' type-specific
    /// audited deletes (e.g. DeleteBySyncIdentifierAsync, DeleteByLegacyIdPrefixAsync) share the same
    /// attribution as the base DeleteByLegacyIdAsync.
    /// </summary>
    protected IAuditContext AuditContext { get; }

    /// <summary>Carries the bulk paths' report of what they skipped; see <see cref="SkippedWriteLog.LogSkippedDeleted"/>.</summary>
    protected ILogger Logger { get; }

    /// <summary>Optional: a repo constructed without one tells no one of its writes.</summary>
    private readonly IRecordChangePublisher? _changes;

    /// <summary>
    /// Legacy <see cref="Entry"/> sink fired for glucose-family writes alongside the native V4 broadcast,
    /// so V1/V3 clients on the legacy <c>entries</c> collection still see realtime updates. Optional: when
    /// null (e.g. a non-glucose type or a repo constructed without DI) no entries projection is fired.
    /// The projection is gated to <see cref="WriteOrigin.Live"/> in <see cref="RaiseEntriesProjectionAsync"/>;
    /// <see cref="RaiseEntriesWrittenAsync"/> is not.
    /// </summary>
    private readonly IDataEventSink<Entry>? _entrySink;

    /// <summary>
    /// Links committed inserts into their duplicate groups. Null for a type deduplication does not
    /// cover (<see cref="DuplicateGroupPrimaries.RecordTypeOf{TEntity}"/>), or a repo constructed without it.
    /// </summary>
    private readonly IDuplicateLinker? _linker;

    /// <summary>
    /// Initializes the base with the tenant-scoped context factory, audit context, logger, (optional)
    /// record change publisher, (optional) legacy entry sink and (optional) duplicate linker.
    /// </summary>
    protected V4RepositoryBase(
        INocturneDbContextFactory contextFactory,
        IAuditContext auditContext,
        ILogger logger,
        IRecordChangePublisher? changes = null,
        IDataEventSink<Entry>? entrySink = null,
        IDuplicateLinker? linker = null)
    {
        ContextFactory = contextFactory;
        AuditContext = auditContext;
        Logger = logger;
        _changes = changes;
        _entrySink = entrySink;
        _linker = linker;
    }

    /// <summary>
    /// Publishes that this type was written, with no record to announce. <see cref="RaiseBroadcastAsync"/>
    /// publishes for every write that reaches it; a write that does not calls this itself.
    /// </summary>
    protected Task ReportWrittenAsync() => ReportWrittenAsync([typeof(TModel)]);

    /// <summary><see cref="ReportWrittenAsync()"/> for each of <paramref name="recordTypes"/>.</summary>
    protected Task ReportWrittenAsync(IEnumerable<Type> recordTypes) => _changes.PublishWrittenAsync(recordTypes);

    /// <summary>
    /// <see cref="ReportWrittenAsync()"/> of a sweep, with those of the records it deleted that upstream may hold a document
    /// for. It is a <see cref="WriteOrigin.Backfill"/>, so no client is told of a record.
    /// </summary>
    protected Task ReportSweptAsync(IReadOnlyList<TModel> heldUpstream) =>
        PublishAsync([], [], heldUpstream, [], [], [], [], WriteOrigin.Backfill, CancellationToken.None);

    private Task PublishAsync(
        IReadOnlyList<TModel> created,
        IReadOnlyList<TModel> updated,
        IReadOnlyList<TModel> deleted,
        IReadOnlyCollection<Guid> hidden,
        IReadOnlyCollection<Guid> joined,
        IReadOnlyCollection<Guid> deletedCopies,
        IReadOnlyList<TModel> vacated,
        WriteOrigin origin,
        CancellationToken ct,
        bool reannounced = false,
        IReadOnlyCollection<RegroupedRecord>? regrouped = null,
        IReadOnlyCollection<Guid>? outranked = null,
        IReadOnlyList<TModel>? separated = null) =>
        _changes?.PublishAsync(
            new RecordsChanged(
            [
                new RecordTypeChange(typeof(TModel), origin, created, updated, deleted)
                {
                    Hidden = hidden, Joined = joined, DeletedCopies = deletedCopies, Vacated = vacated,
                    Reannounced = reannounced, Regrouped = regrouped ?? [], Outranked = outranked ?? [],
                    Separated = separated ?? [],
                },
                .. (regrouped ?? []).Select(record => record.RecordType).Distinct().Where(type => type != typeof(TModel))
                    .Select(type => new RecordTypeChange(type, origin, [], [], [])),
            ]), ct)
        ?? Task.CompletedTask;

    /// <summary>
    /// Projects a domain model to the legacy <see cref="Entry"/> shape, or null when the type has no
    /// legacy projection. The glucose-family repos override this; non-glucose types project nothing.
    /// </summary>
    protected virtual Entry? ProjectToLegacyEntry(TModel model) => null;

    /// <summary>
    /// Filters the models that reach the single-stream surfaces: the legacy <see cref="Entry"/>
    /// projection and <see cref="OnLiveVisibleCreatedAsync"/>. SensorGlucose overrides this with
    /// canonical stream selection so a losing CGM's live writes don't interleave into v1/v3 clients'
    /// dataUpdate feed or the Home Assistant glucose relay. Deletes are never filtered — a
    /// previously-broadcast record must always emit its removal. The native V4 broadcast is
    /// unaffected (multi-stream access is a V4 concern).
    /// </summary>
    protected virtual Task<IReadOnlyList<TModel>> FilterLegacyProjectionAsync(
        IReadOnlyList<TModel> models, CancellationToken ct) => Task.FromResult(models);

    /// <summary>
    /// Raises the events for a just-committed write. The record change is published for every origin,
    /// and its subscribers decide what an origin means (<see cref="IRecordChangePublisher"/>); the legacy
    /// entry projection fires only for <see cref="WriteOrigin.Live"/> writes (backfill imports stay silent
    /// so clients aren't flooded), and <see cref="RaiseEntriesWrittenAsync"/> for every origin. Every
    /// write that broadcasts routes through here; a write that does not (an update the material gate
    /// does not count, a collapsed bulk delete, or a subclass's own bulk statement) calls
    /// <see cref="ReportWrittenAsync()"/> itself.
    /// <c>vacated</c> holds the stored state of updated records before the write, for
    /// <see cref="RaiseEntriesWrittenAsync"/> and <see cref="RecordTypeChange.Vacated"/>: it is not a record any more, so
    /// the V4 broadcast and the legacy projection never send it. It may name a row the history clamp hides from the writer
    /// (<see cref="AsSent"/>), so it reaches only internal sinks and never a client.
    /// <c>promoted</c> holds the copies a delete promoted in place of <c>deleted</c>
    /// (<see cref="RaiseLiveDeleteAsync"/>).
    /// <c>reannounced</c> says <c>created</c> and <c>updated</c> are rows reads show again or under another
    /// identity, whose values no one changed (<see cref="RecordTypeChange.Reannounced"/>): the upstream a
    /// <see cref="NightscoutPull"/> took one from still holds it, so its entry is announced as that pull.
    /// <c>hidden</c> holds <see cref="RecordTypeChange.Hidden"/>, <c>joined</c> <see cref="RecordTypeChange.Joined"/>,
    /// <c>deletedCopies</c> <see cref="RecordTypeChange.DeletedCopies"/>, <c>regrouped</c> <see cref="RecordTypeChange.Regrouped"/>,
    /// <c>outranked</c> <see cref="RecordTypeChange.Outranked"/>, <c>separated</c> <see cref="RecordTypeChange.Separated"/>.
    /// </summary>
    protected async Task RaiseBroadcastAsync(
        IReadOnlyList<TModel> created,
        IReadOnlyList<TModel> updated,
        IReadOnlyList<TModel> deleted,
        WriteOrigin origin,
        CancellationToken ct,
        IReadOnlyList<TModel>? vacated = null,
        IReadOnlyList<TModel>? promoted = null,
        bool reannounced = false,
        IReadOnlyCollection<Guid>? hidden = null,
        IReadOnlyCollection<Guid>? joined = null,
        IReadOnlyCollection<Guid>? deletedCopies = null,
        IReadOnlyCollection<RegroupedRecord>? regrouped = null,
        IReadOnlyCollection<Guid>? outranked = null,
        IReadOnlyList<TModel>? separated = null)
    {
        await PublishAsync(
            created, updated, deleted, hidden ?? [], joined ?? [], deletedCopies ?? [], vacated ?? [], origin, ct, reannounced, regrouped, outranked,
            separated);
        await RaiseEntriesWrittenAsync(created, updated, deleted, vacated ?? [], ct);
        await RaiseEntriesProjectionAsync(created, updated, deleted, origin, reannounced, ct);
        await RaiseLiveCreatedAsync(created, origin, ct);
        await RaiseLiveDeleteAsync(deleted, promoted ?? [], origin, ct);
    }

    /// <summary>
    /// Runs the type's domain reaction to just-created records, sharing the <see cref="WriteOrigin.Live"/>
    /// gate with the broadcast and the legacy projection so backfill imports stay inert here too.
    /// </summary>
    private async Task RaiseLiveCreatedAsync(IReadOnlyList<TModel> created, WriteOrigin origin, CancellationToken ct)
    {
        if (origin != WriteOrigin.Live || created.Count == 0)
            return;

        await OnLiveCreatedAsync(created, ct);
    }

    /// <summary>
    /// Hook for a post-commit domain reaction to live creates. Default is a no-op; only types that own a
    /// reaction override it (device events advance tracker instances). Runs after the write has committed,
    /// so an override that throws faults the caller on work the write itself no longer depends on.
    /// </summary>
    protected virtual Task OnLiveCreatedAsync(IReadOnlyList<TModel> created, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// The <see cref="RaiseLiveCreatedAsync"/> counterpart for deletes: the deleted records first, then
    /// the copies promoted in their place, which restart what undoing the deleted ones took away.
    /// </summary>
    private async Task RaiseLiveDeleteAsync(
        IReadOnlyList<TModel> deleted, IReadOnlyList<TModel> promoted, WriteOrigin origin, CancellationToken ct)
    {
        if (origin != WriteOrigin.Live)
            return;

        if (deleted.Count > 0)
            await OnLiveDeletedAsync(deleted, ct);
        if (promoted.Count > 0)
            await OnLivePromotedAsync(promoted, ct);
    }

    /// <summary>
    /// <see cref="RaiseLiveDeleteAsync"/> for a live delete that wrote <paramref name="deletedIds"/> and
    /// <paramref name="promotedIds"/> without this repository.
    /// </summary>
    protected async Task ReactToLiveDeleteAsync(
        IReadOnlyCollection<Guid> deletedIds, IReadOnlyCollection<Guid> promotedIds, CancellationToken ct)
    {
        if (deletedIds.Count == 0 && promotedIds.Count == 0)
            return;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var deleted = deletedIds.Count == 0
            ? []
            : (await ctx.Set<TEntity>().IncludingDeleted().AsNoTracking().Where(e => deletedIds.Contains(e.Id)).ToListAsync(ct))
                .Select(ToDomain).ToList();
        await RaiseLiveDeleteAsync(deleted, await LoadAsync(ctx, promotedIds, ct), WriteOrigin.Live, ct);
    }

    /// <summary>The <see cref="OnLiveCreatedAsync"/> counterpart for live soft-deletes.</summary>
    protected virtual Task OnLiveDeletedAsync(IReadOnlyList<TModel> deleted, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// The coarse substitute for per-record delete events when a delete matched more rows than
    /// <see cref="AuditedBulkDeleteExtensions.BroadcastMaterializationCap"/>: the legacy entries sink's
    /// collection-level bulk-delete signal (the eHbA1c cache clear plus a count-only storage-delete
    /// broadcast). A <see cref="RecordTypeChange"/> has no coarse form, so V4 subscribers see no delete
    /// event and converge on their next read.
    /// </summary>
    private async Task RaiseBulkDeleteBroadcastAsync(int deletedCount, WriteOrigin origin, CancellationToken ct)
    {
        if (origin != WriteOrigin.Live || _entrySink is null || deletedCount <= 0)
            return;

        await _entrySink.OnBulkDeletedAsync(deletedCount, ct);
    }

    /// <summary>
    /// Tells the legacy entry sink what a committed write touched, for every <see cref="WriteOrigin"/>
    /// and without the canonical-stream filter, so a sink that keeps derived data current sees
    /// backfills, imports and non-canonical streams the realtime projection leaves out. An updated
    /// record that moved also reports the reading it left, from its <paramref name="vacated"/> state.
    /// </summary>
    private async Task RaiseEntriesWrittenAsync(
        IReadOnlyList<TModel> created,
        IReadOnlyList<TModel> updated,
        IReadOnlyList<TModel> deleted,
        IReadOnlyList<TModel> vacated,
        CancellationToken ct)
    {
        if (_entrySink is null)
            return;

        var reached = vacated.Count == 0 ? [] : updated.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
        var left = vacated
            .Where(m => reached.ContainsKey(m.Id))
            .Select(m => (Before: ProjectToLegacyEntry(m), After: ProjectToLegacyEntry(reached[m.Id])))
            .Where(p => p.Before is not null && p.Before.Date != p.After?.Date)
            .Select(p => p.Before!);
        var written = created.Concat(updated).Concat(deleted)
            .Select(ProjectToLegacyEntry)
            .OfType<Entry>()
            .Concat(left)
            .ToList();
        if (written.Count > 0)
            await _entrySink.OnWrittenAsync(written, ct);
    }

    /// <summary>
    /// Hook for live creates that survive <see cref="FilterLegacyProjectionAsync"/>. Default is a no-op;
    /// SensorGlucose relays them as the Home Assistant hub's <c>glucose_reading</c>.
    /// </summary>
    protected virtual Task OnLiveVisibleCreatedAsync(IReadOnlyList<TModel> visibleCreated, CancellationToken ct) =>
        Task.CompletedTask;

    /// <summary>
    /// Runs the single-stream surfaces of a live write: <see cref="OnLiveVisibleCreatedAsync"/>, then the
    /// legacy entry sink with the write projected to the <see cref="Entry"/> shape. Gated to
    /// <see cref="WriteOrigin.Live"/>; the projection is a no-op when no sink is wired or the type has no
    /// projection (<see cref="ProjectToLegacyEntry"/> returns null).
    /// </summary>
    private async Task RaiseEntriesProjectionAsync(
        IReadOnlyList<TModel> created,
        IReadOnlyList<TModel> updated,
        IReadOnlyList<TModel> deleted,
        WriteOrigin origin,
        bool reannounced,
        CancellationToken ct)
    {
        if (origin != WriteOrigin.Live)
            return;

        var visibleCreated = created.Count > 0 ? await FilterLegacyProjectionAsync(created, ct) : created;
        if (visibleCreated.Count > 0)
            await OnLiveVisibleCreatedAsync(visibleCreated, ct);

        if (_entrySink is null)
            return;

        foreach (var sameSource in visibleCreated.GroupBy(UpstreamStillHolds))
        {
            var createdEntries = sameSource.Select(ProjectToLegacyEntry).OfType<Entry>().ToList();
            using var held = sameSource.Key ? NightscoutPull.Begin() : null;
            // Stryker disable once Equality : a group is never empty, and every repository given an entry sink projects each row it holds
            if (createdEntries.Count > 0)
                await _entrySink.OnCreatedAsync(createdEntries, ct);
        }

        var visibleUpdated = updated.Count > 0 ? await FilterLegacyProjectionAsync(updated, ct) : updated;
        foreach (var m in visibleUpdated)
            if (ProjectToLegacyEntry(m) is { } e)
            {
                using var held = UpstreamStillHolds(m) ? NightscoutPull.Begin() : null;
                await _entrySink.OnUpdatedAsync(e, ct);
            }

        foreach (var m in deleted)
            if (ProjectToLegacyEntry(m) is { } e)
                await _entrySink.OnDeletedAsync(e, ct);

        bool UpstreamStillHolds(TModel m) => reannounced && DataSources.IsNightscoutConnector(m.DataSource);
    }

    /// <summary>
    /// True if an upserted-in-place tracked entity changed materially (worth an <c>update</c> broadcast).
    /// Same predicate the audit interceptor uses, so "broadcast update" ⟺ "audited change".
    /// </summary>
    protected static bool HasMaterialChange(NocturneDbContext ctx, TEntity entity)
        => V4MaterialChange.HasMaterialChange(ctx.Entry(entity));

    // ── Per-type static-mapper bridges (the only code the base needs from each repository) ──

    /// <summary>Maps a domain model to its EF entity (delegates to the type's static mapper).</summary>
    protected abstract TEntity ToEntity(TModel model);

    /// <summary>Maps an EF entity to its domain model (delegates to the type's static mapper).</summary>
    protected abstract TModel ToDomain(TEntity entity);

    /// <summary>
    /// Whether <see cref="BulkUpsertAsync"/> writes <paramref name="record"/> onto <paramref name="stored"/>,
    /// the live row that carries its legacy id: always, unless a table whose legacy ids two records can
    /// share says otherwise. A record it refuses goes to the insert path, where the recreation guard
    /// decides whether it is stored.
    /// </summary>
    protected virtual bool UpdatesStored(TEntity stored, TModel record) => true;

    /// <summary>Applies a domain model's values onto an existing tracked entity (in-place update).</summary>
    protected abstract void ApplyUpdate(TEntity target, TModel source);

    /// <summary>
    /// Runs <paramref name="write"/>, which applies a write onto the stored <paramref name="row"/>, by the rule of
    /// <see cref="PersonEdits"/>. Every write that maps a record onto a stored row goes through it.
    /// </summary>
    protected void WriteOnto(TEntity row, Action write) => PersonEdits.Write(row, AuditContext, write);

    /// <summary>
    /// <see cref="PersonEdits.AgainAsync{TRow, TResult}"/>. The row can be of another type, moved with its group
    /// (<see cref="TreatmentGroups"/>).
    /// </summary>
    protected static Task<T> AgainAfterAnEditAsync<T>(Func<Task<T>> write) => PersonEdits.AgainAsync<TEntity, T>(write);

    /// <summary>
    /// Settles the device links a write left on <paramref name="written"/>: one that named no device takes
    /// the one of <paramref name="stored"/>, and <see cref="PatientDeviceIds.None"/> becomes no link.
    /// </summary>
    protected static void SettleDeviceLinks(TEntity written, DeviceLinks stored = default)
    {
        if (written is IDeviceLinkedEntity device)
            device.DeviceId ??= stored.DeviceId;

        if (written is not IPatientDeviceLinkedEntity linked)
            return;

        var link = linked.PatientDeviceId ?? stored.PatientDeviceId;
        linked.PatientDeviceId = link == PatientDeviceIds.None ? null : link;
    }

    /// <summary>The devices a row links to; null for a link its type does not have.</summary>
    protected readonly record struct DeviceLinks(Guid? DeviceId, Guid? PatientDeviceId)
    {
        internal static DeviceLinks Of(TEntity row) =>
            new((row as IDeviceLinkedEntity)?.DeviceId, (row as IPatientDeviceLinkedEntity)?.PatientDeviceId);

        /// <summary>These links, with each one they lack taken from <paramref name="earlier"/>.</summary>
        internal DeviceLinks Or(DeviceLinks earlier) =>
            new(DeviceId ?? earlier.DeviceId, PatientDeviceId ?? earlier.PatientDeviceId);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.GetAsync" />
    /// <remarks>Reads through <see cref="PagedRead"/>, so it hides the non-primary copies of duplicate groups.</remarks>
    public async Task<IEnumerable<TModel>> GetAsync(
        DateTime? from, DateTime? to, string? device, string? source,
        int limit = 100, int offset = 0, bool descending = true,
        CancellationToken ct = default)
    {
        var entities = await PageAsync("all", from, to, device, source, limit, offset, descending, ct);
        return entities.Select(ToDomain);
    }

    /// <summary>
    /// The rows of <see cref="PagedRead"/>, from an open <see cref="HistoryReadWindow"/> when it can answer.
    /// <paramref name="what"/> names <paramref name="extra"/> there.
    /// </summary>
    private protected async Task<List<TEntity>> PageAsync(
        string what,
        DateTime? from, DateTime? to, string? device, string? source,
        int limit, int offset, bool descending, CancellationToken ct,
        Func<IQueryable<TEntity>, IQueryable<TEntity>>? extra = null)
    {
        var asked = new HistoryReadWindow.TimePage(from, to, limit, offset, descending);
        return device is null && source is null
            && await HistoryReadWindow.PageAsync(this, what, asked, e => e.Timestamp, ReadAsync) is { } held
                ? held
                : await ReadAsync(asked);

        async Task<List<TEntity>> ReadAsync(HistoryReadWindow.TimePage page)
        {
            await using var ctx = await ContextFactory.CreateAsync(ct);
            return await PagedRead(
                ctx.Set<TEntity>().AsNoTracking(), page.From, page.To, device, source, page.Limit, page.Offset,
                page.Descending, extra).ToListAsync(ct);
        }
    }

    /// <summary>
    /// <paramref name="project"/> of the newest of <paramref name="of"/> at or before <paramref name="asOf"/>, or of all
    /// when it is null, from an open <see cref="HistoryReadWindow"/> when it can answer. Non-primary copies count.
    /// <paramref name="what"/> names <paramref name="of"/> and <paramref name="project"/> there. Null when there is none.
    /// </summary>
    private protected async Task<TRow?> NewestAsync<TRow>(
        string what, DateTime? asOf, Func<IQueryable<TEntity>, IQueryable<TEntity>>? of,
        Expression<Func<TEntity, TRow>> project, Func<TRow, DateTime> at, CancellationToken ct)
        where TRow : class
    {
        var asked = new HistoryReadWindow.TimePage(null, asOf, 1, 0, Descending: true);
        var rows = await HistoryReadWindow.PageAsync(this, what, asked, at, ReadAsync) ?? await ReadAsync(asked);
        return rows.FirstOrDefault();

        async Task<List<TRow>> ReadAsync(HistoryReadWindow.TimePage page)
        {
            await using var ctx = await ContextFactory.CreateAsync(ct);
            var rows = ctx.Set<TEntity>().AsNoTracking().InWindow(page.From, page.To);
            return await (of is null ? rows : of(rows))
                .InObservationOrder(page.Descending)
                .Skip(page.Offset).Take(page.Limit)
                .Select(project)
                .ToListAsync(ct);
        }
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.ILegacyKeyedRepository{T}.GetIncludingDeletedAsync" />
    /// <remarks>Reads through <see cref="PagedRead"/> over the rows with the soft-delete filter lifted.</remarks>
    public async Task<IReadOnlyList<HistoryRecord<TModel>>> GetIncludingDeletedAsync(
        DateTime? from, DateTime? to, string? source, int limit, bool descending, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await PagedRead(
            ctx.Set<TEntity>().IncludingDeleted().AsNoTracking(),
            from, to, device: null, source, limit, offset: 0, descending).ToListAsync(ct);
        return entities.Select(e => new HistoryRecord<TModel>(ToDomain(e), e.DeletedAt is not null)).ToList();
    }

    /// <summary>
    /// The read every <c>GetAsync</c> of a record type serves: the time window, device and source,
    /// <paramref name="extra"/>, the duplicate filter (<see cref="ReadVisibilityFilter.ExcludeDuplicatesWhereFlagged{TEntity}"/>),
    /// the keyset cursor, <paramref name="order"/> (observation order by default) and the page.
    /// </summary>
    /// <remarks>
    /// A cursor given as both <paramref name="afterTimestamp"/> and <paramref name="afterId"/> replaces
    /// <paramref name="offset"/>: it seeks to the cursor row instead of skipping to it.
    /// </remarks>
    protected static IQueryable<TEntity> PagedRead(
        IQueryable<TEntity> rows,
        DateTime? from, DateTime? to, string? device, string? source,
        int limit, int offset, bool descending,
        Func<IQueryable<TEntity>, IQueryable<TEntity>>? extra = null,
        DateTime? afterTimestamp = null, Guid? afterId = null,
        Func<IQueryable<TEntity>, IOrderedQueryable<TEntity>>? order = null)
    {
        var query = Matching(rows, from, to, device, source, extra);

        var seeking = afterTimestamp.HasValue && afterId.HasValue;
        if (seeking)
        {
            query = descending
                ? query.Where(e => e.Timestamp < afterTimestamp!.Value
                    || (e.Timestamp == afterTimestamp.Value && e.Id < afterId!.Value))
                : query.Where(e => e.Timestamp > afterTimestamp!.Value
                    || (e.Timestamp == afterTimestamp.Value && e.Id > afterId!.Value));
        }

        query = order != null ? order(query) : query.InObservationOrder(descending);
        return (seeking ? query : query.Skip(offset)).Take(limit);
    }

    /// <summary>
    /// The rows a list read matches: the time window, device and source, <paramref name="extra"/> and
    /// the duplicate filter. <see cref="PagedRead"/> pages it and the counts count it, so a total
    /// cannot disagree with its page.
    /// </summary>
    protected static IQueryable<TEntity> Matching(
        IQueryable<TEntity> rows,
        DateTime? from, DateTime? to, string? device, string? source,
        Func<IQueryable<TEntity>, IQueryable<TEntity>>? extra = null)
    {
        var query = InWindow(rows, from, to, device);
        if (source != null) query = query.Where(e => e.DataSource == source);
        if (extra != null) query = extra(query);
        return query.ExcludeDuplicatesWhereFlagged();
    }

    /// <summary>The rows of any of <paramref name="dataSources"/>, or every row when it is null.</summary>
    protected static IQueryable<TEntity> OfSources(IQueryable<TEntity> query, IReadOnlyCollection<string>? dataSources) =>
        dataSources is null ? query : query.Where(e => e.DataSource != null && dataSources.Contains(e.DataSource));

    /// <summary>Returns the records sharing <paramref name="correlationId"/>.</summary>
    public async Task<IEnumerable<TModel>> GetByCorrelationIdAsync(Guid correlationId, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await ctx.Set<TEntity>()
            .AsNoTracking()
            .Where(e => e.CorrelationId == correlationId)
            .ToListAsync(ct);
        return entities.Select(ToDomain).ToList();
    }

    /// <summary>Returns the records sharing any of <paramref name="correlationIds"/>; none for an empty set.</summary>
    public async Task<IEnumerable<TModel>> GetByCorrelationIdsAsync(
        IEnumerable<Guid> correlationIds, CancellationToken ct = default) =>
        [.. (await ReadCorrelatedAsync(correlationIds, ct)).Select(ToDomain)];

    /// <summary><see cref="GetByCorrelationIdsAsync"/>, with whether each record is a hidden copy.</summary>
    public async Task<IEnumerable<CorrelatedRecord<TModel>>> GetCorrelatedAsync(
        IEnumerable<Guid> correlationIds, CancellationToken ct = default) =>
        [
            .. (await ReadCorrelatedAsync(correlationIds, ct))
                .Select(e => new CorrelatedRecord<TModel>(ToDomain(e), e is IDuplicateFlagged { IsDuplicate: true })),
        ];

    private async Task<IReadOnlyList<TEntity>> ReadCorrelatedAsync(IEnumerable<Guid> correlationIds, CancellationToken ct)
    {
        var ids = correlationIds.Distinct().ToList();
        if (ids.Count == 0) return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.Set<TEntity>()
            .AsNoTracking()
            .Where(e => e.CorrelationId != null && ids.Contains(e.CorrelationId.Value))
            .ToListAsync(ct);
    }

    /// <summary>
    /// The time window and device filter of <see cref="GetAsync"/>, shared with the counts that must
    /// agree with it.
    /// </summary>
    internal static IQueryable<TEntity> InWindow(
        IQueryable<TEntity> query, DateTime? from, DateTime? to, string? device)
    {
        query = query.InWindow(from, to);
        if (ColumnText.DeviceOrApp(device) is { } stored) query = query.Where(e => e.Device == stored);
        return query;
    }

    /// <summary>
    /// Upload duplicate probe: the newest stored record from <paramref name="device"/> (any device
    /// when <c>null</c>) in <paramref name="from"/>..<paramref name="to"/>, or <c>null</c>.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="InWindow"/>, <paramref name="to"/> is exclusive: the probe asks for one
    /// millisecond, and an inclusive end would report the next millisecond's record as a duplicate.
    /// </remarks>
    public virtual async Task<TModel?> FindStoredDuplicateAsync(
        string? device, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var query = ctx.Set<TEntity>().AsNoTracking()
            .Where(e => e.Timestamp >= from && e.Timestamp < to);
        if (ColumnText.DeviceOrApp(device) is { } stored) query = query.Where(e => e.Device == stored);
        var entity = await query
            .OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : ToDomain(entity);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.GetByIdAsync" />
    public async Task<TModel?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await ctx.Set<TEntity>().FindAsync([id], ct);
        return entity is null ? null : ToDomain(entity);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.GetByIdsAsync" />
    public async Task<IReadOnlyList<TModel>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await LoadAsync(ctx, ids, ct);
    }

    /// <summary>Returns a single record by its legacy (MongoDB ObjectId) identifier, or null.</summary>
    public async Task<TModel?> GetByLegacyIdAsync(string legacyId, CancellationToken ct = default)
    {
        var forms = LegacyKeyCase.LookupForms<TEntity>(legacyId);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await ctx.Set<TEntity>().FirstOrDefaultAsync(e => e.LegacyId != null && forms.Contains(e.LegacyId), ct);
        return entity is null ? null : ToDomain(entity);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetByLegacyIdsAsync" />
    public async Task<IEnumerable<TModel>> GetByLegacyIdsAsync(
        IEnumerable<string> legacyIds, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await LoadByLegacyIdsAsync(ctx, legacyIds, ct);
    }

    protected async Task<IReadOnlyList<TModel>> LoadByLegacyIdsAsync(
        NocturneDbContext ctx, IEnumerable<string> legacyIds, CancellationToken ct)
    {
        var ids = LegacyKeyCase.LookupForms<TEntity>(legacyIds);
        if (ids.Length == 0) return [];

        var entities = await ctx.Set<TEntity>()
            .AsNoTracking()
            .Where(e => e.LegacyId != null && ids.Contains(e.LegacyId))
            .ToListAsync(ct);
        return entities.Select(ToDomain).ToList();
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetByLegacyIdUuidPrefixAsync" />
    /// <remarks>Matches through <see cref="LegacyWireIdLookups.UuidPrefixRanges{TEntity}"/>.</remarks>
    public async Task<TModel?> GetByLegacyIdUuidPrefixAsync(string objectId, CancellationToken ct = default)
    {
        if (!MongoObjectId.IsObjectId(objectId))
            return null;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await UuidPrefixed(ctx, objectId).OrderBy(e => e.Id).FirstOrDefaultAsync(ct);
        return entity is null ? null : ToDomain(entity);
    }

    /// <summary>The rows whose UUID legacy id has <paramref name="objectId"/> as its 24-hex prefix.</summary>
    private static IQueryable<TEntity> UuidPrefixed(NocturneDbContext ctx, string objectId) =>
        UuidPrefixRanges(objectId)
            .Select(range => ctx.Set<TEntity>().Where(range))
            .Aggregate(Queryable.Concat);

    private static IEnumerable<Expression<Func<TEntity, bool>>> UuidPrefixRanges(string objectId) =>
        LegacyWireIdLookups.UuidPrefixRanges<TEntity>(objectId);

    /// <summary>
    /// Served ids <see cref="GetByServedIdsAsync"/> reads in one statement; a statement for fewer repeats
    /// the last, so every read has one shape.
    /// </summary>
    internal const int ServedIdsPerStatement = LegacyWireIdLookups.IdsPerStatement;

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetByServedIdsAsync" />
    public async Task<IReadOnlyList<TModel>> GetByServedIdsAsync(
        IReadOnlyCollection<string> objectIds, CancellationToken ct = default)
    {
        var ids = objectIds.Where(MongoObjectId.IsObjectId).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var found = new List<TEntity>();
        foreach (var chunk in ids.Chunk(ServedIdsPerStatement))
        {
            List<Expression<Func<TEntity, bool>>> matches = [e => e.LegacyId != null && chunk.Contains(e.LegacyId)];
            foreach (var id in chunk.Concat(Enumerable.Repeat(chunk[^1], ServedIdsPerStatement - chunk.Length)))
            {
                if (MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high))
                    matches.Add(e => e.Id >= low && e.Id <= high);
                matches.AddRange(UuidPrefixRanges(id));
            }

            found.AddRange(await ctx.Set<TEntity>().AsNoTracking()
                .Where(LegacyWireIdLookups.AnyOf(matches))
                .ToListAsync(ct));
        }

        return [.. found.DistinctBy(e => e.Id).Select(ToDomain)];
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetByLegacyIdHashAsync" />
    /// <remarks>
    /// Mirrors <see cref="MongoObjectId.Coerce"/> in SQL: the first 12 bytes of the SHA-256 of the
    /// UTF-8 legacy id, as lowercase hex.
    /// </remarks>
    public async Task<TModel?> GetByLegacyIdHashAsync(string objectId, CancellationToken ct = default)
    {
        if (!MongoObjectId.IsObjectId(objectId))
            return null;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        // Ordered here: with an ORDER BY id LIMIT 1 the planner may walk the primary key, which is every tenant's rows,
        // until one matches, and an id that names nothing matches none.
        var found = await (await WhereLegacyIdHashesToAsync(ctx, objectId, deleted: false, ct)).ToListAsync(ct);
        return found.MinBy(e => e.Id.ToString("N"), StringComparer.Ordinal) is { } entity ? ToDomain(entity) : null;
    }

    /// <summary>
    /// The rows whose legacy id <see cref="MongoObjectId.Coerce"/> hashes into
    /// <paramref name="objectId"/>, under the context's query filters: the deleted rows when
    /// <paramref name="deleted"/>, else the live ones.
    /// </summary>
    /// <remarks>
    /// A table of <see cref="IWireHashedKey"/> rows is read by the stored hash once each row of the tenant has it. Until
    /// then, and on any other table, no index holds the hash, so the statement names the predicate of the partial
    /// <c>(tenant_id, legacy_id)</c> index that holds the rows it asks for. The planner then walks the
    /// tenant's entries of that index, or of another that leads with the tenant and holds those rows, rather than every
    /// row of the table.
    /// </remarks>
    private static async Task<IQueryable<TEntity>> WhereLegacyIdHashesToAsync(
        NocturneDbContext ctx, string objectId, bool deleted, CancellationToken ct)
    {
        if (typeof(IWireHashedKey).IsAssignableFrom(typeof(TEntity)) && await WireHashBackfill.HasWalkedAsync(ctx, ct))
            return ctx.Set<TEntity>().Where(e => EF.Property<string?>(e, nameof(IWireHashedKey.LegacyIdHash)) == objectId);

        var entityType = ctx.Model.FindEntityType(typeof(TEntity))!;
        var tableName = SqlIdentifier.Require(entityType.GetTableName()!, nameof(TEntity));
        var schema = entityType.GetSchema();
        var table = schema is null ? tableName : SqlIdentifier.Require(schema, nameof(TEntity)) + "." + tableName;
        var column = SqlIdentifier.Require(
            entityType.FindProperty(nameof(ILegacyIdentified.LegacyId))!
                .GetColumnName(StoreObjectIdentifier.Table(tableName, schema))!,
            nameof(ILegacyIdentified.LegacyId));

        var deletedAt = SqlIdentifier.Require(
            entityType.FindProperty(nameof(ISoftDeletable.DeletedAt))!
                .GetColumnName(StoreObjectIdentifier.Table(tableName, schema))!,
            nameof(ISoftDeletable.DeletedAt));

        var sql = "SELECT * FROM " + table + " WHERE " + column + " IS NOT NULL AND " + deletedAt
            + (deleted ? " IS NOT NULL" : " IS NULL") + " AND "
            + "substr(encode(sha256(convert_to(" + column + ", 'UTF8')), 'hex'), 1, 24) = {0}";

        return ctx.Set<TEntity>().FromSqlRaw(sql, objectId);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetTombstonesAsync" />
    public async Task<IReadOnlyList<StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var table = ctx.Model.FindEntityType(typeof(TEntity))!.GetTableName()!;

        Task<List<StoredTombstone>> Read(IQueryable<TEntity> rows) => rows
            .IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt != null)
            .Select(e => new StoredTombstone(
                table, e.Id, e.CorrelationId, EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty)))
            .ToListAsync(ct);

        var all = ctx.Set<TEntity>();
        var forms = LegacyKeyCase.LookupForms<TEntity>(id);
        if (Guid.TryParse(id, out var guid))
            return await Read(all.Where(OrSyncIdentifier(e => e.Id == guid || (e.LegacyId != null && forms.Contains(e.LegacyId)), id)));

        if (!MongoObjectId.TryGetGuidPrefixRange(id, out var low, out var high))
            return await Read(all.Where(OrSyncIdentifier(e => e.LegacyId != null && forms.Contains(e.LegacyId), id)));

        var found = await Read(all.Where(OrSyncIdentifier(
            LegacyWireIdLookups.AnyOf([e => e.LegacyId == id || (e.Id >= low && e.Id <= high), .. UuidPrefixRanges(id)]), id)));
        return [.. found.Concat(await Read(await WhereLegacyIdHashesToAsync(ctx, id, deleted: true, ct))).DistinctBy(t => t.Id)];
    }

    private static readonly bool IsSyncKeyed = typeof(ISyncDedupable).IsAssignableFrom(typeof(TEntity));

    /// <summary>
    /// <paramref name="byKey"/> or, on a table keyed on <see cref="ISyncDedupable.SyncIdentifier"/>, a
    /// row that holds <paramref name="id"/> as its sync identifier, whatever its source: a client
    /// re-sends a record by the sync identifier it uploaded it with.
    /// </summary>
    private static Expression<Func<TEntity, bool>> OrSyncIdentifier(Expression<Func<TEntity, bool>> byKey, string id)
    {
        if (!IsSyncKeyed)
            return byKey;

        return LegacyWireIdLookups.AnyOf([byKey, e => EF.Property<string?>(e, nameof(ISyncDedupable.SyncIdentifier)) == id]);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{T}.GetCorrelationIdsByLegacyIdAsync" />
    /// <remarks>
    /// Reads with the history clamp lifted, as the legacy-id match of the write it precedes does, so a
    /// re-send of a group the clamp hides writes its new parts under the group's id.
    /// </remarks>
    public async Task<IEnumerable<LegacyCorrelation>> GetCorrelationIdsByLegacyIdAsync(
        IEnumerable<string> legacyIds, CancellationToken ct = default)
    {
        var ids = LegacyKeyCase.LookupForms<TEntity>(legacyIds);
        if (ids.Length == 0) return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.Set<TEntity>()
                .AsNoTracking()
                .Where(e => e.LegacyId != null && ids.Contains(e.LegacyId)
                    && e.CorrelationId != null && e.CorrelationId != Guid.Empty)
                .Select(e => new { e.LegacyId, e.CorrelationId })
                .ToListAsync(token),
            ct);
        return rows.Select(r => new LegacyCorrelation(r.LegacyId!, r.CorrelationId!.Value)).ToList();
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetHeldLegacyIdsAsync" />
    /// <remarks>Reads with the history clamp lifted, as <see cref="BlockingLegacyIdsAsync"/> does.</remarks>
    public async Task<HeldLegacyIds> GetHeldLegacyIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
            return HeldLegacyIds.None;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var ids = legacyIds.ToHashSet(StringComparer.Ordinal);
        var blocks = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.GetBlockingLegacyIdsAsync<TEntity>(ids, token), ct);
        return blocks.ToHeldLegacyIds();
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetDeletedLegacyIdsAsync" />
    public async Task<IReadOnlySet<string>> GetDeletedLegacyIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
            return RecreationBlocks<string>.None.Held;

        var ids = LegacyKeyCase.LookupForms<TEntity>(legacyIds);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var deleted = await ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt != null && e.LegacyId != null && ids.Contains(e.LegacyId))
            .Select(e => e.LegacyId!)
            .Distinct()
            .ToListAsync(ct);
        deleted.AddRange(await ctx.HeldKeysAsync<TEntity>(RecreationBlockKind.LegacyId, ids, ct));
        return deleted.ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.StoreDeletedAsync" />
    public async Task StoreDeletedAsync(IReadOnlyCollection<TModel> records, CancellationToken ct = default)
    {
        if (records.Count == 0)
            return;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var deletedAt = DateTime.UtcNow;
        foreach (var record in records)
        {
            var row = ToEntity(record);
            row.DeletedAt = deletedAt;
            ctx.Set<TEntity>().Add(row);
        }

        await ctx.SaveChangesAsync(ct);
        await ReportWrittenAsync();
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetLegacyIdsWriteBackMaySendAsync" />
    public async Task<IEnumerable<WriteBackSendable>> GetLegacyIdsWriteBackMaySendAsync(
        IReadOnlyCollection<string> legacyIds, string skippedSource, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0 || !IsWriteBackTracked)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var ids = LegacyKeyCase.LookupForms<TEntity>(legacyIds);
        var held = ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => e.LegacyId != null && ids.Contains(e.LegacyId))
            .WhereBlocksRecreation();
        var rows = await (IsWriteBackSent
                ? held.Select(e => new LegacyWireIdLookups.WriteBackCandidate(
                    e.LegacyId!, e.Id, e.DataSource, e.DeletedAt, EF.Property<bool>(e, nameof(IWriteBackTracked.WrittenLive)),
                    EF.Property<string?>(e, nameof(IWriteBackSent.WriteBackSentFingerprint)), e.Timestamp))
                : held.Select(e => new LegacyWireIdLookups.WriteBackCandidate(
                    e.LegacyId!, e.Id, e.DataSource, e.DeletedAt, EF.Property<bool>(e, nameof(IWriteBackTracked.WrittenLive)), null, e.Timestamp)))
            .ToListAsync(ct);

        return
        [
            .. LegacyWireIdLookups.WriteBackMaySend(rows, skippedSource).Select(r => r.Sendable),
            .. LegacyWireIdLookups.Swept(IsWriteBackSent ? await SweptAsync() : [], rows),
        ];

        Task<List<LegacyWireIdLookups.WriteBackCandidate>> SweptAsync() => ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => e.DeletedAt != null && e.LegacyId != null && ids.Contains(e.LegacyId) && e.DataSource != skippedSource
                && !EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty)
                && EF.Property<string?>(e, nameof(IWriteBackSent.WriteBackSentFingerprint)) != null)
            .Select(e => new LegacyWireIdLookups.WriteBackCandidate(
                e.LegacyId!, e.Id, e.DataSource, e.DeletedAt, EF.Property<bool>(e, nameof(IWriteBackTracked.WrittenLive)),
                EF.Property<string?>(e, nameof(IWriteBackSent.WriteBackSentFingerprint)), e.Timestamp))
            .ToListAsync(ct);
    }

    private static readonly bool IsWriteBackTracked = typeof(IWriteBackTracked).IsAssignableFrom(typeof(TEntity));

    private static readonly bool IsWriteBackSent = typeof(IWriteBackSent).IsAssignableFrom(typeof(TEntity));

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.FindUnkeyedOwnIdsAsync" />
    public async Task<IEnumerable<UnkeyedOwnId>> FindUnkeyedOwnIdsAsync(
        IReadOnlyCollection<string> ids, string skippedSource, CancellationToken ct = default)
    {
        var ranges = LegacyWireIdLookups.OwnIdRanges(ids);
        if (ranges.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var claims = new Dictionary<string, TEntity>(StringComparer.Ordinal);
        foreach (var chunk in ranges.Chunk(LegacyWireIdLookups.OwnIdRangesPerQuery))
        {
            foreach (var row in await UnkeyedRows(ctx).Where(LegacyWireIdLookups.IdInAnyRange<TEntity>(chunk)).OrderBy(e => e.Id).ToListAsync(ct))
                foreach (var name in LegacyWireIdLookups.NamesOf(row.Id, chunk))
                    claims.TryAdd(name, row);
        }

        if (claims.Count == 0)
            return [];

        var names = claims.Keys.ToList();
        var heldLive = (await ctx.Set<TEntity>().AsNoTracking()
                .Where(e => e.LegacyId != null && names.Contains(e.LegacyId))
                .Select(e => e.LegacyId!)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        return claims
            .Where(c => c.Value.DeletedAt is not null || !heldLive.Contains(c.Key))
            .Select(c => new UnkeyedOwnId(
                c.Key,
                LegacyWireIdLookups.MaySend(
                    (c.Value as IWriteBackSent)?.WriteBackSentFingerprint,
                    c.Value is IWriteBackTracked { WrittenLive: true }, c.Value.DataSource, skippedSource),
                c.Value.DataSource,
                (c.Value as IWriteBackSent)?.WriteBackSentFingerprint,
                c.Value.DeletedAt is null,
                new StoredAt(c.Value.Id, c.Value.Timestamp)))
            .ToList();
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.ResolveKeyedOwnIdsAsync" />
    public async Task<IEnumerable<WireLegacyId>> ResolveKeyedOwnIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await LegacyWireIdLookups.ResolveKeyedOwnIdsAsync(ctx.Set<TEntity>().IncludingDeleted().AsNoTracking(), ids, ct);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.GetByGuidRangeAsync" />
    /// <remarks>The therapy settings table reads many ranges in one query: <see cref="TherapySettingsRepository.GetByGuidRangesAsync"/>.</remarks>
    public async Task<TModel?> GetByGuidRangeAsync(Guid low, Guid high, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await ctx.Set<TEntity>()
            .Where(e => e.Id >= low && e.Id <= high)
            .OrderBy(e => e.Id)
            .FirstOrDefaultAsync(ct);
        return entity is null ? null : ToDomain(entity);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.AdoptOwnIdsAsync" />
    public async Task<IEnumerable<TModel>> AdoptOwnIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        var ranges = LegacyWireIdLookups.OwnIdRanges(ids);
        if (ranges.Count == 0)
            return [];

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var claims = new List<(TEntity Row, string LegacyId)>();
        foreach (var chunk in ranges.Chunk(LegacyWireIdLookups.OwnIdRangesPerQuery))
        {
            foreach (var row in await UnkeyedRows(ctx).Where(LegacyWireIdLookups.IdInAnyRange<TEntity>(chunk)).ToListAsync(ct))
                claims.Add((row, LegacyWireIdLookups.NamesOf(row.Id, chunk).First()));
        }

        return (await AdoptAsync(ctx, claims, ct)).Select(ToDomain).ToList();
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.AdoptLegacyIdsByCorrelationAsync" />
    public async Task<int> AdoptLegacyIdsByCorrelationAsync(
        IReadOnlyDictionary<Guid, string> legacyIdByCorrelation, CancellationToken ct = default)
    {
        if (legacyIdByCorrelation.Count == 0)
            return 0;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        var correlationIds = legacyIdByCorrelation.Keys.ToList();
        var rows = await UnkeyedRows(ctx)
            .Where(e => e.CorrelationId != null && correlationIds.Contains(e.CorrelationId.Value))
            .ToListAsync(ct);

        var claims = rows.Select(row => (row, legacyIdByCorrelation[row.CorrelationId!.Value])).ToList();
        return (await AdoptAsync(ctx, claims, ct)).Count;
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.ResolveUuidLegacyIdsAsync" />
    public async Task<IEnumerable<WireLegacyId>> ResolveUuidLegacyIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await LegacyWireIdLookups.ResolveUuidLegacyIdsAsync(ctx.Set<TEntity>().IncludingDeleted().AsNoTracking(), ids, ct);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.ResolveHashedLegacyIdsAsync" />
    public async Task<IEnumerable<WireLegacyId>> ResolveHashedLegacyIdsAsync(
        IReadOnlyCollection<string> ids, DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = ctx.Set<TEntity>().IncludingDeleted().AsNoTracking();
        Expression<Func<TEntity, bool>> inWindow = e => e.Timestamp >= from && e.Timestamp <= to;
        return typeof(IWireHashedKey).IsAssignableFrom(typeof(TEntity))
            ? await LegacyWireIdLookups.ResolveHashedLegacyIdsAsync(rows, inWindow, ids, ct)
            : await LegacyWireIdLookups.HashLegacyIdsAsync(rows.Where(inWindow), ids, ct);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.ResolvePreBolusCarbsLegacyIdsAsync" />
    public virtual Task<IEnumerable<WireLegacyId>> ResolvePreBolusCarbsLegacyIdsAsync(
        IReadOnlyCollection<string> ids, DateTime from, DateTime to, CancellationToken ct = default) =>
        throw new NotSupportedException($"{typeof(TEntity).Name} holds no carbs of a meal.");

    private static IQueryable<TEntity> UnkeyedRows(NocturneDbContext ctx) =>
        ctx.Set<TEntity>()
            .IncludingDeleted()
            .AsNoTracking()
            .Where(e => e.LegacyId == null);

    /// <summary>
    /// Writes each claimed legacy id onto its row, outside audit and broadcast: the id is the one the
    /// record is already known by on the wire, so what it serves does not change. The unique
    /// legacy-id index counts live rows only, so a live row takes an id only while no live row holds
    /// it, which also lets only one of two live claimants of the same id take it; any number of
    /// deleted rows may share one.
    /// </summary>
    private static async Task<List<TEntity>> AdoptAsync(
        NocturneDbContext ctx, List<(TEntity Row, string LegacyId)> claims, CancellationToken ct)
    {
        var adopted = new List<TEntity>();
        foreach (var (row, claimed) in claims)
        {
            var id = row.Id;
            var legacyId = LegacyKeyCase.Stored<TEntity>(claimed)!;
            var forms = LegacyKeyCase.LookupForms<TEntity>(legacyId);
            var target = ctx.Set<TEntity>()
                .IncludingDeleted()
                .Where(e => e.Id == id && e.LegacyId == null);
            if (row.DeletedAt is null)
                target = target.Where(_ => !ctx.Set<TEntity>().Any(held => held.LegacyId != null && forms.Contains(held.LegacyId)));

            if (await target.RekeyAsync(legacyId, ct) == 0)
                continue;

            row.LegacyId = legacyId;
            adopted.Add(row);
        }

        return adopted;
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.CreateAsync" />
    /// <remarks>Virtual: <see cref="SyncUpsertRepositoryBase{TModel,TEntity}"/> overrides it to upsert in place.</remarks>
    public virtual async Task<TModel> CreateAsync(TModel model, WriteOrigin origin, CancellationToken ct = default)
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        using var untold = UntoldGroups.Watch(origin);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await InsertAsync(ctx, ToEntity(model), origin, ct);
    }

    /// <summary>
    /// The insert tail both single-create paths share: the LegacyId guard
    /// <see cref="BulkCreateAsync"/> applies to its insert set, the insert itself, dedup linking,
    /// and the create broadcast. An unlinked row is invisible to every later match, so another
    /// source's copy of it is never recognised as a duplicate. Legacy treatment creates arrive here
    /// one record at a time.
    /// </summary>
    /// <exception cref="RecreationBlockedException">
    /// The LegacyId is held by a stored row, per
    /// <see cref="SoftDeleteDedupExtensions.GetBlockingLegacyIdsAsync{TEntity}(NocturneDbContext, IEnumerable{TEntity}, CancellationToken)"/>.
    /// </exception>
    protected async Task<TModel> InsertAsync(
        NocturneDbContext ctx, TEntity entity, WriteOrigin origin, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(entity.LegacyId)
            && (await BlockingLegacyIdsAsync(ctx, [entity], ct)).Held.Count > 0)
        {
            throw new RecreationBlockedException(typeof(TModel).Name, RecreationBlockedException.LegacyIdIdentity(entity.LegacyId));
        }

        SettleDeviceLinks(entity);
        ctx.Set<TEntity>().Add(entity);
        var flips = new StreamFlips();
        await SaveWriteAsync(ctx, entity, null, flips, ct);
        var moves = await DedupCommittedAsync([entity], [], [], ct);
        var created = ToDomain(entity);
        await RaiseBroadcastAsync([created], [], [], origin, ct, hidden: moves.Hidden, joined: moves.Joined, outranked: moves.Hidden);
        if (origin != WriteOrigin.Live && moves.Hidden.Count > 0)
            await OnOutrankedAsync(moves.Hidden, ct);
        await AnnounceShownAsync(moves, [], flips.Demoted, origin, ct);
        await AnnouncePromotedAsync(flips.Promoted, [entity.Id], origin, ct);
        return created;
    }

    /// <summary>
    /// Does for the stored row <paramref name="id"/> what <see cref="InsertAsync"/> does after its save, and the
    /// request that inserted the row may not have reached: the duplicate link, the announcement and the live reaction.
    /// Each leaves alone what is already done. A <paramref name="changed"/> row first takes back what it caused as
    /// <paramref name="before"/>, such as the tracker run of another event type.
    /// </summary>
    protected async Task<TModel> CompleteCreateAsync(
        Guid id, TModel before, bool changed, WriteOrigin origin, CancellationToken ct)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var row = await ctx.Set<TEntity>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == id, ct)
            ?? throw new RecreationBlockedException(typeof(TModel).Name, RecreationBlockedException.RecordIdIdentity(id));
        var moves = await DedupCommittedAsync([row], [], [], ct);
        var stored = ToDomain(row);
        await RaiseBroadcastAsync([], [stored], [], origin, ct, hidden: [.. moves.Hidden, .. HiddenCopies([row])], joined: moves.Joined,
            outranked: moves.Hidden);
        await AnnounceShownAsync(moves, [row], [], origin, ct);
        if (origin == WriteOrigin.Live)
        {
            if (changed)
                await OnLiveDeletedAsync([before], ct);
            await OnLivePromotedAsync([stored], ct);
        }
        return stored;
    }

    /// <summary>
    /// <see cref="SoftDeleteDedupExtensions.GetBlockingLegacyIdsAsync{TEntity}(NocturneDbContext, IEnumerable{TEntity}, CancellationToken)"/>
    /// with the history clamp lifted. The unique legacy-id index spans the tenant, so a row the clamp hides
    /// holds its id against an insert as any other row does, and the insert would fail with 23505.
    /// </summary>
    protected static Task<RecreationBlocks<string>> BlockingLegacyIdsAsync(
        NocturneDbContext ctx, IEnumerable<TEntity> incoming, CancellationToken ct) =>
        ctx.WriteWithHistoryClampLiftedAsync(token => ctx.GetBlockingLegacyIdsAsync(incoming, token), ct);

    /// <summary>
    /// The rows of <paramref name="matched"/> the history clamp hides from the writer. A write matches its
    /// stored row with the clamp lifted, since the unique index on the key spans the tenant, and a row in
    /// this set is answered with <see cref="AsSent"/>.
    /// </summary>
    protected static async Task<HashSet<TEntity>> HiddenAsync(
        NocturneDbContext ctx, IReadOnlyCollection<TEntity> matched, CancellationToken ct)
    {
        if (!ctx.HistoryClamped || matched.Count == 0)
            return [];

        var ids = matched.Select(e => e.Id).ToList();
        var shown = (await ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
                .Where(e => ids.Contains(e.Id))
                .Select(e => e.Id)
                .ToListAsync(ct))
            .ToHashSet();
        return matched.Where(e => !shown.Contains(e.Id)).ToHashSet();
    }

    /// <summary>The value of the column the history clamp reads for <paramref name="row"/>, null for a span still running.</summary>
    protected virtual DateTime? RecencyOf(TEntity row) => row.Timestamp;

    /// <summary>
    /// Refuses the write mapped onto <paramref name="written"/>, a row of <see cref="HiddenAsync"/>, when it moves the
    /// row into the window (<see cref="HistoryClampRefusalException"/>).
    /// </summary>
    protected void RefuseMoveIntoWindow(NocturneDbContext ctx, TEntity written) =>
        HistoryClampRefusalException.ThrowIfRefused(ctx, RecencyOf(written));

    /// <inheritdoc cref="IBulkUpsertRepository{TRecord}.FindRefusedMovesAsync" />
    public async Task<IEnumerable<TModel>> FindRefusedMovesAsync(
        IReadOnlyCollection<TModel> records, IReadOnlyList<ReplacedRecords> replaced, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        if (!ctx.HistoryClamped)
            return [];

        var shown = records.Select(r => (Record: r, Sent: ToEntity(r))).Where(r => HistoryClampRefusalException.Refuses(ctx, RecencyOf(r.Sent))).ToList();
        if (shown.Count == 0)
            return [];

        var matches = await ctx.WriteWithHistoryClampLiftedAsync(token => UpsertTargetsAsync(ctx, shown, token), ct);
        var hidden = await HiddenAsync(ctx, [.. matches.Select(m => m.Stored).Distinct()], ct);
        var leaving = LegacyKeyCase.LookupForms<TEntity>(replaced.SelectMany(r => r.LegacyIds)).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. matches
                .Where(m => hidden.Contains(m.Stored) && !(m.Stored.LegacyId is { } id && leaving.Contains(id)))
                .Select(m => m.Record).Distinct(),
        ];
    }

    /// <summary>The live rows an upsert of <paramref name="records"/> would write over, each with its record.</summary>
    protected virtual async Task<List<(TModel Record, TEntity Stored)>> UpsertTargetsAsync(
        NocturneDbContext ctx, IReadOnlyList<(TModel Record, TEntity Sent)> records, CancellationToken ct)
    {
        var keyed = records.Where(r => !string.IsNullOrEmpty(r.Record.LegacyId)).ToList();
        if (keyed.Count == 0)
            return [];

        var legacyIds = LegacyKeyCase.LookupForms<TEntity>(keyed.Select(r => r.Record.LegacyId!));
        var stored = (await ctx.Set<TEntity>().AsNoTracking()
                .Where(e => e.LegacyId != null && legacyIds.Contains(e.LegacyId))
                .ToListAsync(ct))
            .ToLookup(e => e.LegacyId!, StringComparer.Ordinal);
        return
        [
            .. keyed
                .Where(r => stored.Contains(r.Record.LegacyId!) && UpdatesStored(stored[r.Record.LegacyId!].First(), r.Record))
                .Select(r => (r.Record, stored[r.Record.LegacyId!].First())),
        ];
    }

    /// <summary>
    /// The answer, and the record broadcast, for a stored row of <see cref="HiddenAsync"/> that a write
    /// updated: the record as the writer sent it, under the id of the row it reached. That id is the
    /// write's own result, and as a v7 id it dates the row. Every other field of the row (its legacy id,
    /// its correlation id, the links a sync upsert keeps) is not the writer's to read.
    /// </summary>
    protected TModel AsSent(TEntity sent, TEntity written)
    {
        sent.Id = written.Id;
        SettleDeviceLinks(sent);
        return ToDomain(sent);
    }

    /// <summary>
    /// Puts <paramref name="stored"/> back as the correlation id of a row that a write updated, for a row of
    /// <see cref="HiddenAsync"/> or a write that carried none, and records the one the write carried in <see cref="KeptCorrelationIds"/>, even when the
    /// two are equal, so the first row of a group to record keeps its id for the rest. The writer's id can
    /// differ from the row's: a sync key match, or a group whose stored rows hold different ids
    /// (<see cref="KeptCorrelationIds"/>), and writing it would move the row out of its group.
    /// </summary>
    protected static void KeepCorrelationId(TEntity written, Guid? stored)
    {
        if (stored is not { } kept)
            return;
        if (written.CorrelationId is { } sent)
            KeptCorrelationIds.Record(sent, kept);
        written.CorrelationId = kept;
    }

    private TModel Answered(UpsertSplit split, TEntity written) =>
        split.SentForHidden.TryGetValue(written, out var sent) ? AsSent(sent, written) : ToDomain(written);

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.UpdateAsync" />
    /// <remarks>
    /// Broadcasts only when the update is materially changed (same <see cref="HasMaterialChange"/>
    /// predicate <see cref="BulkCreateAsync"/> applies to its upsert split), captured before
    /// <see cref="Microsoft.EntityFrameworkCore.DbContext.SaveChangesAsync(CancellationToken)"/>
    /// clears the change tracker's modified flags. This is the single-record twin of the bulk path's
    /// gate: decomposers idempotently re-upsert by LegacyId on every re-poll of a connector's catch-up
    /// overlap window, and without this gate a byte-identical re-send broadcasts as if it were a real
    /// change.
    /// </remarks>
    public Task<TModel> UpdateAsync(Guid id, TModel model, WriteOrigin origin, CancellationToken ct = default) =>
        AgainAfterAnEditAsync(() => UpdateStoredAsync(id, model, origin, ct));

    private async Task<TModel> UpdateStoredAsync(Guid id, TModel model, WriteOrigin origin, CancellationToken ct)
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await AnnounceAsync(await UpdateRowAsync(ctx, id, model, ct), origin, ct);
    }

    /// <summary>A row <see cref="UpdateRowAsync"/> saved, for <see cref="AnnounceAsync(RowUpdate, WriteOrigin, CancellationToken)"/> to announce once it is committed.</summary>
    private sealed record RowUpdate(TEntity Entity, TModel Before, bool MateriallyChanged, IReadOnlyCollection<Guid> Promoted);

    private async Task<RowUpdate> UpdateRowAsync(NocturneDbContext ctx, Guid id, TModel model, CancellationToken ct)
    {
        var entity = await ctx.Set<TEntity>().FindAsync([id], ct)
            ?? throw new KeyNotFoundException($"{typeof(TModel).Name} {id} not found");
        var before = ToDomain(entity);
        // A null patient device clears that link here, and no writer has a way to say the same of the other.
        var stored = DeviceLinks.Of(entity) with { PatientDeviceId = null };
        WriteOnto(entity, () => entity.EditKeepingSyncKey(() => ApplyUpdate(entity, model)));
        SettleDeviceLinks(entity, stored);
        ctx.CutToStored(ctx.Entry(entity));
        var materiallyChanged = HasMaterialChange(ctx, entity);
        var flips = new StreamFlips();
        await SaveUpdateAsync(ctx, entity, before.Timestamp, flips, ct);
        return new RowUpdate(entity, before, materiallyChanged, flips.Promoted);
    }

    private async Task<TModel> AnnounceAsync(RowUpdate written, WriteOrigin origin, CancellationToken ct)
    {
        var updated = ToDomain(written.Entity);
        await AnnouncingCommittedAsync(
            new BulkWrite<TModel>([updated], 0)
            {
                Updated = written.MateriallyChanged ? [updated] : [],
                Unchanged = written.MateriallyChanged ? [] : [updated],
            },
            async () =>
            {
                if (written.MateriallyChanged)
                    await RaiseBroadcastAsync(
                        [], [updated], [], origin, ct, vacated: [written.Before], hidden: HiddenCopies([written.Entity]));
                else
                    await ReportWrittenAsync();
                await AnnouncePromotedAsync(written.Promoted, written.MateriallyChanged ? [updated.Id] : [], origin, ct);
            });
        return updated;
    }

    /// <summary>
    /// Runs <paramref name="announce"/>, what follows the commit of <paramref name="committed"/>, and answers with that.
    /// An exception carries it (<see cref="CommittedWrite"/>).
    /// </summary>
    protected static async Task<BulkWrite<TModel>> AnnouncingCommittedAsync(BulkWrite<TModel> committed, Func<Task> announce)
    {
        try
        {
            await announce();
        }
        catch (Exception ex)
        {
            CommittedWrite.Attach(ex, committed);
            throw;
        }

        return committed;
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{T}.BulkUpsertByLegacyIdAsync" />
    /// <remarks>
    /// The batch twin of <see cref="GetByLegacyIdAsync"/> followed by <see cref="CreateAsync"/> or
    /// <see cref="UpdateAsync"/> per record, with the same soft-delete visibility (the stored-row query
    /// runs under the context's filters), the same recreation guard, and the same
    /// <see cref="HasMaterialChange"/> gate on the update broadcast. A matched row is sorted by
    /// <see cref="UpsertSplit.Classify"/>. Change detection runs once over the batch and stays off
    /// through the save, the contract
    /// <see cref="NocturneDbContext.SaveChangesAsync(CancellationToken)"/> honours for a caller that
    /// has already detected. Inserted rows are linked into their duplicate groups as
    /// <see cref="BulkCreateAsync"/>'s are, so the dedup participants keyed by legacy id alone link
    /// their canonical groups on this path too.
    /// </remarks>
    public virtual async Task<LegacyUpsertBatch<TModel>> BulkUpsertByLegacyIdAsync(
        IReadOnlyList<TModel> records,
        WriteOrigin origin,
        bool preserveStoredCorrelationId = false,
        CancellationToken ct = default)
    {
        var byLegacyId = new Dictionary<string, TModel>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (!string.IsNullOrEmpty(record.LegacyId))
                byLegacyId[record.LegacyId] = record;
        }

        var outcomes = new Dictionary<string, LegacyUpsert<TModel>>(StringComparer.Ordinal);
        if (byLegacyId.Count == 0)
            return new LegacyUpsertBatch<TModel>(outcomes, 0);

        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        await using var ctx = await ContextFactory.CreateAsync(ct);

        var legacyIds = LegacyKeyCase.LookupForms<TEntity>(byLegacyId.Keys);
        var stored = await ctx.Set<TEntity>()
            .Where(e => e.LegacyId != null && legacyIds.Contains(e.LegacyId))
            .ToListAsync(ct);
        var storedByLegacyId = new Dictionary<string, TEntity>(StringComparer.Ordinal);
        foreach (var entity in stored)
            storedByLegacyId.TryAdd(entity.LegacyId!, entity);

        var inserted = new List<(string LegacyId, TEntity Entity)>();
        var matched = new List<(string LegacyId, TEntity Entity, TModel Before)>();
        foreach (var (legacyId, model) in byLegacyId)
        {
            if (storedByLegacyId.TryGetValue(legacyId, out var entity))
            {
                if (preserveStoredCorrelationId
                    && entity.CorrelationId is { } storedCorrelationId
                    && storedCorrelationId != Guid.Empty)
                {
                    model.CorrelationId = storedCorrelationId;
                }

                model.Id = entity.Id;
                var before = ToDomain(entity);
                WriteOnto(entity, () => entity.UpsertKeepingSyncKey(() => ApplyUpdate(entity, model)));
                matched.Add((legacyId, entity, before));
            }
            else
            {
                inserted.Add((legacyId, ToEntity(model)));
            }
        }

        var skippedDeleted = 0;
        if (inserted.Count > 0)
        {
            var blocked = await ctx.GetBlockingLegacyIdsAsync(inserted.Select(i => i.Entity), ct);
            skippedDeleted = inserted.Count(i => blocked.DeletedByUser.Contains(i.LegacyId));
            inserted.RemoveAll(i => blocked.Held.Contains(i.LegacyId));
            ctx.Set<TEntity>().AddRange(inserted.Select(i => i.Entity));
        }

        var split = UpsertSplit.Empty([]);
        var autoDetect = ctx.ChangeTracker.AutoDetectChangesEnabled;
        ctx.ChangeTracker.DetectChanges();
        ctx.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var (_, entity, before) in matched)
                split.Classify(ctx, entity, before);
            if (inserted.Count > 0 || split.UpdatedInPlace.Count > 0)
                await ctx.WriteWithHistoryClampLiftedAsync(ctx.SaveChangesAsync, ct);
        }
        finally
        {
            ctx.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
        }

        var unchanged = split.Unchanged.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var (legacyId, entity) in inserted)
            outcomes[legacyId] = new LegacyUpsert<TModel>(ToDomain(entity), UpsertOutcome.Created);
        foreach (var (legacyId, entity, _) in matched)
            outcomes[legacyId] = new LegacyUpsert<TModel>(
                ToDomain(entity), unchanged.Contains(entity) ? UpsertOutcome.Unchanged : UpsertOutcome.Updated);

        if (inserted.Count > 0 || split.UpdatedInPlace.Count > 0)
        {
            var moves = await DedupCommittedAsync(inserted.Select(i => i.Entity).ToList(), split.MateriallyChanged, [], ct);
            await RaiseBroadcastAsync(
                inserted.Select(i => outcomes[i.LegacyId].Record).ToList(),
                split.MateriallyChanged.Select(ToDomain).ToList(),
                [],
                origin, ct,
                vacated: split.Vacated,
                hidden: moves.HiddenWith(HiddenCopies(split.MateriallyChanged)),
                joined: moves.Joined,
                outranked: moves.Hidden);
            await AnnounceShownAsync(moves, split.MateriallyChanged, [], origin, ct);
        }

        Logger.LogSkippedDeleted(typeof(TModel).Name, skippedDeleted);
        Logger.LogUnchanged(typeof(TModel).Name, split.Unchanged.Count);
        return new LegacyUpsertBatch<TModel>(outcomes, skippedDeleted);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.DeleteAsync" />
    /// <remarks>
    /// Deletes every copy in the record's duplicate group, unless <see cref="UserDeletesOfAsync"/> keeps
    /// them.
    /// </remarks>
    public async Task DeleteAsync(Guid id, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entity = await ctx.Set<TEntity>().FindAsync([id], ct)
            ?? throw new KeyNotFoundException($"{typeof(TModel).Name} {id} not found");
        var row = ctx.Set<TEntity>().Where(e => e.Id == id);
        if (await UserDeletesOfAsync(ctx, row, ct) is [(_, DuplicateDelete.PromoteSurvivor)])
        {
            ctx.Entry(entity).State = EntityState.Detached;
            await AuditedSoftDeleteAndBroadcastAsync(ctx, row, $"id={id}", DuplicateDelete.PromoteSurvivor, origin, ct);
            return;
        }

        var (_, copies, _, streamPromoted) = await DuplicateGroupPrimaries.SoftDeleteAsync(ctx, entity, DuplicateGroupPrimaries.RecordTypeOf<TEntity>(), ct);
        await RaiseBroadcastAsync(
            [], [], [ToDomain(entity), .. copies.Select(ToDomain)], origin, ct, deletedCopies: HiddenCopies([entity, .. copies]));
        await AnnouncePromotedAsync(streamPromoted, [], origin, ct);
    }

    /// <summary>
    /// The deletes that together are a person's delete of <paramref name="rows"/>, by what each does to the other
    /// copies in its rows' duplicate groups: by default one, and every copy goes with it
    /// (<see cref="DuplicateDelete.EveryCopy"/>).
    /// </summary>
    protected virtual Task<IReadOnlyList<(IQueryable<TEntity> Rows, DuplicateDelete Duplicates)>> UserDeletesOfAsync(
        NocturneDbContext ctx, IQueryable<TEntity> rows, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(IQueryable<TEntity>, DuplicateDelete)>>([(rows, DuplicateDelete.EveryCopy)]);

    /// <summary>A person's delete of <paramref name="rows"/> (<see cref="UserDeletesOfAsync"/>), broadcast.</summary>
    /// <returns>The number of rows soft-deleted.</returns>
    protected async Task<int> UserDeleteAndBroadcastAsync(
        NocturneDbContext ctx, IQueryable<TEntity> rows, string scope, WriteOrigin origin, CancellationToken ct)
    {
        var deleted = 0;
        foreach (var (part, duplicates) in await UserDeletesOfAsync(ctx, rows, ct))
            deleted += await AuditedSoftDeleteAndBroadcastAsync(ctx, part, scope, duplicates, origin, ct);
        return deleted;
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.RestoreAsync" />
    /// <remarks>
    /// Restores the copies in the record's duplicate group deleted with it, so the group reads as
    /// before the delete (<see cref="SoftDeleteRestoreExtensions.RestoreDeletedGroupAsync{TEntity}(NocturneDbContext, Guid, string, CancellationToken)"/>).
    /// </remarks>
    public async Task<TModel> RestoreAsync(Guid id, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var restore = await ctx.RestoreDeletedGroupAsync<TEntity>(id, typeof(TModel).Name, ct);
        await BroadcastRestoreAsync(ctx, restore, origin, ct);
        return ToDomain(restore.Restored[0]);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.BulkRestoreAsync" />
    /// <remarks>Restores each record's group as <see cref="RestoreAsync"/> does.</remarks>
    public async Task<BulkRestoreResult<TModel>> BulkRestoreAsync(IEnumerable<Guid> ids, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var restore = await ctx.RestoreDeletedGroupAsync<TEntity>(ids, typeof(TModel).Name, ct);
        await BroadcastRestoreAsync(ctx, restore, origin, ct);
        return new BulkRestoreResult<TModel>
        {
            Restored = restore.Restored.Select(ToDomain).ToList(),
            Conflicts = restore.Conflicts,
            Hidden = restore.Hidden,
        };
    }

    /// <summary>
    /// Broadcasts what a restore brought back into normal reads: a restored row that normal reads
    /// show is re-added as a create, and a live copy promoted to its group's primary, or a primary whose
    /// group the restore re-identified, as an update. A restored copy that is not its group's primary
    /// stays hidden, so it is not announced, and the live primary a restored row replaced goes out as hidden.
    /// </summary>
    private async Task BroadcastRestoreAsync(
        NocturneDbContext ctx, GroupRestore<TEntity> restore, WriteOrigin origin, CancellationToken ct)
    {
        var restored = restore.Restored.Concat(restore.Copies).ToList();
        Guid[] changed = [.. restore.Promoted, .. restore.Reidentified];
        Guid[] candidates = [.. restored.Select(e => e.Id), .. changed];
        var visible = (await ctx.Set<TEntity>().AsNoTracking().ExcludeDuplicatesWhereFlagged()
                .Where(e => candidates.Contains(e.Id))
                .Select(e => e.Id)
                .ToListAsync(ct))
            .ToHashSet();

        var created = restored.Where(e => visible.Contains(e.Id)).ToList();
        var createdIds = created.Select(e => e.Id).ToHashSet();
        var updated = await LoadAsync(
            ctx, changed.Where(id => visible.Contains(id) && !createdIds.Contains(id)).ToList(), ct);
        await RaiseBroadcastAsync(created.Select(ToDomain).ToList(), updated, [], origin, ct, reannounced: true, hidden: restore.Demoted,
            outranked: restore.Demoted);

        await AnnouncePromotedAsync(restore.StreamPromoted, candidates, origin, ct);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.GetDeletedAsync" />
    public async Task<IEnumerable<TModel>> GetDeletedAsync(int limit, int offset, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return (await ctx.GetDeletedAsync<TEntity>(limit, offset, ct)).Select(ToDomain);
    }

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.CountDeletedAsync" />
    public async Task<int> CountDeletedAsync(CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.CountDeletedAsync<TEntity>(ct);
    }

    /// <summary>The live records of <paramref name="ids"/>.</summary>
    protected async Task<IReadOnlyList<TModel>> LoadAsync(
        NocturneDbContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct,
        Func<IQueryable<TEntity>, IQueryable<TEntity>>? narrow = null) =>
        ids.Count == 0
            ? []
            : (await (narrow ?? (rows => rows))(ctx.Set<TEntity>().AsNoTracking().Where(e => ids.Contains(e.Id))).ToListAsync(ct))
                .Select(ToDomain).ToList();

    /// <inheritdoc cref="Core.Contracts.V4.Repositories.IV4Repository{T}.CountAsync" />
    /// <remarks>Counts through <see cref="Matching"/>, the filter <see cref="PagedRead"/> pages through.</remarks>
    public async Task<int> CountAsync(
        DateTime? from, DateTime? to, string? device, string? source, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await Matching(ctx.Set<TEntity>().AsNoTracking(), from, to, device, source).CountAsync(ct);
    }

    /// <summary>
    /// Soft-deletes the record(s) with the given legacy id, and every other source's copy
    /// deduplication linked them to unless <see cref="UserDeletesOfAsync"/> keeps them. Returns the
    /// number affected.
    /// </summary>
    /// <remarks>
    /// Routes through the audited soft-delete helper so every V4 type writes a mutation_audit_log row
    /// and carries the user-delete dedup discriminator. Virtual so types with a type-specific delete
    /// surface can still override.
    /// </remarks>
    public virtual async Task<int> DeleteByLegacyIdAsync(string legacyId, WriteOrigin origin, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var forms = LegacyKeyCase.LookupForms<TEntity>(legacyId);
        var rows = ctx.Set<TEntity>().Where(e => e.LegacyId != null && forms.Contains(e.LegacyId));
        return await UserDeleteAndBroadcastAsync(ctx, rows, $"legacy_id={legacyId}", origin, ct);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.InvalidateAsync" />
    public async Task<int> InvalidateAsync(
        IReadOnlyCollection<string> legacyIds, IReadOnlyCollection<Guid> ids, WriteOrigin origin,
        CancellationToken ct = default)
    {
        if (legacyIds.Count == 0 && ids.Count == 0)
            return 0;

        var keys = LegacyKeyCase.LookupForms<TEntity>(legacyIds);
        Guid[] rows = [.. ids.Distinct()];
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx,
            ctx.Set<TEntity>().Where(e => (e.LegacyId != null && keys.Contains(e.LegacyId)) || rows.Contains(e.Id)),
            $"legacy_id={string.Join(",", keys)};id={string.Join(",", rows)}",
            DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.DeleteFromSourceAsync" />
    public async Task<int> DeleteFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, WriteOrigin origin, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
            return 0;

        string[] keys = [.. legacyIds.Distinct(StringComparer.Ordinal)];
        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await AuditedSoftDeleteAndBroadcastAsync(
            ctx,
            ctx.Set<TEntity>().FromSource(source, keys),
            $"data_source={source};legacy_id={string.Join(",", keys)}",
            DuplicateDelete.PromoteSurvivor, origin, ct);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.DeleteUneditedFromSourceAsync" />
    public async Task<int> DeleteUneditedFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, DateTime? auditedSince, WriteOrigin origin,
        CancellationToken ct = default)
    {
        if (legacyIds.Count == 0)
            return 0;

        string[] keys = [.. legacyIds.Distinct(StringComparer.Ordinal)];
        return (await DeleteUneditedAsync(
            ctx => ctx.Set<TEntity>().FromSource(source, keys), $"data_source={source};legacy_id={string.Join(",", keys)}",
            auditedSince, origin, ct)).Count;
    }

    /// <summary>
    /// Deletes the rows of <paramref name="which"/> that no person edited (<see cref="PersonEdits.WhereEdited"/>), and broadcasts it.
    /// </summary>
    /// <remarks>
    /// The rows are locked before the edited ones are left out: an edit that committed first is then seen, and one that
    /// did not waits and finds the row deleted. An update to its own value is the lock, as it needs no SQL of its own.
    /// </remarks>
    private protected async Task<AuditedSoftDeleteResult<TEntity>> DeleteUneditedAsync(
        Func<NocturneDbContext, IQueryable<TEntity>> which, string scope, DateTime? auditedSince, WriteOrigin origin,
        CancellationToken ct)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var result = await ctx.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                var rows = which(ctx);
                await rows.ExecuteUpdateAsync(s => s.SetProperty(e => e.DeletedAt, e => e.DeletedAt), token);
                return await ctx.AuditedSoftDeleteWithEntitiesAsync(
                    rows.WhereEdited(ctx, edited: false, auditedSince), AuditContext, scope,
                    DuplicateDelete.PromoteSurvivor, ct: token);
            },
            standsWithoutCheck: deleted => deleted.Count == 0,
            ct: ct);
        await BroadcastDeleteAsync(result, origin, ct);
        return result;
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetNewestCopiedAsync" />
    public async Task<IReadOnlyList<CopiedRecord>> GetNewestCopiedAsync(
        string source, DateTime? notAfter, int limit, DateTime? auditedSince, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var newest = await ctx.Set<TEntity>().AsNoTracking()
            .InWindow(null, notAfter)
            .Where(e => e.DataSource == source && e.LegacyId != null)
            .OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id)
            .Take(limit)
            .Select(e => new { e.Id, e.LegacyId, e.Timestamp })
            .ToListAsync(ct);
        Guid[] ids = [.. newest.Select(e => e.Id)];
        var edited = (await ctx.Set<TEntity>().Where(e => ids.Contains(e.Id)).WhereEdited(ctx, edited: true, auditedSince)
            .Select(e => e.Id).ToListAsync(ct)).ToHashSet();
        return [.. newest.Select(e => new CopiedRecord(e.LegacyId!, e.Timestamp, edited.Contains(e.Id)))];
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetUnmarkedEditsAsync" />
    public async Task<IReadOnlySet<string>> GetUnmarkedEditsAsync(
        string source, IReadOnlyCollection<string> legacyIds, DateTime? auditedSince, CancellationToken ct = default)
    {
        if (legacyIds.Count == 0 || PersonEdits.MarksEveryEdit(typeof(TEntity)))
            return new HashSet<string>();

        string[] keys = [.. legacyIds.Distinct(StringComparer.Ordinal)];
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var edited = await ctx.Set<TEntity>().AsNoTracking().FromSource(source, keys)
            .WhereEdited(ctx, edited: true, auditedSince).ToListAsync(ct);
        if (edited.Count == 0)
            return new HashSet<string>();

        var logged = (await StoredCopies.PersonWritesAsync<TEntity>(ctx, [.. edited.Select(e => e.Id)], ct))
            .Where(a => a.Action == "update")
            .ToLookup(a => a.EntityId!.Value, a => a.ChangesJson is { } changes ? PersonEdits.PropertiesIn(changes) : null);
        return edited
            .Where(e => logged[e.Id].Contains(null)
                || PersonEdits.MayHoldUnmarkedEdit(e, logged[e.Id].SelectMany(names => names!), auditedSince))
            .Select(e => e.LegacyId!)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetChangedByPersonAsync" />
    public async Task<IReadOnlyDictionary<string, DateTime>> GetChangedByPersonAsync(
        string source, DateTime from, DateTime to, DateTime? auditedSince, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = ctx.Set<TEntity>().AsNoTracking().InWindow(from, to).Where(e => e.DataSource == source && e.LegacyId != null);
        var changed = await rows.WhereEdited(ctx, edited: true, auditedSince).StoredAt().ToListAsync(ct);
        changed.AddRange(await rows.IncludingDeleted()
            .Where(e => e.DeletedAt != null && EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty))
            .StoredAt().ToListAsync(ct));
        return changed.GroupBy(row => row.LegacyId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().At, StringComparer.Ordinal);
    }

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetMovedByPersonAsync" />
    public async Task<IReadOnlyDictionary<string, DateTime>> GetMovedByPersonAsync(
        string source, DateTime storedSince, DateTime? auditedSince, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var rows = ctx.Set<TEntity>().IncludingDeleted().AsNoTracking()
            .Where(e => e.DataSource == source && e.LegacyId != null && e.SysCreatedAt >= storedSince)
            .Where(e => e.DeletedAt == null || EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty));
        var edited = await (PersonEdits.MarksEveryEdit(typeof(TEntity))
                ? rows.Where(PersonEdits.IsMoved<TEntity>(true))
                : rows.WhereEdited(ctx, edited: true, auditedSince))
            .Select(e => new { e.Id, e.LegacyId })
            .ToDictionaryAsync(e => e.Id, e => e.LegacyId!, ct);
        if (edited.Count == 0)
            return new Dictionary<string, DateTime>();

        return (await PersonEdits.ChangesOfAsync<TEntity>(ctx, [.. edited.Keys], ct))
            .Select(a => (a.Id, At: PersonEdits.TimeReplacedBy(a.ChangesJson)))
            .Where(a => a.At is not null)
            .DistinctBy(a => a.Id)
            .ToDictionary(a => edited[a.Id], a => a.At!.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// Audited soft-delete of <paramref name="rows"/>, with <paramref name="scope"/> naming the key
    /// the delete was issued against on the audit row and <paramref name="longestList"/> the length of the longest id
    /// list that filters the rows (<see cref="ArrayFilterPlans"/>).
    /// </summary>
    /// <returns>The number of rows soft-deleted.</returns>
    protected async Task<int> AuditedSoftDeleteAndBroadcastAsync(
        NocturneDbContext ctx, IQueryable<TEntity> rows, string scope, DuplicateDelete duplicates,
        WriteOrigin origin, CancellationToken ct, int longestList = 0)
    {
        var result = await ctx.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                await ctx.PlanForEachArrayAsync(longestList, token);
                return await ctx.AuditedSoftDeleteWithEntitiesAsync(rows, AuditContext, scope, duplicates, ct: token);
            },
            standsWithoutCheck: _ => false,
            ct: ct);
        await BroadcastDeleteAsync(result, origin, ct);
        return result.Count;
    }

    private async Task BroadcastDeleteAsync(
        AuditedSoftDeleteResult<TEntity> result, WriteOrigin origin, CancellationToken ct)
    {
        if (result.Collapsed)
        {
            await ReportWrittenAsync();
            await RaiseBulkDeleteBroadcastAsync(result.Count, origin, ct);
        }
        else
        {
            var promoted = await LoadToAnnounceAsync(result.Promoted);
            IReadOnlyList<TModel> updated = [.. promoted, .. await LoadToAnnounceAsync(result.Reidentified)];
            await RaiseBroadcastAsync(
                [], updated, result.Entities.Select(ToDomain).ToList(), origin, ct,
                promoted: promoted, reannounced: true, deletedCopies: result.Copies);
        }

        await AnnouncePromotedAsync(result.StreamPromoted, result.Collapsed ? [] : [.. result.Promoted, .. result.Reidentified], origin, ct);
    }

    /// <summary>
    /// Runs after a write that is not live has linked its records, on the stored records its linking made copies of
    /// another (<paramref name="outranked"/>). A live write reacts to the record it created instead
    /// (<see cref="OnLiveCreatedAsync"/>). Default nothing.
    /// </summary>
    protected virtual Task OnOutrankedAsync(IReadOnlyCollection<Guid> outranked, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// The <see cref="OnLiveDeletedAsync"/> counterpart for the copies a live soft-delete promoted in
    /// place of a deleted primary, run after it.
    /// </summary>
    protected virtual Task OnLivePromotedAsync(IReadOnlyList<TModel> promoted, CancellationToken ct) => Task.CompletedTask;

    /// <inheritdoc cref="ILegacyKeyedRepository{TRecord}.GetModifiedSinceAsync" />
    /// <remarks>
    /// Pages on <c>sys_updated_at</c>, the column <see cref="ToDomain"/> reports as
    /// <see cref="IV4Record.ModifiedAt"/>, through <see cref="HistoryPage"/>, with the soft-delete
    /// filter lifted. Live rows observe the same <see cref="ReadVisibilityFilter"/> every other read
    /// of this type does; deleted rows are all delivered.
    /// </remarks>
    public async Task<IReadOnlyList<HistoryRecord<TModel>>> GetModifiedSinceAsync(
        long cursorMills, int limit, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var entities = await HistoryPage.GetAsync(
            ctx,
            ctx.Set<TEntity>().IncludingDeleted().AsNoTracking().ExcludeDuplicatesWhereFlaggedKeepingDeleted(),
            e => e.SysUpdatedAt,
            e => e.Id,
            cursorMills,
            limit,
            Logger,
            typeof(TModel).Name,
            ct);

        return entities
            .Select(e => new HistoryRecord<TModel>(ToDomain(e), e.DeletedAt is not null) { Moved = e.DeletedAt is not null && e is IMovedRow { Moved: true } })
            .ToList();
    }

    /// <summary>
    /// The newest stored record timestamp at or before <paramref name="notAfter"/>, optionally scoped
    /// to a data source (connector watermark). A time a person set says nothing of what the source gave, so
    /// those records are left out.
    /// </summary>
    public async Task<DateTime?> GetLatestTimestampAsync(string? source, DateTime notAfter, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var query = ctx.Set<TEntity>().AsNoTracking().Where(e => e.Timestamp <= notAfter);
        if (source != null) query = query.Where(e => e.DataSource == source);
        if (IsPersonEdited) query = query.Where(PersonEdits.IsMoved<TEntity>(false));
        return await query.MaxAsync(e => (DateTime?)e.Timestamp, ct);
    }

    /// <inheritdoc cref="IPersonEditedRepository.GetMovedResumePointAsync" />
    public async Task<DateTime?> GetMovedResumePointAsync(string source, CancellationToken ct = default)
    {
        if (!IsPersonEdited)
            return null;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        return await ctx.Set<TEntity>().AsNoTracking()
            .Where(e => e.DataSource == source)
            .Where(PersonEdits.IsMoved<TEntity>(true))
            .MinAsync(e => (DateTime?)(e.Timestamp < e.SysCreatedAt ? e.Timestamp : e.SysCreatedAt), ct);
    }

    private protected static readonly bool IsPersonEdited = typeof(IPersonEditedEntity).IsAssignableFrom(typeof(TEntity));

    /// <summary>Oldest stored record timestamp, optionally scoped to a data source.</summary>
    public async Task<DateTime?> GetOldestTimestampAsync(string? source = null, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var query = ctx.Set<TEntity>().AsNoTracking().AsQueryable();
        if (source != null) query = query.Where(e => e.DataSource == source);
        return await query.MinAsync(e => (DateTime?)e.Timestamp, ct);
    }

    /// <summary>
    /// The result of <see cref="SplitUpsertsAsync"/>: the matched rows sorted by <see cref="Classify"/>,
    /// and the rows still to insert. <see cref="MateriallyChanged"/> is a subset of
    /// <see cref="UpdatedInPlace"/>, and <see cref="Vacated"/> holds the state each of them had before
    /// the update. <see cref="Unchanged"/> is disjoint from <see cref="UpdatedInPlace"/>.
    /// <see cref="SentForHidden"/> maps each matched row the history clamp hides from the writer
    /// (<see cref="HiddenAsync"/>) to the entity the writer sent for it.
    /// </summary>
    protected readonly record struct UpsertSplit(
        List<TEntity> UpdatedInPlace,
        List<TEntity> MateriallyChanged,
        List<TModel> Vacated,
        List<TEntity> Unchanged,
        List<TEntity> ToInsert,
        int SkippedDeleted,
        Dictionary<TEntity, TEntity> SentForHidden)
    {
        /// <summary>The rows <see cref="SaveAsync"/>, or the bulk write, moved to another group.</summary>
        public List<RegroupedRecord> Regrouped { get; init; } = [];

        public static UpsertSplit Empty(List<TEntity> toInsert, int skippedDeleted = 0) =>
            new([], [], [], [], toInsert, skippedDeleted, new(ReferenceEqualityComparer.Instance));

        /// <summary>The entities left out for another of the batch that holds their key (<see cref="BulkWrite{TRecord}.HeldByAnother"/>).</summary>
        public IReadOnlyList<TEntity> HeldByAnother { get; init; } = [];

        /// <summary>
        /// Sorts a matched row the write has just been applied to, <paramref name="before"/> being its
        /// stored state. A row the save would write nothing to (<see cref="NocturneDbContext.WritesNothing"/>)
        /// is unchanged: it is not saved, not reported as written and not broadcast. Any other row is
        /// updated in place, and broadcast only when it changed materially
        /// (<see cref="V4MaterialChange.HasMaterialChange"/>), so a correlation id converging onto its
        /// anchor's or a fingerprint-only write is saved silently. <paramref name="sentForHidden"/> is the
        /// entity the writer sent when the row is one the history clamp hides from it.
        /// </summary>
        public void Classify(NocturneDbContext ctx, TEntity entity, TModel before, TEntity? sentForHidden = null)
        {
            if (sentForHidden is not null)
                SentForHidden[entity] = sentForHidden;

            var entry = ctx.Entry(entity);
            ctx.CutToStored(entry);
            if (NocturneDbContext.WritesNothing(entry))
            {
                Unchanged.Add(entity);
                return;
            }

            UpdatedInPlace.Add(entity);
            if (V4MaterialChange.HasMaterialChange(entry))
            {
                MateriallyChanged.Add(entity);
                Vacated.Add(before);
            }
        }

        /// <summary>
        /// Saves the rows updated in place, before the insert path clears the tracker. An update is checked
        /// against the SELECT policies before and after it, and the clamp may hide the row then, so the save runs
        /// with the clamp lifted.
        /// The groups the updates leave move with them (<see cref="TreatmentGroups"/>).
        /// </summary>
        public async Task SaveAsync(NocturneDbContext ctx, CancellationToken ct)
        {
            if (UpdatedInPlace.Count == 0)
                return;

            var left = TreatmentGroups.LeftBy(ctx, UpdatedInPlace);
            Regrouped.AddRange(TreatmentGroups.MovedAmong(ctx, UpdatedInPlace));
            await ctx.WriteWithHistoryClampLiftedAsync(token => ctx.SaveChangesAsync(token), ct);
            Regrouped.AddRange(await TreatmentGroups.MoveAsync(ctx, left, ct));
        }

        /// <summary>
        /// The rows answered as updated: <see cref="UpdatedInPlace"/>, and the unchanged rows the clamp hides,
        /// since telling the writer a row it cannot read equals its upload would reveal the row.
        /// </summary>
        public IEnumerable<TEntity> AnsweredUpdated =>
            UpdatedInPlace.Concat(Unchanged.Where(SentForHidden.ContainsKey));

        /// <summary>The rows answered as unchanged: the rest of <see cref="Unchanged"/>.</summary>
        public IEnumerable<TEntity> AnsweredUnchanged
        {
            get
            {
                var hidden = SentForHidden;
                return Unchanged.Where(e => !hidden.ContainsKey(e));
            }
        }
    }

    /// <summary>Upsert participants override: match existing rows by their key, apply the write to
    /// them, <see cref="UpsertSplit.Classify"/> and save them, and return the rows still to insert.
    /// Default: nothing upserted.</summary>
    /// <param name="ctx">The write's context.</param>
    /// <param name="entities">The records no live row was matched to by its legacy id.</param>
    /// <param name="matchedByLegacyId">The rows the batch's other records were matched to by theirs.</param>
    /// <param name="ct">Cancels the write.</param>
    protected virtual Task<UpsertSplit> SplitUpsertsAsync(
        NocturneDbContext ctx, List<TEntity> entities, IReadOnlySet<Guid> matchedByLegacyId, CancellationToken ct)
        => Task.FromResult(UpsertSplit.Empty(entities));

    /// <summary>
    /// Links <paramref name="inserted"/> into their duplicate groups, then reports the committed write,
    /// so nothing the report starts (an alert evaluation) reads a copy before linking hides it.
    /// A failed link is logged and swallowed, as the write has committed; only a cancellation
    /// propagates, after the report, so it cannot leave a legacy read cache serving the rows as they were.
    /// A record missed here is linked by the next <see cref="MissedLinks"/> pass. Only inserts are linked: a row updated in place was linked when it was first inserted.
    /// The write reports again in <see cref="RaiseBroadcastAsync"/>, which the paths without dedup
    /// reach straight from their commit.
    /// </summary>
    /// <returns>
    /// What the linking changed in what reads show, for the write's broadcast; nothing when it failed. A
    /// client follows every glucose stream, so linking tells it only whether a reading this write inserted
    /// or updated (<paramref name="updated"/>) is a copy: linking stamps the other stored readings it moves,
    /// and announces only those it made canonical (<see cref="AnnounceShownAsync"/>).
    /// </returns>
    private Task<CopyMoves> DedupCommittedAsync(
        IReadOnlyList<TEntity> inserted, IReadOnlyList<TEntity> updated, IReadOnlyList<TEntity> judgedAgain, CancellationToken ct) =>
        LinkCommittedAsync(
            inserted, updated, (linker, recordType, inputs) => linker.DeduplicateBatchAsync(recordType, inputs, ct), judgedAgain, ct);

    /// <summary>
    /// The rows of <paramref name="read"/>, stored rows a source sent again of which <paramref name="changed"/> hold
    /// another value now, that are to be judged against their duplicate group again. None by default: a row stays in its
    /// group, as the sources correct the one event at different times.
    /// </summary>
    protected virtual Task<IReadOnlyList<TEntity>> JudgedAgainAsync(
        NocturneDbContext ctx, IReadOnlyList<TEntity> read, IReadOnlyList<TEntity> changed, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<TEntity>>([]);

    /// <summary>
    /// <see cref="JudgedAgainAsync"/>, which neither fails nor is cancelled: the write has committed, and its inserts
    /// are still to be linked and reported.
    /// </summary>
    private async Task<IReadOnlyList<TEntity>> ToJudgeAgainAsync(NocturneDbContext ctx, UpsertSplit upserts)
    {
        try
        {
            return await JudgedAgainAsync(
                ctx, [.. upserts.UpdatedInPlace, .. upserts.Unchanged], upserts.MateriallyChanged, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to read which {Type} rows to judge again", typeof(TModel).Name);
            return [];
        }
    }

    /// <summary>
    /// As <see cref="DedupCommittedAsync"/>, for rows whose stored values a committed write changed so that the
    /// group they are in may hold another event (<see cref="IDuplicateLinker.RelinkAsync"/>).
    /// </summary>
    private protected Task<CopyMoves> RelinkCommittedAsync(IReadOnlyList<TEntity> changed, CancellationToken ct) =>
        LinkCommittedAsync([], [], (_, _, _) => throw new InvalidOperationException("Nothing was inserted."), changed, ct);

    private async Task<CopyMoves> LinkCommittedAsync(
        IReadOnlyList<TEntity> rows, IReadOnlyList<TEntity> updated,
        Func<IDuplicateLinker, RecordType, IReadOnlyList<DeduplicationInput>, Task<DeduplicationBatchResult>> link,
        IReadOnlyList<TEntity> judgedAgain, CancellationToken ct)
    {
        try
        {
            return (await LinkAsync(rows, updated, link))
                .Then(await LinkAsync(judgedAgain, [], (linker, recordType, inputs) => linker.RelinkAsync(recordType, inputs, ct)));
        }
        finally
        {
            await ReportWrittenAsync();
        }

        async Task<CopyMoves> LinkAsync(
            IReadOnlyList<TEntity> rows, IReadOnlyList<TEntity> updated,
            Func<IDuplicateLinker, RecordType, IReadOnlyList<DeduplicationInput>, Task<DeduplicationBatchResult>> link)
        {
            if (rows.Count == 0 || _linker is null || DuplicateGroupPrimaries.RecordTypeOf<TEntity>() is not { } recordType)
                return CopyMoves.None;

            try
            {
                var linked = await link(_linker, recordType, LinkedRecordTypes.InputsOf(recordType, rows));
                if (linked is null)
                    return CopyMoves.None;
                return recordType == RecordType.SensorGlucose
                    ? new CopyMoves([.. linked.Hidden.Intersect(rows.Concat(updated).Select(e => e.Id))], linked.Promoted, linked.Joined)
                    {
                        StreamPromoted = [.. linked.StreamPromoted.Except(rows.Select(e => e.Id))],
                    }
                    : new CopyMoves(linked.Hidden, linked.Promoted, linked.Joined) { Separated = linked.Separated };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogWarning(ex, "Failed to deduplicate {Type} batch of {Count}", recordType, rows.Count);
                return CopyMoves.None;
            }
        }
    }

    /// <summary>
    /// The live records of <paramref name="ids"/>, in a context of their own, which has not tracked them. The write that
    /// changed them beside its own has committed and is still to be announced, so this neither fails nor is cancelled.
    /// </summary>
    private protected async Task<IReadOnlyList<TModel>> LoadToAnnounceAsync(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0)
            return [];

        try
        {
            await using var ctx = await ContextFactory.CreateAsync(CancellationToken.None);
            return await LoadAsync(ctx, ids, CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogWarning(ex, "The {Type} rows of the duplicate groups that a write changed could not be read", typeof(TModel).Name);
            return [];
        }
    }

    /// <summary>The rows of <paramref name="written"/> that reads hide as copies.</summary>
    protected static IReadOnlyCollection<Guid> HiddenCopies(IEnumerable<TEntity> written) =>
        [.. written.OfType<IDuplicateFlagged>().Where(e => e.IsDuplicate).Select(e => e.Id)];

    /// <summary>
    /// Announces the stored records a live insert's linking made reads show, as updates of them. A row of
    /// <paramref name="broadcast"/> is left out, as the write's own broadcast told of it. For glucose
    /// (<see cref="DedupCommittedAsync"/>) only the readings the linking made canonical are announced, without those the
    /// write itself had <paramref name="demoted"/> (<see cref="StreamFlips.Demoted"/>). A relink tells of none.
    /// </summary>
    private protected async Task AnnounceShownAsync(
        CopyMoves moves, IReadOnlyCollection<TEntity> broadcast, IReadOnlyCollection<Guid> demoted, WriteOrigin origin, CancellationToken ct)
    {
        if (DuplicateGroupPrimaries.RecordTypeOf<TEntity>() == RecordType.SensorGlucose)
        {
            await AnnouncePromotedAsync(moves.StreamPromoted, [.. broadcast.Select(e => e.Id), .. demoted], origin, ct);
            return;
        }

        List<Guid> shown = [.. moves.Promoted.Except(broadcast.Select(e => e.Id))];
        if (origin != WriteOrigin.Live || shown.Count == 0)
            return;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        await RaiseBroadcastAsync([], await LoadAsync(ctx, shown, ct), [], origin, ct, reannounced: true);
    }

    /// <summary>
    /// Saves a single-record write of <paramref name="written"/>; <paramref name="vacatedAt"/> is the
    /// timestamp an updated row held before. The base saves alone; a type whose rows decide how other
    /// rows read overrides it to settle them in the save's transaction, as <see cref="OnBulkSavedAsync"/>
    /// does for the bulk path. It adds to <paramref name="flips"/> the other rows it made canonical or secondary,
    /// which the caller announces once the write has committed (<see cref="AnnouncePromotedAsync"/>).
    /// </summary>
    protected virtual Task<int> SaveWriteAsync(
        NocturneDbContext ctx, TEntity written, DateTime? vacatedAt, StreamFlips flips, CancellationToken ct) =>
        ctx.SaveChangesAsync(ct);

    /// <summary>
    /// <see cref="SaveWriteAsync"/> of a stored row the write updated, with the caller's history clamp lifted: the
    /// row was found under the clamp or by a key the writer sent, and its new time may be before the window. The
    /// transaction is opened before the lift, for the reason <see cref="HistoryClampLiftExtensions"/> gives.
    /// </summary>
    protected Task<int> SaveUpdateAsync(
        NocturneDbContext ctx, TEntity written, DateTime vacatedAt, StreamFlips flips, CancellationToken ct) =>
        ctx.HistoryClamped
            ? ctx.ExecuteInTransactionJudgedByCommitAsync(
                token => ctx.WriteWithHistoryClampLiftedAsync(
                    lifted => SaveWriteAsync(ctx, written, vacatedAt, flips, lifted), token),
                standsWithoutCheck: _ => false,
                ct: ct)
            : SaveWriteAsync(ctx, written, vacatedAt, flips, ct);

    /// <summary>
    /// Announces rows a committed write made canonical in place of the rows it displaced, as a write of
    /// them: the stream a reader follows now shows them, and no earlier event told it of them. A row in
    /// <paramref name="broadcast"/> is left out, as the write's own broadcast told of it, and so is a row a
    /// later change of the same write made secondary again.
    /// </summary>
    protected async Task AnnouncePromotedAsync(
        IReadOnlyCollection<Guid> ids, IReadOnlyCollection<Guid> broadcast, WriteOrigin origin, CancellationToken ct)
    {
        List<Guid> unannounced = [.. ids.Except(broadcast)];
        if (unannounced.Count == 0)
            return;

        await using var ctx = await ContextFactory.CreateAsync(ct);
        await RaiseBroadcastAsync(await LoadAsync(ctx, unannounced, ct, Announceable), [], [], origin, ct, reannounced: true);
    }

    /// <summary>
    /// Narrows the rows <see cref="AnnouncePromotedAsync"/> loads to those still worth announcing. A type
    /// overrides it when a later change of the same write can undo a promotion, as a stream flag made
    /// secondary again does. Default every row.
    /// </summary>
    protected virtual IQueryable<TEntity> Announceable(IQueryable<TEntity> rows) => rows;

    /// <summary>
    /// Runs first inside the bulk write's transaction, before any row is written. Default nothing.
    /// </summary>
    protected virtual Task BeginBulkWriteAsync(NocturneDbContext ctx, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Runs inside the bulk write's transaction once its rows are saved: <paramref name="written"/> the
    /// rows inserted or updated in place, <paramref name="vacatedAt"/> the timestamps the materially
    /// changed ones held before. It adds to <paramref name="flips"/> the other rows it made canonical or secondary
    /// (<see cref="AnnouncePromotedAsync"/>). Default nothing.
    /// </summary>
    protected virtual Task OnBulkSavedAsync(
        NocturneDbContext ctx, IReadOnlyList<TEntity> written, IReadOnlyList<DateTime> vacatedAt,
        StreamFlips flips, CancellationToken ct) =>
        Task.CompletedTask;

    /// <summary>
    /// Bulk write in one transaction: <see cref="SplitUpsertsAsync"/> separates the rows upserted in
    /// place from the rows still to insert, the insert set is deduplicated by LegacyId (batch- then
    /// DB-level) and inserted in chunks, and the commit is followed by dedup linking and the
    /// broadcast. The base implements the LegacyId-only path; SyncId-upsert participants override the
    /// <see cref="SplitUpsertsAsync"/> hook rather than the whole method. A record whose legacy id a live row already carries is
    /// skipped, but for the group it names (<see cref="JoinSentGroupsAsync"/>); <see cref="BulkUpsertAsync"/> updates that row instead.
    /// </summary>
    public Task<BulkWrite<TModel>> BulkCreateAsync(
        IEnumerable<TModel> records, WriteOrigin origin, CancellationToken ct = default)
        => BulkWriteAgainAsync(records.ToList(), origin, updateByLegacyId: false, replaced: [], ct);

    /// <inheritdoc cref="IBulkUpsertRepository{TRecord}.BulkUpsertAsync" />
    /// <remarks>
    /// The legacy-id match runs ahead of <see cref="SplitUpsertsAsync"/>, as the single path's
    /// <see cref="GetByLegacyIdAsync"/> runs ahead of <see cref="CreateAsync"/>, and under the same
    /// soft-delete visibility, so a legacy id held only by a user-deleted row still falls through to
    /// the recreation guard.
    /// </remarks>
    public Task<BulkWrite<TModel>> BulkUpsertAsync(
        IEnumerable<TModel> records, WriteOrigin origin, CancellationToken ct = default)
        => BulkWriteAgainAsync(records.ToList(), origin, updateByLegacyId: true, replaced: [], ct);

    /// <inheritdoc cref="IBulkUpsertRepository{TRecord}.BulkUpsertReplacingAsync" />
    public Task<BulkWrite<TModel>> BulkUpsertReplacingAsync(
        IEnumerable<TModel> records, IReadOnlyList<ReplacedRecords> replaced, WriteOrigin origin, CancellationToken ct = default)
        => BulkWriteAgainAsync(records.ToList(), origin, updateByLegacyId: true, replaced, ct);

    private Task<BulkWrite<TModel>> BulkWriteAgainAsync(
        List<TModel> records, WriteOrigin origin, bool updateByLegacyId, IReadOnlyList<ReplacedRecords> replaced,
        CancellationToken ct) =>
        OverlappingInsert.AgainAsync(
            () => AgainAfterAnEditAsync(() => BulkWriteAsync(records, origin, updateByLegacyId, replaced, ct)));

    /// <remarks>
    /// Runs with the history clamp lifted, as the upsert that follows matches: the rows a write replaces do
    /// not depend on which of them its caller could read, and none is answered.
    /// </remarks>
    private Task<List<AuditedSoftDeleteResult<Guid>>> DeleteReplacedAsync(
        NocturneDbContext ctx, IReadOnlyList<ReplacedRecords> replaced, CancellationToken ct) =>
        ctx.WriteWithHistoryClampLiftedAsync(
            async token =>
            {
                List<AuditedSoftDeleteResult<Guid>> deleted = [];
                foreach (var rows in replaced)
                {
                    var forms = LegacyKeyCase.LookupForms<TEntity>(rows.LegacyIds);
                    var deletes = await ctx.SparingAsync(
                        ctx.Set<TEntity>().Where(e => e.LegacyId != null && forms.Contains(e.LegacyId)),
                        rows.Kept,
                        rows.WithCopies ? DuplicateDelete.EveryCopy : DuplicateDelete.PromoteSurvivor,
                        token);
                    foreach (var (sparing, asked) in deletes)
                        foreach (var (query, copies) in asked == DuplicateDelete.EveryCopy
                                     ? await UserDeletesOfAsync(ctx, sparing, token)
                                     : [(sparing, asked)])
                            deleted.Add(await ctx.AuditedSoftDeleteWithIdsAsync(
                                query, rows.AsWriter ? ctx.AuditContext : null, rows.Reason, copies, token));
                }

                return deleted;
            },
            ct);

    /// <summary>
    /// The rows <see cref="DeleteReplacedAsync"/> took, as the writer reads them, and those reads show in their place.
    /// </summary>
    private sealed record Replaced(IReadOnlyList<TModel> Deleted, IReadOnlyList<TModel> Shown);

    /// <summary>
    /// Reads what a live write replaced, null when it replaced nothing. Call it once the records written over the rows
    /// are linked, since one of those can outrank a copy the delete promoted. The write has committed, so a read that
    /// fails is logged.
    /// </summary>
    private async Task<Replaced?> ReadReplacedAsync(
        NocturneDbContext ctx, IReadOnlyList<AuditedSoftDeleteResult<Guid>> dropped, WriteOrigin origin)
    {
        Guid[] ids = [.. dropped.SelectMany(d => d.Entities)];
        if (origin != WriteOrigin.Live || ids.Length == 0)
            return null;

        try
        {
            var deleted = await ctx.LookUpPlannedForAsync(
                ids.Length, token => ctx.Set<TEntity>().IncludingDeleted().AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync(token),
                CancellationToken.None);
            var shown = await LoadAsync(
                ctx, [.. dropped.SelectMany(d => d.Promoted.Concat(d.Reidentified)).Except(ids).Distinct()], CancellationToken.None,
                ReadVisibilityFilter.ExcludeDuplicatesWhereFlagged);
            return new Replaced([.. deleted.Select(ToDomain)], shown);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogWarning(ex, "The {Type} rows a write replaced could not be read", typeof(TModel).Name);
            return null;
        }
    }

    /// <summary>
    /// Runs the type's reaction to the rows a live write replaced, before its reaction to the records written over them:
    /// what a deleted row had started is undone first, or a record of the same change would come second to it.
    /// </summary>
    /// <returns>What the write replaced, to announce after the write itself.</returns>
    private async Task<Replaced?> ReactToReplacedAsync(
        NocturneDbContext ctx, IReadOnlyList<AuditedSoftDeleteResult<Guid>> dropped, WriteOrigin origin)
    {
        var replaced = await ReadReplacedAsync(ctx, dropped, origin);
        if (replaced is not null)
        {
            var promoted = dropped.SelectMany(d => d.Promoted).ToHashSet();
            await RaiseLiveDeleteAsync(replaced.Deleted, [.. replaced.Shown.Where(r => promoted.Contains(r.Id))], origin, CancellationToken.None);
        }
        return replaced;
    }

    /// <summary>
    /// The body of <see cref="BulkCreateAsync"/> and <see cref="BulkUpsertAsync"/>. Virtual so a type
    /// that reacts to every bulk write hooks both at once.
    /// </summary>
    /// <remarks>
    /// A commit that reported failure is judged by its transaction
    /// (<see cref="RetryingTransactionExtensions.ExecuteInTransactionJudgedByCommitAsync{T}"/>), so a
    /// committed batch is reported and announced once. A check of a row it stamped would call a
    /// committed update lost once a later upsert re-stamped the row, and the replay would find nothing
    /// to change and announce nothing. An update is last writer wins rather than compare-and-set: a
    /// replay while the first attempt's transaction is still in progress writes the same values again,
    /// or overwrites a writer that landed in between, as any two concurrent upserts may.
    /// </remarks>
    protected virtual async Task<BulkWrite<TModel>> BulkWriteAsync(
        List<TModel> records, WriteOrigin origin, bool updateByLegacyId, IReadOnlyList<ReplacedRecords> replaced,
        CancellationToken ct)
    {
        if (records.Count == 0) return [];
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        using var untold = UntoldGroups.Watch(origin);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var flips = new StreamFlips();
        List<AuditedSoftDeleteResult<Guid>> dropped = [];
        var upserts = await ctx.ExecuteInTransactionJudgedByCommitAsync(
            token => WriteRowsAsync(ctx, records, updateByLegacyId, replaced, flips, dropped, token),
            standsWithoutCheck: attempt =>
                replaced.Count == 0 && attempt.ToInsert.Count == 0 && attempt.UpdatedInPlace.Count == 0 && attempt.Regrouped.Count == 0,
            ct: ct);
        return await AnnounceAsync(ctx, upserts, flips, dropped, origin, ct);
    }

    /// <summary>
    /// The rows of a bulk write, inside its transaction. The split returned holds the rows inserted as
    /// <see cref="UpsertSplit.ToInsert"/>.
    /// </summary>
    private async Task<UpsertSplit> WriteRowsAsync(
        NocturneDbContext ctx, List<TModel> records, bool updateByLegacyId, IReadOnlyList<ReplacedRecords> replaced,
        StreamFlips flips, List<AuditedSoftDeleteResult<Guid>> dropped, CancellationToken token)
    {
        // Stryker disable once Statement : a retry after a rolled-back attempt promotes the same ids again and AnnouncePromotedAsync drops repeats; a lost commit acknowledgement is judged committed on PostgreSQL and not retried
        flips.Clear();
        dropped.Clear();
        await BeginBulkWriteAsync(ctx, token);
        if (replaced.Count > 0)
            dropped.AddRange(await DeleteReplacedAsync(ctx, replaced, token));
        var legacy = updateByLegacyId
            ? await SplitLegacyIdUpdatesAsync(ctx, records, token)
            : UpsertSplit.Empty(records.Select(ToEntity).ToList());

        var split = await SplitUpsertsAsync(
            ctx, legacy.ToInsert, legacy.UpdatedInPlace.Concat(legacy.Unchanged).Select(e => e.Id).ToHashSet(), token);
        split.ToInsert.ForEach(entity => SettleDeviceLinks(entity));

        // The entity overload, not the key set: each legacy id's first candidate is both the one
        // InsertUnblockedAsync keeps and the one whose client id the tombstone exemption reads.
        var (toInsert, blockedSkipped) = await ctx.InsertUnblockedAsync(
            split.ToInsert,
            e => e.LegacyId,
            (_, t) => BlockingLegacyIdsAsync(ctx, split.ToInsert, t),
            token);
        List<RegroupedRecord> regrouped =
        [
            .. legacy.Regrouped, .. split.Regrouped,
            .. await JoinSentGroupsAsync(ctx, split.ToInsert.Except(toInsert), token),
        ];

        await OnBulkSavedAsync(
            ctx,
            [.. legacy.UpdatedInPlace, .. split.UpdatedInPlace, .. toInsert],
            [.. legacy.Vacated.Select(m => m.Timestamp), .. split.Vacated.Select(m => m.Timestamp)],
            flips,
            token);

        return new UpsertSplit(
            [.. legacy.UpdatedInPlace, .. split.UpdatedInPlace],
            [.. legacy.MateriallyChanged, .. split.MateriallyChanged],
            [.. legacy.Vacated, .. split.Vacated],
            [.. legacy.Unchanged, .. split.Unchanged],
            toInsert,
            split.SkippedDeleted + blockedSkipped,
            new(legacy.SentForHidden.Concat(split.SentForHidden), ReferenceEqualityComparer.Instance))
        {
            HeldByAnother = split.HeldByAnother,
            Regrouped = regrouped,
        };
    }

    /// <summary>
    /// Links and announces the rows <see cref="WriteRowsAsync"/> wrote, once they are committed. An exception carries
    /// what was written (<see cref="CommittedWrite"/>).
    /// </summary>
    private async Task<BulkWrite<TModel>> AnnounceAsync(
        NocturneDbContext ctx, UpsertSplit upserts, StreamFlips flips, IReadOnlyList<AuditedSoftDeleteResult<Guid>> dropped,
        WriteOrigin origin, CancellationToken ct)
    {
        var inserted = upserts.ToInsert;
        var regrouped = upserts.Regrouped;
        var updated = upserts.AnsweredUpdated.Select(e => Answered(upserts, e)).ToList();
        var unchanged = upserts.AnsweredUnchanged.Select(ToDomain).ToList();
        var committed = new BulkWrite<TModel>([.. updated, .. unchanged, .. inserted.Select(ToDomain)], upserts.SkippedDeleted)
        {
            Updated = updated,
            Unchanged = unchanged,
            HeldByAnother = [.. upserts.HeldByAnother.Select(ToDomain)],
        };

        await AnnouncingCommittedAsync(committed, async () =>
        {
            Replaced? gone;
            var judgedAgain = await ToJudgeAgainAsync(ctx, upserts);
            if (inserted.Count > 0 || upserts.UpdatedInPlace.Count > 0 || judgedAgain.Count > 0)
            {
                var moves = await DedupCommittedAsync(inserted, upserts.MateriallyChanged, judgedAgain, ct);
                gone = await ReactToReplacedAsync(ctx, dropped, origin);
                await RaiseBroadcastAsync(
                    inserted.Select(ToDomain).ToList(),
                    upserts.MateriallyChanged.Select(e => Answered(upserts, e)).ToList(),
                    [],
                    origin, ct,
                    vacated: upserts.Vacated,
                    hidden: moves.HiddenWith(HiddenCopies(upserts.MateriallyChanged)),
                    joined: moves.Joined,
                    regrouped: regrouped,
                    outranked: moves.Hidden,
                    separated: await LoadToAnnounceAsync(moves.Separated));
                await AnnounceShownAsync(moves, upserts.MateriallyChanged, flips.Demoted, origin, ct);
                if (origin != WriteOrigin.Live && moves.Hidden.Count > 0)
                    await OnOutrankedAsync(moves.Hidden, ct);
                await AnnouncePromotedAsync(
                    flips.Promoted,
                    [.. inserted.Select(e => e.Id), .. upserts.MateriallyChanged.Select(e => e.Id)],
                    origin, ct);
            }
            else
            {
                gone = await ReactToReplacedAsync(ctx, dropped, origin);
                if (regrouped.Count > 0)
                    await PublishAsync([], [], [], [], [], [], [], origin, CancellationToken.None, regrouped: regrouped);
            }

            if (gone is not null)
                await PublishAsync(
                    [], gone.Shown, gone.Deleted, hidden: [], joined: [], [.. dropped.SelectMany(d => d.Copies)], [], origin,
                    CancellationToken.None);
        });

        Logger.LogSkippedDeleted(typeof(TModel).Name, upserts.SkippedDeleted);
        Logger.LogUnchanged(typeof(TModel).Name, upserts.Unchanged.Count);
        return committed;
    }

    /// <summary>
    /// Puts the live row each of <paramref name="skipped"/> was skipped for into the group the record names, with the
    /// rest of the row's group (<see cref="TreatmentGroups"/>). Carbs a source adds to a bolus already stored come
    /// under the bolus's id, and would otherwise be stored apart from it.
    /// </summary>
    /// <returns>The rows that changed their group.</returns>
    private static async Task<IReadOnlyCollection<RegroupedRecord>> JoinSentGroupsAsync(
        NocturneDbContext ctx, IEnumerable<TEntity> skipped, CancellationToken ct)
    {
        if (!TreatmentGroups.Holds<TEntity>())
            return [];

        var sent = skipped
            .Where(e => !string.IsNullOrEmpty(e.LegacyId) && e.DataSource is not null
                && e.CorrelationId is { } group && group != Guid.Empty)
            .DistinctBy(e => LegacyKeyCase.Stored<TEntity>(e.LegacyId!))
            .ToDictionary(e => LegacyKeyCase.Stored<TEntity>(e.LegacyId!)!);
        if (sent.Count == 0)
            return [];

        var forms = LegacyKeyCase.LookupForms<TEntity>(sent.Keys);
        await ctx.PlanForEachArrayAsync(forms.Length, ct);
        // Most of what a connector sends again names the group its row is in, so only the ids are read first.
        var stored = await ctx.Set<TEntity>().AsNoTracking()
            .Where(e => e.LegacyId != null && forms.Contains(e.LegacyId))
            .Select(e => new { e.Id, e.LegacyId, e.DataSource, e.CorrelationId })
            .ToListAsync(ct);
        var joining = stored
            .Where(row => sent.TryGetValue(LegacyKeyCase.Stored<TEntity>(row.LegacyId!)!, out var record)
                && row.DataSource == record.DataSource && row.CorrelationId != record.CorrelationId)
            .Select(row => row.Id)
            .ToList();
        if (joining.Count == 0)
            return [];

        var joined = await ctx.Set<TEntity>().Where(e => joining.Contains(e.Id)).ToListAsync(ct);
        foreach (var row in joined)
            row.CorrelationId = sent[LegacyKeyCase.Stored<TEntity>(row.LegacyId!)!].CorrelationId;

        var left = TreatmentGroups.LeftBy(ctx, joined);
        var moved = TreatmentGroups.MovedAmong(ctx, joined);
        await ctx.SaveChangesAsync(ct);
        return [.. moved, .. await TreatmentGroups.MoveAsync(ctx, left, ct)];
    }

    /// <summary>
    /// Applies each record to the live row carrying its legacy id, the last record winning for a
    /// legacy id repeated in the batch, and returns the rest for the insert path. Persists the
    /// updates before returning, as <see cref="SplitUpsertsAsync"/> does, so the insert loop cannot
    /// lose them.
    /// </summary>
    /// <remarks>
    /// A re-send that resolved no device keeps the row's links (<see cref="SettleDeviceLinks"/>).
    /// A row the history clamp hides keeps its correlation id, and so does one whose record comes
    /// with none (<see cref="KeepCorrelationId"/>).
    /// A row keeps its sync key unless the match claims it (<see cref="StoredDataSourceExtensions"/>), and a
    /// claimed row keeps it too when another row holds the new one (<see cref="KeepSyncKeysHeldElsewhereAsync"/>).
    /// </remarks>
    private async Task<UpsertSplit> SplitLegacyIdUpdatesAsync(
        NocturneDbContext ctx, List<TModel> records, CancellationToken ct)
    {
        var lastByLegacyId = new Dictionary<string, TModel>(StringComparer.Ordinal);
        foreach (var record in records.Where(r => !string.IsNullOrEmpty(r.LegacyId)))
            lastByLegacyId[record.LegacyId!] = record;

        var storedByLegacyId = new Dictionary<string, TEntity>(StringComparer.Ordinal);
        HashSet<TEntity> hidden = [];
        if (lastByLegacyId.Count > 0)
        {
            var legacyIds = LegacyKeyCase.LookupForms<TEntity>(lastByLegacyId.Keys);
            var stored = await ctx.WriteWithHistoryClampLiftedAsync(
                token => ctx.Set<TEntity>()
                    .Where(e => e.LegacyId != null && legacyIds.Contains(e.LegacyId))
                    .ToListAsync(token),
                ct);
            foreach (var entity in stored)
                storedByLegacyId.TryAdd(entity.LegacyId!, entity);
            hidden = await HiddenAsync(ctx, stored, ct);
        }

        var toInsert = new List<TEntity>();
        var split = UpsertSplit.Empty(toInsert);
        var applied = new List<(TEntity Entity, TModel Before, TEntity? Sent, (string?, string?) StoredSyncKey)>();
        foreach (var record in records)
        {
            if (string.IsNullOrEmpty(record.LegacyId))
            {
                toInsert.Add(ToEntity(record));
                continue;
            }

            if (!ReferenceEquals(lastByLegacyId[record.LegacyId], record))
                continue;

            if (!storedByLegacyId.TryGetValue(record.LegacyId, out var entity) || !UpdatesStored(entity, record))
            {
                toInsert.Add(ToEntity(record));
                continue;
            }

            var sent = hidden.Contains(entity) ? ToEntity(record) : null;
            record.Id = entity.Id;
            var before = ToDomain(entity);
            var storedCorrelationId = entity.CorrelationId;
            var storedDeviceLinks = DeviceLinks.Of(entity);
            var storedSyncKey = (entity.DataSource, (entity as ISyncDedupable)?.SyncIdentifier);
            WriteOnto(entity, () => entity.UpsertKeepingSyncKey(() => ApplyUpdate(entity, record)));
            SettleDeviceLinks(entity, storedDeviceLinks);
            if (sent is not null || entity.CorrelationId is null)
                KeepCorrelationId(entity, storedCorrelationId);
            applied.Add((entity, before, sent, storedSyncKey));
        }

        await KeepSyncKeysHeldElsewhereAsync(ctx, [.. applied.Select(a => (a.Entity, a.StoredSyncKey))], ct);
        foreach (var (entity, before, sent, _) in applied)
        {
            if (sent is not null)
                RefuseMoveIntoWindow(ctx, entity);
            split.Classify(ctx, entity, before, sent);
        }

        await split.SaveAsync(ctx, ct);
        return split;
    }

    /// <summary>
    /// Puts back the stored sync key of each row in <paramref name="updated"/> that the write claimed for a
    /// (DataSource, SyncIdentifier) another live row holds, or an earlier row of the batch has taken. Only a row
    /// an upsert may claim can move (<see cref="StoredDataSourceExtensions.UpsertKeepingSyncKey(ISourcedEntity, Action)"/>).
    /// </summary>
    /// <remarks>
    /// The partial unique index on the sync key does not compare rows with no data source, as an older
    /// Nightscout import stored them, and compares a row an import labelled only with rows of the same label. So
    /// the imports can hold two copies of one uploader record (one sync identifier, two legacy ids), and a
    /// connector can hold a third. A connector that later re-sends two copies claims each for its own source by
    /// legacy id, and the second would break the index and the whole batch. A key the batch moves a row off
    /// still counts as held: the save orders its updates freely, and a key put back has then no other taker.
    /// </remarks>
    private static async Task KeepSyncKeysHeldElsewhereAsync(
        NocturneDbContext ctx,
        IReadOnlyList<(TEntity Entity, (string? DataSource, string? SyncIdentifier) Stored)> updated,
        CancellationToken ct)
    {
        var moved = updated
            .Where(u => u.Entity is ISyncDedupable keyed
                        && keyed.SyncKey() is { } key
                        && key != SoftDeleteDedupExtensions.SyncKey(u.Stored.DataSource, u.Stored.SyncIdentifier))
            .ToList();
        if (moved.Count == 0)
            return;

        var sources = moved.Select(m => m.Entity.DataSource!).Distinct().ToList();
        var syncIds = moved.Select(m => ((ISyncDedupable)m.Entity).SyncIdentifier!).Distinct().ToList();
        var holders = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.Set<TEntity>().AsNoTracking()
                .Where(e => sources.Contains(e.DataSource!)
                            && syncIds.Contains(EF.Property<string>(e, nameof(ISyncDedupable.SyncIdentifier))))
                .Select(e => new
                {
                    e.Id,
                    e.DataSource,
                    SyncIdentifier = EF.Property<string?>(e, nameof(ISyncDedupable.SyncIdentifier)),
                })
                .ToListAsync(token),
            ct);

        var heldBy = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var holder in holders)
            heldBy.TryAdd(SoftDeleteDedupExtensions.SyncKey(holder.DataSource, holder.SyncIdentifier)!, holder.Id);

        foreach (var (entity, stored) in moved)
        {
            var keyed = (ISyncDedupable)entity;
            if (heldBy.TryAdd(keyed.SyncKey()!, entity.Id))
                continue;
            entity.DataSource = stored.DataSource;
            keyed.SyncIdentifier = stored.SyncIdentifier;
        }
    }

    /// <summary>
    /// <see cref="IMovableRecordRepository{T}.MoveHereAsync"/>, which only the readings' repositories declare, and a
    /// food log's move to its held form (<see cref="ICarbIntakeRepository.HoldFoodLogAsync"/>).
    /// </summary>
    /// <remarks>
    /// Every row moved from is locked first, after the stream lock when either type is glucose
    /// (<see cref="GlucoseStreamFlags"/>), so a person's delete of one is seen here or waits and finds it retired. The
    /// reading is written before they are retired, since a write that stores nothing retires nothing. It is then
    /// stamped no earlier than they are: a history client that is sent both must read the reading last.
    /// </remarks>
    public virtual async Task<BulkWrite<TModel>> MoveHereAsync(
        TModel record, IReadOnlyList<IRecordRetirement> from, WriteOrigin origin, CancellationToken ct = default)
    {
        using var live = LiveWriteScope.Open(origin == WriteOrigin.Live);
        using var untold = UntoldGroups.Watch(origin);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        List<RecordRetirement> retiring = [.. from.Cast<RecordRetirement>()];
        var flips = new StreamFlips();
        var retiredAny = false;
        var upserts = await ctx.ExecuteInTransactionJudgedByCommitAsync<UpsertSplit?>(
            async token =>
            {
                retiredAny = false;
                await BeginBulkWriteAsync(ctx, token);
                foreach (var row in retiring)
                {
                    if (!await row.LockAsync(ctx, token))
                        return null;
                }

                var split = await WriteRowsAsync(ctx, [record], updateByLegacyId: true, replaced: [], flips, dropped: [], token);
                List<TEntity> written = [.. split.UpdatedInPlace, .. split.Unchanged, .. split.ToInsert];
                if (written.Count > 0)
                {
                    foreach (var row in retiring)
                    {
                        if (await row.RetireAsync(ctx, token) is not { } retiredAt)
                            continue;
                        retiredAny = true;
                        await StampNoEarlierAsync(ctx, written, retiredAt, token);
                    }
                }

                return split;
            },
            standsWithoutCheck: _ => false,
            ct: ct);

        if (upserts is not { } stored)
            return new BulkWrite<TModel>([], skippedDeleted: 1);

        // Committed: a client told of a retirement is told of the reading, whatever fails between or cancels.
        ExceptionDispatchInfo? failed = null;
        foreach (var row in retiring)
        {
            try
            {
                await row.AnnounceAsync(origin, CancellationToken.None);
            }
            catch (Exception ex)
            {
                failed ??= ExceptionDispatchInfo.Capture(ex);
            }
        }

        var written = await AnnounceMovedAsync(ctx, stored, flips, retiredAny, origin);
        if (failed is not null)
        {
            CommittedWrite.Attach(failed.SourceException, written);
            failed.Throw();
        }

        return written;
    }

    /// <summary>
    /// Announces the reading of a move. One the write left as it was is announced as an update when a row was
    /// <paramref name="retired"/>: clients were just told to drop its id.
    /// </summary>
    private async Task<BulkWrite<TModel>> AnnounceMovedAsync(
        NocturneDbContext ctx, UpsertSplit upserts, StreamFlips flips, bool retired, WriteOrigin origin)
    {
        var written = await AnnounceAsync(ctx, upserts, flips, dropped: [], origin, CancellationToken.None);
        List<TEntity> silent = [.. upserts.Unchanged, .. upserts.UpdatedInPlace.Except(upserts.MateriallyChanged)];

        return await AnnouncingCommittedAsync(written, async () =>
        {
            if (retired && silent.Count > 0)
                await RaiseBroadcastAsync([], [.. silent.Select(e => Answered(upserts, e))], [], origin, CancellationToken.None, hidden: HiddenCopies(silent));
        });
    }

    private static async Task StampNoEarlierAsync(
        NocturneDbContext ctx, List<TEntity> written, DateTime stamp, CancellationToken ct)
    {
        foreach (var row in written.Where(e => e.SysUpdatedAt < stamp))
        {
            await ctx.WriteWithHistoryClampLiftedAsync(
                token => ctx.Set<TEntity>().Where(e => e.Id == row.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.SysUpdatedAt, stamp), token),
                ct);
            row.SysUpdatedAt = stamp;
        }
    }

    /// <inheritdoc cref="IMovableRecordRepository{T}.Retirement"/>
    public IRecordRetirement Retirement(Guid id) => Retirement(id, "entry_type_changed");

    /// <summary>The retirement of the row <paramref name="id"/>, audited as a delete for <paramref name="scope"/>.</summary>
    private protected RecordRetirement Retirement(Guid id, string scope) => new RowRetirement(this, id, scope);

    private sealed class RowRetirement(V4RepositoryBase<TModel, TEntity> repository, Guid id, string scope) : RecordRetirement
    {
        private AuditedSoftDeleteResult<TEntity>? _retired;

        public override async Task<bool> LockAsync(NocturneDbContext ctx, CancellationToken ct)
        {
            _retired = null;
            await repository.BeginBulkWriteAsync(ctx, ct);
            var rows = ctx.Set<TEntity>().IncludingDeleted().Where(e => e.Id == id);
            if (ctx.Database.IsNpgsql())
            {
                var table = SqlIdentifier.Require(ctx.Model.FindEntityType(typeof(TEntity))!.GetTableName()!, nameof(TEntity));
                await ctx.Database.ExecuteSqlRawAsync(
                    "SELECT 1 FROM " + table + " WHERE tenant_id = {0} AND id = {1} FOR UPDATE", [ctx.TenantId, id], ct);
            }

            return !await rows.AnyAsync(
                e => e.DeletedAt != null && EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), ct);
        }

        /// <remarks>
        /// The audit context is left out, which makes the delete the system's whoever's edit moved the record: the
        /// write in its new place is the edit's trail.
        /// </remarks>
        public override async Task<DateTime?> RetireAsync(NocturneDbContext ctx, CancellationToken ct)
        {
            var row = ctx.Set<TEntity>().Where(e => e.Id == id);
            var result = await ctx.AuditedSoftDeleteWithEntitiesAsync(row, auditContext: null, scope, DuplicateDelete.PromoteSurvivor, ct);
            if (result.Count == 0)
                return null;

            _retired = result;
            var deleted = ctx.Set<TEntity>().IncludingDeleted().Where(e => e.Id == id);
            if (typeof(IMovedRow).IsAssignableFrom(typeof(TEntity)))
                await deleted.ExecuteUpdateAsync(s => s.SetProperty(e => EF.Property<bool>(e, nameof(IMovedRow.Moved)), true), ct);
            return await deleted.Select(e => e.SysUpdatedAt).SingleAsync(ct);
        }

        public override Task AnnounceAsync(WriteOrigin origin, CancellationToken ct) =>
            _retired is { } retired ? repository.BroadcastDeleteAsync(retired, origin, ct) : Task.CompletedTask;
    }
}
