using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// Keeps every <see cref="SitePlacement"/> in step with the record that placed it and with the device events and
/// tracker runs that end it, in the transaction of each change to one of them.
/// </summary>
/// <remarks>
/// <para>
/// A placement is a part of its source: it is deleted, restored and moved in time with it, and goes to the copy that
/// stands for the source when that becomes a duplicate. Its end is worked out from the events themselves
/// (<see cref="SiteWear"/>) and not from the change that ran the settlement, so an event that is deleted, moved or
/// imported late gives the same end as one that was there from the start.
/// </para>
/// <para>
/// The changes reach it at the places every write goes through: a save (<see cref="Read"/>), the statements of a bulk
/// delete, of an array insert and of a moved duplicate flag (<see cref="AfterRowsChangedAsync"/>), and a run ended or
/// reopened by statement (<see cref="AfterRunEndChangedAsync"/>). A row that is erased takes its placement with it by foreign key.
/// </para>
/// <para>
/// A settlement holds the tenant's lock to its commit, so two events saved at once are both seen by the one that comes
/// second. It is taken after the locks on duplicate links; a restore or a link that takes more of those afterwards
/// can meet another in a deadlock, which PostgreSQL breaks and the transaction retries. A tenant with no
/// placements takes no lock and reads one row.
/// </para>
/// <para>
/// It runs with the history clamp lifted (<see cref="HistoryClampLiftExtensions"/>): a sensor worn for days was placed
/// before a clamped writer's window, and the event they add still ends it. Nothing it reads or works out is answered
/// to them: a repository answers from a read of its own.
/// </para>
/// </remarks>
internal static class SitePlacementSettlement
{
    internal const int LockClass = 0x5349_5445;

    /// <summary>What a save changes that placements follow.</summary>
    internal sealed class Changes
    {
        /// <summary>The rows a write gave a site, or whose own time, kind, device or deletion it changes.</summary>
        public Dictionary<Type, HashSet<Guid>> Sources { get; } = [];

        /// <summary>When each source that the save restores was deleted.</summary>
        public Dictionary<Guid, DateTime> Restored { get; } = [];

        /// <summary>The site each write gave its record, held here since the row loses it once it is stored.</summary>
        public List<(V4TimeSeriesEntityBase Row, InlineSite Site)> Given { get; } = [];

        public HashSet<Guid> Runs { get; } = [];

        /// <summary>
        /// The registered devices whose sensors have a known life now and had none. One whose known life changed is not
        /// among them: its earlier sensors ended by the life of the model it was then.
        /// </summary>
        public HashSet<Guid> Models { get; } = [];

        /// <summary>From when on the ends of each kind have to be worked out again.</summary>
        public Dictionary<SitePlacementKind, DateTime> From { get; } = [];

        public bool Any => Sources.Count > 0 || Given.Count > 0 || Runs.Count > 0 || Models.Count > 0 || From.Count > 0;

        public void Source(Type type, Guid id) =>
            (Sources.TryGetValue(type, out var ids) ? ids : Sources[type] = []).Add(id);

        public void SettleFrom(SitePlacementKind kind, DateTime at)
        {
            if (kind != SitePlacementKind.Injection && (!From.TryGetValue(kind, out var from) || at < from))
                From[kind] = at;
        }

        public void SettleFrom(DeviceEventType type, DateTime at)
        {
            if (SiteEvents.Of(type) is { } of)
                SettleFrom(of.Kind, at);
        }
    }

    /// <summary>The changes in a save about to run that placements follow, or null when there are none.</summary>
    public static Changes? Read(IEnumerable<EntityEntry> entries)
    {
        var changes = new Changes();
        foreach (var entry in entries)
        {
            switch (entry.Entity)
            {
                case DeviceEventEntity deviceEvent:
                    ReadSource(entry, deviceEvent, changes,
                        nameof(DeviceEventEntity.EventType), nameof(DeviceEventEntity.InferenceHidden), nameof(DeviceEventEntity.IsDuplicate));
                    if (entry.State is EntityState.Unchanged || !Touches(entry, deviceEvent, changes))
                        break;
                    changes.SettleFrom(DeviceEventMapper.EventTypeOf(deviceEvent.EventType), deviceEvent.Timestamp);
                    if (entry.State is not EntityState.Added)
                        changes.SettleFrom(
                            DeviceEventMapper.EventTypeOf(Original<string>(entry, nameof(DeviceEventEntity.EventType))),
                            Original<DateTime>(entry, nameof(DeviceEventEntity.Timestamp)));
                    break;
                case BolusEntity bolus:
                    ReadSource(entry, bolus, changes, nameof(BolusEntity.IsDuplicate));
                    break;
                case BasalInjectionEntity injection:
                    ReadSource(entry, injection, changes);
                    break;
                case TrackerInstanceEntity run when entry.State is EntityState.Added
                    || entry.State is EntityState.Modified && entry.Property(nameof(TrackerInstanceEntity.CompletedAt)).IsModified:
                    changes.Runs.Add(run.Id);
                    break;
                case PatientDeviceEntity device when entry.State is EntityState.Modified
                    && SensorLifeOf(Original<string?>(entry, nameof(PatientDeviceEntity.CatalogId))) is null
                    && SensorLifeOf(device.CatalogId) is not null:
                    changes.Models.Add(device.Id);
                    break;
                case SitePlacementEntity placement when entry.State is EntityState.Added or EntityState.Modified:
                    if (Enum.TryParse<SitePlacementKind>(placement.Kind, out var kind))
                    {
                        changes.SettleFrom(kind, placement.Timestamp);
                        if (entry.State is EntityState.Modified)
                            changes.SettleFrom(kind, Original<DateTime>(entry, nameof(SitePlacementEntity.Timestamp)));
                    }
                    break;
            }
        }

        return changes.Any ? changes : null;
    }

    private static bool Touches<T>(EntityEntry entry, T row, Changes changes) where T : V4TimeSeriesEntityBase =>
        entry.State is EntityState.Added || changes.Sources.TryGetValue(typeof(T), out var ids) && ids.Contains(row.Id);

    private static void ReadSource<T>(EntityEntry entry, T row, Changes changes, params ReadOnlySpan<string> also)
        where T : V4TimeSeriesEntityBase, ISiteSource
    {
        if (entry.State is not EntityState.Deleted and not EntityState.Detached && row.InlineSite is { } site)
            changes.Given.Add((row, site));
        if (entry.State is not EntityState.Modified)
            return;

        var moved = IsModified(nameof(V4TimeSeriesEntityBase.Timestamp))
            || IsModified(nameof(ISoftDeletable.DeletedAt))
            || IsModified(nameof(DeviceEventEntity.PatientDeviceId));
        foreach (var property in also)
            moved |= IsModified(property);
        if (!moved)
            return;

        changes.Source(typeof(T), row.Id);
        if (row.DeletedAt is null && Original<DateTime?>(entry, nameof(ISoftDeletable.DeletedAt)) is { } deletedAt)
            changes.Restored[row.Id] = deletedAt;

        bool IsModified(string property) => entry.Property(property).IsModified;
    }

    private static TValue Original<TValue>(EntityEntry entry, string property) => (TValue)entry.Property(property).OriginalValue!;

    /// <summary>
    /// Whether a save of <paramref name="changes"/> has placements to settle: it gives one a site, or writes one, or
    /// the tenant has some.
    /// </summary>
    public static async Task<bool> IsNeededAsync(NocturneDbContext db, Changes changes, CancellationToken ct) =>
        changes.Given.Count > 0
        || db.ChangeTracker.Entries<SitePlacementEntity>().Any(e => e.State is EntityState.Added)
        || await AnyAsync(db, ct);

    private static Task<bool> AnyAsync(NocturneDbContext db, CancellationToken ct) =>
        db.WriteWithHistoryClampLiftedAsync(
            token => db.SitePlacements.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).AnyAsync(token), ct);

    /// <summary>
    /// Settles the placements of <paramref name="ids"/>, rows of <typeparamref name="TEntity"/> that statements
    /// inserted, deleted or made or unmade a copy. Does nothing for a type that places nothing.
    /// </summary>
    public static Task AfterRowsChangedAsync<TEntity>(
        NocturneDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct) where TEntity : class =>
        AfterRowsChangedAsync(db, typeof(TEntity), ids, ct);

    /// <inheritdoc cref="AfterRowsChangedAsync{TEntity}"/>
    public static async Task AfterRowsChangedAsync(
        NocturneDbContext db, Type entity, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0 || !SourceTypes.Contains(entity) || !await AnyAsync(db, ct))
            return;

        var changes = new Changes();
        foreach (var id in ids)
            changes.Source(entity, id);
        await db.ExecuteInTransactionAsync(token => SettleAsync(db, changes, token), ct);
    }

    /// <summary>Settles the placement of the run <paramref name="runId"/>, which a statement ended or reopened.</summary>
    public static async Task AfterRunEndChangedAsync(NocturneDbContext db, Guid runId, CancellationToken ct)
    {
        if (!await AnyAsync(db, ct))
            return;

        var changes = new Changes();
        changes.Runs.Add(runId);
        await db.ExecuteInTransactionAsync(token => SettleAsync(db, changes, token), ct);
    }

    /// <summary>
    /// Settles every placement of the tenant, the ones stored before their sources were followed too. Returns how many
    /// it changed.
    /// </summary>
    /// <remarks>
    /// A placement with no source whose time no person set was placed by an event that has since been erased, which
    /// once left it behind. It is erased too.
    /// </remarks>
    public static Task<int> SettleAllAsync(NocturneDbContext db, CancellationToken ct) =>
        db.ExecuteInTransactionAsync(async token =>
        {
            var erased = await db.SitePlacements.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey])
                .Where(p => p.DeviceEventId == null && p.BolusId == null && p.BasalInjectionId == null && !p.PlacedAtSetByUser)
                .ExecuteDeleteAsync(token);
            var changes = new Changes();
            var stored = await db.SitePlacements.AsNoTracking()
                .Select(p => new { p.Kind, p.Timestamp, p.DeviceEventId, p.BolusId, p.BasalInjectionId })
                .ToListAsync(token);
            foreach (var placement in stored)
            {
                if (placement.DeviceEventId is { } deviceEvent)
                    changes.Source(typeof(DeviceEventEntity), deviceEvent);
                if (placement.BolusId is { } bolus)
                    changes.Source(typeof(BolusEntity), bolus);
                if (placement.BasalInjectionId is { } injection)
                    changes.Source(typeof(BasalInjectionEntity), injection);
                if (Enum.TryParse<SitePlacementKind>(placement.Kind, out var kind))
                    changes.SettleFrom(kind, placement.Timestamp);
            }

            return erased + (stored.Count == 0 ? 0 : await SettleAsync(db, changes, token));
        }, ct: ct);

    private static readonly HashSet<Type> SourceTypes = [typeof(DeviceEventEntity), typeof(BolusEntity), typeof(BasalInjectionEntity)];

    /// <summary>Settles what <paramref name="changes"/> touches, once they are written, in the open transaction.</summary>
    /// <returns>The number of placements written.</returns>
    public static async Task<int> SettleAsync(NocturneDbContext db, Changes changes, CancellationToken ct)
    {
        await db.LockForTransactionAsync(LockClass, db.TenantId, ct);
        await db.PlanForEachArrayAsync(changes.Sources.Values.Select(ids => ids.Count).DefaultIfEmpty().Max(), ct);
        return await db.WriteWithHistoryClampLiftedAsync(token => db.WithoutSiteSettlementAsync(async () =>
        {
            var tracked = db.ChangeTracker.Entries<SitePlacementEntity>().Select(e => e.Entity).ToHashSet<object>(ReferenceEqualityComparer.Instance);
            var written = await GiveAsync(db, changes, token);
            foreach (var (type, ids) in changes.Sources)
                written += await FollowSourcesAsync(db, type, [.. ids], changes, token);
            await ReadRunsAsync(db, changes, token);
            await ReadModelsAsync(db, changes, token);
            foreach (var (kind, from) in changes.From)
                written += await SettleEndsAsync(db, kind, from, token);

            foreach (var entry in db.ChangeTracker.Entries<SitePlacementEntity>().Where(e => !tracked.Contains(e.Entity)).ToList())
                entry.State = EntityState.Detached;
            return written;
        }), ct);
    }

    /// <summary>Stores the site each write gave its record.</summary>
    private static async Task<int> GiveAsync(NocturneDbContext db, Changes changes, CancellationToken ct)
    {
        List<Guid> touched = [];
        foreach (var (given, site) in changes.Given.DistinctBy(g => g.Row.Id))
        {
            ((ISiteSource)given).InlineSite = null;
            var kind = KindPlacedBy(given);
            if (kind is null || given.DeletedAt is not null)
                continue;

            var type = given.GetType();
            var id = given.Id;
            var placement = await PlacedBy(db.SitePlacements, type, [id]).FirstOrDefaultAsync(ct);
            if (placement is not null && site.OnlyIfNone)
                continue;

            var chosen = (placement is null ? default : SiteState.Of(SitePlacementMapper.ToDomainModel(placement)))
                .Chosen(site.Zone, site.Arrow);
            if (placement is null)
            {
                placement = new SitePlacementEntity
                {
                    Id = Guid.CreateVersion7(),
                    Timestamp = given.Timestamp,
                    RemovedAt = kind == SitePlacementKind.Injection ? given.Timestamp : null,
                    Device = given.Device,
                    App = given.App,
                    DataSource = given.DataSource,
                    UtcOffset = given.UtcOffset,
                    CorrelationId = given.CorrelationId,
                    PatientDeviceId = (given as IDeviceAttributedEntity)?.PatientDeviceId,
                };
                SetSource(placement, type, id);
                db.SitePlacements.Add(placement);
            }

            var entry = db.Entry(placement);
            Set(entry, nameof(SitePlacementEntity.Kind), kind.Value.ToString());
            Set(entry, nameof(SitePlacementEntity.BodySite), chosen.BodySite.ToString());
            Set(entry, nameof(SitePlacementEntity.RawBodySite), chosen.RawBodySite);
            Set(entry, nameof(SitePlacementEntity.Arrow), chosen.Arrow?.ToString());
            Set(entry, nameof(SitePlacementEntity.RawArrow), chosen.RawArrow);
            Set(entry, nameof(SitePlacementEntity.EditedByUser), placement.EditedByUser || db.AuditContext.IsPerson());
            if (entry.State is EntityState.Unchanged)
                continue;

            changes.SettleFrom(kind.Value, placement.Timestamp);
            if (type == typeof(DeviceEventEntity))
                touched.Add(id);
        }

        var written = await db.SaveChangesAsync(ct);
        await TouchAsync(db, touched, ct);
        return written;
    }

    private static SitePlacementKind? KindPlacedBy(V4TimeSeriesEntityBase source) => source is DeviceEventEntity deviceEvent
        ? SiteEvents.KindInsertedBy(DeviceEventMapper.EventTypeOf(deviceEvent.EventType))
        : SitePlacementKind.Injection;

    private sealed record Source(
        Guid Id, DateTime Timestamp, DateTime? DeletedAt, bool IsDuplicate, Guid? PatientDeviceId, SitePlacementKind? Kind);

    private static async Task<int> FollowSourcesAsync(
        NocturneDbContext db, Type type, Guid[] ids, Changes changes, CancellationToken ct)
    {
        var written = 0;
        foreach (var chunk in ids.Chunk(1000))
        {
            var sources = (await SourcesAsync(db, type, chunk, changes, ct)).ToDictionary(s => s.Id);
            var placements = (await PlacedBy(db.SitePlacements.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]), type, chunk).ToListAsync(ct))
                .Where(p => sources.TryGetValue(SourceOf(p, type), out var source)
                    && (p.DeletedAt is null || p.DeletedAt == source.DeletedAt
                        || changes.Restored.TryGetValue(source.Id, out var deletedAt) && p.DeletedAt == deletedAt))
                .ToList();
            if (placements.Count == 0)
                continue;

            var copied = placements.Select(p => sources[SourceOf(p, type)]).Where(s => s.IsDuplicate || s.DeletedAt is not null).Select(s => s.Id).Distinct().ToArray();
            var standsFor = await PrimariesAsync(db, type, copied, ct);
            var taken = placements.Where(p => p is { TakenOver: true, DeletedAt: null }).ToList();
            foreach (var placement in taken)
            {
                var source = sources[SourceOf(placement, type)];
                if (source is { DeletedAt: null, IsDuplicate: false } && source.Kind?.ToString() == placement.Kind)
                    continue;

                await GiveUpAsync(db, placement, changes, ct);
            }

            written += await db.SaveChangesAsync(ct);
            foreach (var placement in placements.Except(taken))
            {
                var source = sources[SourceOf(placement, type)];
                if (standsFor.TryGetValue(source.Id, out var primary))
                {
                    written += await MoveAsync(db, placement, type, primary, changes, ct);
                    continue;
                }

                var entry = db.Entry(placement);
                Follow(db, entry, placement, source, changes);
                if (source.DeletedAt is null && placement.DeletedAt is not null
                    && !await PlacedBy(db.SitePlacements, type, [source.Id]).AnyAsync(ct))
                    Set(entry, nameof(ISoftDeletable.DeletedAt), null);
                if (entry.State is EntityState.Modified)
                    changes.SettleFrom(Enum.Parse<SitePlacementKind>(placement.Kind), placement.Timestamp);
            }

            written += await db.SaveChangesAsync(ct);
        }

        return written;
    }

    /// <summary>
    /// Takes from <paramref name="placement"/> the change that took it over, which is gone, stood for by another record
    /// or not about it any more. A person recorded it for no change, so it stays as they recorded it, and the ends
    /// worked out next say which change takes it now.
    /// </summary>
    private static async Task GiveUpAsync(NocturneDbContext db, SitePlacementEntity placement, Changes changes, CancellationToken ct)
    {
        var entry = db.Entry(placement);
        changes.SettleFrom(Enum.Parse<SitePlacementKind>(placement.Kind), placement.Timestamp);
        if ((await RunsStartedByAsync(db, placement.Kind, [placement.DeviceEventId!.Value], ct)).ContainsValue(placement.TrackerInstanceId ?? Guid.Empty))
            Set(entry, nameof(SitePlacementEntity.TrackerInstanceId), null);
        Set(entry, nameof(SitePlacementEntity.DeviceEventId), null);
        Set(entry, nameof(SitePlacementEntity.TakenOver), false);
    }

    /// <summary>Gives a placement the deletion, kind, device and, unless a person set it, the time of its source.</summary>
    private static void Follow(
        NocturneDbContext db, EntityEntry entry, SitePlacementEntity placement, Source source, Changes changes)
    {
        if (source.DeletedAt is { } deletedAt)
        {
            Set(entry, nameof(ISoftDeletable.DeletedAt), deletedAt);
            return;
        }

        if (source.Kind is not { } kind)
        {
            Set(entry, nameof(ISoftDeletable.DeletedAt), placement.DeletedAt ?? db.NowAtStoredPrecision());
            return;
        }

        if (placement.Kind != kind.ToString() && Enum.TryParse<SitePlacementKind>(placement.Kind, out var before))
        {
            changes.SettleFrom(before, placement.Timestamp);
            Set(entry, nameof(SitePlacementEntity.Kind), kind.ToString());
        }

        if (source.PatientDeviceId is { } device)
            Set(entry, nameof(SitePlacementEntity.PatientDeviceId), device);
        if (!placement.PlacedAtSetByUser && placement.Timestamp != source.Timestamp)
        {
            changes.SettleFrom(kind, placement.Timestamp);
            Set(entry, nameof(SitePlacementEntity.Timestamp), source.Timestamp);
        }

        if (kind == SitePlacementKind.Injection)
            Set(entry, nameof(SitePlacementEntity.RemovedAt), placement.Timestamp);
    }

    /// <summary>
    /// Moves <paramref name="placement"/> to <paramref name="primary"/>, the record that stands for its source now.
    /// Of two placements the one a person edited stays, else the primary's own, and the other is deleted. One the
    /// primary only took over was not recorded for this change, so it is given up.
    /// </summary>
    private static async Task<int> MoveAsync(
        NocturneDbContext db, SitePlacementEntity placement, Type type, Source primary, Changes changes, CancellationToken ct)
    {
        var held = await PlacedBy(db.SitePlacements, type, [primary.Id]).FirstOrDefaultAsync(ct);
        if (held is { TakenOver: true } && placement.DeletedAt is null)
        {
            await GiveUpAsync(db, held, changes, ct);
            await db.SaveChangesAsync(ct);
            held = null;
        }

        var entry = db.Entry(placement);
        var now = db.NowAtStoredPrecision();
        if (held is not null && (held.EditedByUser || !placement.EditedByUser))
        {
            if (placement.DeletedAt is not null)
                return 0;
            Set(entry, nameof(ISoftDeletable.DeletedAt), now);
        }
        else
        {
            if (held is not null)
            {
                Set(db.Entry(held), nameof(ISoftDeletable.DeletedAt), now);
                await db.SaveChangesAsync(ct);
            }

            Set(entry, SourceProperty(type), primary.Id);
            Set(entry, nameof(ISoftDeletable.DeletedAt), null);
            Follow(db, entry, placement, primary, changes);
        }

        changes.SettleFrom(Enum.Parse<SitePlacementKind>(placement.Kind), placement.Timestamp);
        var written = await db.SaveChangesAsync(ct);
        if (type == typeof(DeviceEventEntity))
            await TouchAsync(db, [primary.Id], ct);
        return written;
    }

    /// <summary>The live record that stands for each of <paramref name="ids"/>, copies or deleted records, when another does.</summary>
    private static async Task<Dictionary<Guid, Source>> PrimariesAsync(
        NocturneDbContext db, Type type, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0 || DuplicateGroupPrimaries.RecordTypeOf(type) is not { } recordType)
            return [];

        var links = await DuplicateGroupPrimaries.GroupLinksAsync(db, recordType, ids, ct);
        var primaryOf = links.Where(l => l.IsPrimary).ToLookup(l => l.CanonicalId, l => l.RecordId);
        Guid[] primaries = [.. links.Where(l => l.IsPrimary).Select(l => l.RecordId).Distinct()];
        var live = (await SourcesAsync(db, type, primaries, changes: null, ct))
            .Where(s => s.DeletedAt is null && s.Kind is not null).ToDictionary(s => s.Id);

        var result = new Dictionary<Guid, Source>();
        foreach (var link in links.Where(l => ids.Contains(l.RecordId)))
        {
            foreach (var primary in primaryOf[link.CanonicalId])
            {
                if (primary != link.RecordId && live.TryGetValue(primary, out var source))
                    result.TryAdd(link.RecordId, source);
            }
        }

        return result;
    }

    /// <summary>
    /// The rows <paramref name="ids"/> of a source table, deleted ones and copies too. Given <paramref name="changes"/>,
    /// it also marks the kinds the device events among them are about as to be settled from their time on.
    /// </summary>
    private static async Task<List<Source>> SourcesAsync(
        NocturneDbContext db, Type type, Guid[] ids, Changes? changes, CancellationToken ct)
    {
        if (type == typeof(DeviceEventEntity))
        {
            var events = await db.DeviceEvents
                .IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey, NocturneDbContext.InferredSensorSessionFilterKey])
                .Where(e => ids.Contains(e.Id))
                .Select(e => new { e.Id, e.Timestamp, e.DeletedAt, e.IsDuplicate, e.PatientDeviceId, e.EventType })
                .ToListAsync(ct);
            return [.. events.Select(e =>
            {
                var eventType = DeviceEventMapper.EventTypeOf(e.EventType);
                changes?.SettleFrom(eventType, e.Timestamp);
                return new Source(e.Id, e.Timestamp, e.DeletedAt, e.IsDuplicate, e.PatientDeviceId, SiteEvents.KindInsertedBy(eventType));
            })];
        }

        return type == typeof(BolusEntity)
            ? await db.Boluses.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).Where(e => ids.Contains(e.Id))
                .Select(e => new Source(e.Id, e.Timestamp, e.DeletedAt, e.IsDuplicate, e.PatientDeviceId, SitePlacementKind.Injection))
                .ToListAsync(ct)
            : await db.BasalInjections.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).Where(e => ids.Contains(e.Id))
                .Select(e => new Source(e.Id, e.Timestamp, e.DeletedAt, false, e.PatientDeviceId, SitePlacementKind.Injection))
                .ToListAsync(ct);
    }

    /// <summary>
    /// Links the placements of the events that started <see cref="Changes.Runs"/> to them, and marks the kinds of the
    /// placements of those runs as to be settled.
    /// </summary>
    private static async Task ReadRunsAsync(NocturneDbContext db, Changes changes, CancellationToken ct)
    {
        if (changes.Runs.Count == 0)
            return;

        Guid[] runs = [.. changes.Runs];
        var startedBy = (await db.TrackerInstances.AsNoTracking()
                .Where(r => runs.Contains(r.Id) && r.StartTreatmentId != null)
                .Select(r => r.StartTreatmentId!).ToListAsync(ct))
            .Select(id => Guid.TryParse(id, out var deviceEvent) ? deviceEvent : (Guid?)null).OfType<Guid>().ToArray();
        var placements = await db.SitePlacements.AsNoTracking()
            .Where(p => p.TrackerInstanceId != null && runs.Contains(p.TrackerInstanceId.Value)
                || p.DeviceEventId != null && startedBy.Contains(p.DeviceEventId.Value))
            .Select(p => new { p.Kind, p.Timestamp }).ToListAsync(ct);
        foreach (var placement in placements)
        {
            if (Enum.TryParse<SitePlacementKind>(placement.Kind, out var kind))
                changes.SettleFrom(kind, placement.Timestamp);
        }
    }

    private static async Task<int> SettleEndsAsync(
        NocturneDbContext db, SitePlacementKind kind, DateTime from, CancellationToken ct)
    {
        var name = kind.ToString();
        var written = 0;
        from -= SiteWear.SameChange;
        var rows = await db.SitePlacements
            .Where(p => p.Kind == name && (p.RemovedAt == null || p.RemovedAt >= from || p.Timestamp >= from))
            .ToListAsync(ct);
        if (rows.Count == 0)
            return 0;

        string[] types = [.. SiteEvents.About(kind).Select(t => t.ToString())];
        var since = from - SiteWear.LeadIn;
        var events = await db.DeviceEvents.AsNoTracking()
            .Where(e => types.Contains(e.EventType) && e.Timestamp >= since && !e.IsDuplicate)
            .Select(e => new { e.Id, e.Timestamp, e.EventType, e.PatientDeviceId })
            .ToListAsync(ct);
        Guid[] eventIds = [.. events.Select(e => e.Id)];
        await db.PlanForEachArrayAsync(eventIds.Length, ct);
        var placing = (await db.SitePlacements.AsNoTracking()
            .Where(p => p.DeviceEventId != null && eventIds.Contains(p.DeviceEventId.Value))
            .Select(p => p.DeviceEventId!.Value).ToListAsync(ct)).ToHashSet();
        var lives = await SensorLivesAsync(db, kind, [.. rows.Select(r => r.PatientDeviceId), .. events.Select(e => e.PatientDeviceId)], ct);
        var runOf = await RunsStartedByAsync(db, name, [.. eventIds.Union(rows.Select(r => r.DeviceEventId).OfType<Guid>())], ct);
        LinkRuns(db, rows, runOf);
        bool HasRunOfTaker(SitePlacementEntity row) =>
            row is { TakenOver: true, TrackerInstanceId: { } run, DeviceEventId: { } taker } && runOf.TryGetValue(taker, out var started) && run == started;
        var endedRuns = await RunsEndedByHandAsync(db, [.. runOf.Values.Union(rows.Select(r => r.TrackerInstanceId).OfType<Guid>())], ct);
        DateTime? EndOf(Guid? run) => run is { } id && endedRuns.TryGetValue(id, out var endedAt) ? endedAt : null;

        var worn = rows.Select(r => new WornSite
        {
            Id = r.Id,
            PlacedAt = r.Timestamp,
            PatientDeviceId = r.PatientDeviceId,
            DeviceEventId = r.DeviceEventId,
            TakenOver = r.TakenOver,
            RemovedAt = r.RemovedAt,
            EndSetByUser = r.RemovedAtSetByUser,
            ClosedByDeviceEventId = r.ClosedByDeviceEventId,
            HasRun = r.TrackerInstanceId is not null && !HasRunOfTaker(r),
            RunEndedAt = EndOf(r.TrackerInstanceId),
        }).ToList();
        SiteWear.Settle(
            worn, events.Select(e => new SiteWearEvent(e.Id, e.Timestamp, DeviceEventMapper.EventTypeOf(e.EventType), e.PatientDeviceId)),
            from, placing, change => runOf.TryGetValue(change, out var run) ? EndOf(run) : null, device => device is { } id && lives.TryGetValue(id, out var life) ? life : null);

        List<Guid> touched = [];
        var moved = rows.Zip(worn).Where(p => p.First.DeviceEventId != p.Second.DeviceEventId).ToList();
        foreach (var (row, site) in moved)
        {
            touched.AddRange(new[] { row.DeviceEventId, site.DeviceEventId }.OfType<Guid>());
            var entry = db.Entry(row);
            if (HasRunOfTaker(row))
                Set(entry, nameof(SitePlacementEntity.TrackerInstanceId), null);
            Set(entry, nameof(SitePlacementEntity.DeviceEventId), null);
        }

        // An event has one live placement at a time, and one save cannot order two placements that swap events.
        if (moved.Count > 0)
            written += await db.SaveChangesAsync(ct);

        foreach (var (row, site) in rows.Zip(worn))
        {
            var entry = db.Entry(row);
            Set(entry, nameof(SitePlacementEntity.DeviceEventId), site.DeviceEventId);
            Set(entry, nameof(SitePlacementEntity.TakenOver), site.TakenOver);
            Set(entry, nameof(SitePlacementEntity.RemovedAt), site.RemovedAt);
            Set(entry, nameof(SitePlacementEntity.ClosedByDeviceEventId), site.ClosedByDeviceEventId);
        }

        // A change that took a placement over may have started a run, which the placement belongs to from now on.
        LinkRuns(db, rows, runOf);
        written += await db.SaveChangesAsync(ct);
        await TouchAsync(db, touched, ct);
        return written;
    }

    /// <summary>
    /// Works out the ends again from the oldest open sensor that a start of one of these devices can end: its own, or one
    /// with no device, which has the life of the device of the start.
    /// </summary>
    private static async Task ReadModelsAsync(NocturneDbContext db, Changes changes, CancellationToken ct)
    {
        if (changes.Models.Count == 0)
            return;

        var open = await db.SitePlacements
            .Where(p => p.Kind == nameof(SitePlacementKind.Sensor) && p.RemovedAt == null
                && (p.PatientDeviceId == null || changes.Models.Contains(p.PatientDeviceId.Value)))
            .MinAsync(p => (DateTime?)p.Timestamp, ct);
        if (open is { } from)
            changes.SettleFrom(SitePlacementKind.Sensor, from);
    }

    /// <summary>The rated life of the sensors of each device with its grace period, where the catalog gives one.</summary>
    private static async Task<Dictionary<Guid, TimeSpan>> SensorLivesAsync(
        NocturneDbContext db, SitePlacementKind kind, IEnumerable<Guid?> devices, CancellationToken ct)
    {
        Guid[] ids = [.. devices.OfType<Guid>().Distinct()];
        if (kind != SitePlacementKind.Sensor || ids.Length == 0)
            return [];

        var catalogIds = await db.PatientDevices.AsNoTracking()
            .IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey])
            .Where(d => ids.Contains(d.Id) && d.CatalogId != null)
            .Select(d => new { d.Id, d.CatalogId })
            .ToListAsync(ct);
        return catalogIds
            .Select(d => (d.Id, Life: SensorLifeOf(d.CatalogId)))
            .Where(d => d.Life is not null)
            .ToDictionary(d => d.Id, d => d.Life!.Value);
    }

    private static TimeSpan? SensorLifeOf(string? catalogId) => catalogId is not null && DeviceCatalog.GetById(catalogId)?.Cgm is { } cgm
        ? TimeSpan.FromDays(cgm.SensorDurationDays) + TimeSpan.FromHours(cgm.GraceHours ?? 0)
        : null;

    /// <summary>Gives each placement with no run the one its event started, of <paramref name="runOf"/>.</summary>
    private static void LinkRuns(NocturneDbContext db, IReadOnlyList<SitePlacementEntity> rows, Dictionary<Guid, Guid> runOf)
    {
        foreach (var row in rows)
        {
            if (row is { TrackerInstanceId: null, DeviceEventId: { } deviceEvent } && runOf.TryGetValue(deviceEvent, out var run))
                Set(db.Entry(row), nameof(SitePlacementEntity.TrackerInstanceId), run);
        }
    }

    /// <summary>
    /// The tracker run of <paramref name="kind"/> that each of <paramref name="events"/> started, or records the start of.
    /// </summary>
    private static async Task<Dictionary<Guid, Guid>> RunsStartedByAsync(
        NocturneDbContext db, string kind, Guid[] events, CancellationToken ct)
    {
        if (events.Length == 0)
            return [];

        string[] started = [.. events.Select(id => id.ToString())];
        var recorded = (await db.DeviceEvents.AsNoTracking()
                .IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey])
                .Where(e => events.Contains(e.Id) && e.DataSource == DataSources.Tracker)
                .Select(e => new { e.Id, e.DataSource, e.SyncIdentifier }).ToListAsync(ct))
            .Select(e => (e.Id, Run: TrackerStartEvent.RunStartedBy(e.DataSource, e.SyncIdentifier)))
            .Where(e => e.Run is not null).ToLookup(e => e.Run!.Value, e => e.Id);
        Guid[] byHand = [.. recorded.Select(r => r.Key)];
        var runs = await db.TrackerInstances.AsNoTracking()
            .Where(r => byHand.Contains(r.Id) || r.StartTreatmentId != null && started.Contains(r.StartTreatmentId))
            .Select(r => new { r.Id, r.StartTreatmentId, r.Definition.Category })
            .ToListAsync(ct);
        var asked = events.ToHashSet();
        var result = new Dictionary<Guid, Guid>();
        foreach (var run in runs.Where(r => SiteEvents.KindFollowedBy(r.Category)?.ToString() == kind).OrderBy(r => r.Id))
        {
            if (Guid.TryParse(run.StartTreatmentId, out var starter) && asked.Contains(starter))
                result.TryAdd(starter, run.Id);
            foreach (var record in recorded[run.Id])
                result.TryAdd(record, run.Id);
        }

        return result;
    }

    /// <summary>
    /// Keeps the ends that <paramref name="runs"/>, about to be deleted, gave their placements: a person said then that
    /// it came out, and no event says it again. The caller saves.
    /// </summary>
    public static async Task KeepEndsOfRunsAsync(
        NocturneDbContext db, IQueryable<TrackerInstanceEntity> runs, CancellationToken ct)
    {
        var ended = await db.SitePlacements
            .Where(p => p.ClosedByDeviceEventId == null && !p.RemovedAtSetByUser
                && runs.Any(r => r.Id == p.TrackerInstanceId && r.CompletedAt == p.RemovedAt))
            .ToListAsync(ct);
        foreach (var placement in ended)
            placement.RemovedAtSetByUser = true;
    }

    /// <summary>
    /// When each run a person ended was ended. A run that a device event ended names it, and that event ends the
    /// placement by itself, or leaves it when it says nothing about it.
    /// </summary>
    private static async Task<Dictionary<Guid, DateTime>> RunsEndedByHandAsync(
        NocturneDbContext db, Guid[] runs, CancellationToken ct) => runs.Length == 0
        ? []
        : (await db.TrackerInstances.AsNoTracking()
            .Where(r => runs.Contains(r.Id) && r.CompletedAt != null)
            .Select(r => new { r.Id, r.CompletedAt, r.CompleteTreatmentId }).ToListAsync(ct))
            .Where(r => !Guid.TryParse(r.CompleteTreatmentId, out _))
            .ToDictionary(r => r.Id, r => r.CompletedAt!.Value);

    /// <summary>Moves the update stamp of <paramref name="deviceEvents"/>, so a v3 history client is sent their new site.</summary>
    private static async Task TouchAsync(NocturneDbContext db, IReadOnlyCollection<Guid> deviceEvents, CancellationToken ct)
    {
        if (deviceEvents.Count == 0)
            return;

        var now = db.NowAtStoredPrecision();
        await db.DeviceEvents.Where(e => deviceEvents.Contains(e.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.SysUpdatedAt, now), ct);
    }

    /// <summary>The placements, deleted ones too, of the rows <paramref name="ids"/> of <paramref name="type"/>. An erase of a row takes its placement along.</summary>
    public static async Task<Guid[]> PlacementsOfAsync(NocturneDbContext db, Type type, Guid[] ids, CancellationToken ct) =>
        SourceTypes.Contains(type)
            ? await PlacedBy(db.SitePlacements.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]), type, ids).Select(p => p.Id).ToArrayAsync(ct)
            : [];

    private static IQueryable<SitePlacementEntity> PlacedBy(IQueryable<SitePlacementEntity> placements, Type type, Guid[] ids) =>
        type == typeof(DeviceEventEntity) ? placements.Where(p => p.DeviceEventId != null && ids.Contains(p.DeviceEventId.Value))
        : type == typeof(BolusEntity) ? placements.Where(p => p.BolusId != null && ids.Contains(p.BolusId.Value))
        : placements.Where(p => p.BasalInjectionId != null && ids.Contains(p.BasalInjectionId.Value));

    private static string SourceProperty(Type type) =>
        type == typeof(DeviceEventEntity) ? nameof(SitePlacementEntity.DeviceEventId)
        : type == typeof(BolusEntity) ? nameof(SitePlacementEntity.BolusId)
        : nameof(SitePlacementEntity.BasalInjectionId);

    private static Guid SourceOf(SitePlacementEntity placement, Type type) =>
        (type == typeof(DeviceEventEntity) ? placement.DeviceEventId
            : type == typeof(BolusEntity) ? placement.BolusId
            : placement.BasalInjectionId)!.Value;

    private static void SetSource(SitePlacementEntity placement, Type type, Guid id)
    {
        if (type == typeof(DeviceEventEntity))
            placement.DeviceEventId = id;
        else if (type == typeof(BolusEntity))
            placement.BolusId = id;
        else
            placement.BasalInjectionId = id;
    }

    /// <summary>Writes through the change tracker, which sees it whether or not the save detects changes.</summary>
    private static void Set(EntityEntry entry, string property, object? value)
    {
        if (!Equals(entry.Property(property).CurrentValue, value))
            entry.Property(property).CurrentValue = value;
    }
}
