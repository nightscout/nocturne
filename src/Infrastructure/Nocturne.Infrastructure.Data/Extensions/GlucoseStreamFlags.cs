using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The one writer of <see cref="SensorGlucoseEntity.IsSecondaryStream"/>: keeps it equal, on every
/// visible reading (live, not a duplicate), to whether <see cref="CanonicalGlucoseStream.Select"/> over
/// that reading's whole bucket drops it. A visible reading with no device of its own competes as the CGM a
/// hidden copy of it is attributed to (<see cref="AttributedAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// A bucket's winner depends on every visible reading in it, on the copies those hide, which can lie in the next
/// bucket (<see cref="WithBucketsOfShownCopiesAsync"/>), and on the tenant's CGM devices, so it is
/// recomputed in the transaction of every change to either: a reading written, moved, deleted or
/// restored, and a duplicate flag moved (<see cref="DuplicateGroupPrimaries.SetPrimariesAsync"/>). A
/// change too wide to recompute inline, a device change and an attribution back-stamp request the
/// tenant's history walk instead (<see cref="ISensorGlucoseRepository.RecomputeStreamsRequestedJob"/>, or
/// <see cref="ISensorGlucoseRepository.RecomputeStreamsRepairJob"/> for a repair), and a daily walk
/// (<see cref="ISensorGlucoseRepository.RecomputeStreamsJob"/>) repairs whatever a path missed.
/// </para>
/// <para>
/// A reading that becomes canonical (<see cref="SensorGlucoseEntity.IsSecondaryStream"/> true to false) has
/// its <c>SysUpdatedAt</c> stamped in the statement that flips it, so a modified-since reader is sent it.
/// An inline recompute, a requested walk and the daily walk stamp. A repair and the walk it requests write
/// the flag only, except a walk page that reads the tenant's requested walk as due or held, which stamps.
/// Nothing here pushes a realtime event: a caller on a path a person starts publishes the readings its
/// recompute made canonical. A reading that becomes secondary is never stamped. The stamp is the
/// database clock (<see cref="HistoryHorizon.StampAsync"/>), one per write, so a promotion and the rows
/// deleted beside it carry one clock.
/// </para>
/// <para>
/// Every recompute holds the tenant's stream lock (<see cref="LockAsync"/>) from before it reads the
/// buckets to commit: two writers of different streams into one bucket cannot see each other's
/// uncommitted rows, so without it both would keep their own readings. The order is dedup write lock,
/// stream lock, then readings and links. A write, the dedup link insert and merge, the audit repair
/// and the history walk take the stream lock before their first write to a reading or a glucose
/// link. A soft delete or a restore takes it only once its own rows are written (at its repoint's
/// lock on the links or its recompute), so a delete stalled on a row never holds up the tenant's
/// ingest; one too wide to recompute inline takes it never (<see cref="DeferIfWideAsync"/>). That
/// leaves one cycle: a stream-lock holder (a write, the walk page, a merge's or link insert's
/// derive, the audit repair) updates a reading a concurrent delete or restore holds, or links its
/// repoint then waits for. Locking a delete's links first, as the other record types do
/// (<see cref="DuplicateGroupPrimaries.LockGroupsOfAsync"/>), would only swap it for a cycle on the
/// links. PostgreSQL breaks it as a deadlock, and the retrying transaction it aborts runs again. A
/// deferred delete holds no stream lock to invert, so it locks its readings' groups' links before it
/// writes them: a repick holding a group that read one of its readings as live would otherwise wait
/// on that reading, unseen by the delete's repoint, and commit it as the group's primary after the
/// delete. A delete that recomputes inline meets that repick in the cycle above. A deleted or
/// duplicate row keeps whatever flag it had; it is recomputed when it becomes visible again. The
/// clamp is lifted (<see cref="HistoryClampLiftExtensions"/>): a clamped member's write reaches
/// buckets the clamp would show only in part.
/// </para>
/// </remarks>
internal static class GlucoseStreamFlags
{
    /// <summary>Rows a delete or restore recomputes inline; above it the tenant's history walk is requested.</summary>
    internal const int InlineRowLimit = DuplicateGroupPrimaries.SetPrimariesChunkSize;

    /// <summary>Rows the history walk reads per page.</summary>
    internal const int HistoryPageSize = 10_000;

    /// <summary>The readings a recompute made canonical and secondary, and the number of flags it changed.</summary>
    internal readonly record struct Flipped(int Changed, IReadOnlyList<Guid> Promoted, IReadOnlyList<Guid> Demoted)
    {
        public static Flipped None { get; } = new(0, [], []);
    }

    /// <summary>Ids one flag statement writes.</summary>
    private const int WriteChunkSize = 10_000;

    /// <summary>Buckets apart two touched buckets may be and still be read in one range.</summary>
    private const int MaxRunBucketGap = 12;

    internal const int StreamLockClass = 0x4753_5452;

    private static readonly long BucketTicks = CanonicalGlucoseStream.BucketSize.Ticks;

    /// <summary>Whether <see cref="WithoutStamping"/> is open.</summary>
    private static readonly AsyncLocal<bool> Unstamped = new();

    /// <summary>The context whose stream flags <see cref="DeferIfWideAsync"/> handed to the walk.</summary>
    private static readonly AsyncLocal<NocturneDbContext?> Deferred = new();

    /// <summary>
    /// For a delete or restore of more than <see cref="InlineRowLimit"/> readings: requests the
    /// tenant's history walk in the caller's transaction and, until the result is disposed, makes this
    /// context's stream locks and recomputes do nothing, so the repoint's chunks neither recompute
    /// work the walk redoes nor hold the tenant's ingest behind the stream lock. Null otherwise.
    /// </summary>
    /// <remarks>
    /// Not <see langword="async"/>: the deferral is set in the caller's execution context, which an
    /// async method would restore on return.
    /// </remarks>
    public static Task<IDisposable?> DeferIfWideAsync(
        NocturneDbContext ctx, int rowCount, CancellationToken ct)
    {
        if (rowCount <= InlineRowLimit || IsDeferred(ctx))
            return Task.FromResult<IDisposable?>(null);

        var previous = Deferred.Value;
        Deferred.Value = ctx;
        return RequestedAsync(ctx, new Restore(() => Deferred.Value = previous), ct);
    }

    private static async Task<IDisposable?> RequestedAsync(NocturneDbContext ctx, IDisposable deferral, CancellationToken ct)
    {
        // Stryker disable once Statement,Boolean : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
        await RequestHistoryAsync(ctx, stamp: true, ct);
        return deferral;
    }

    /// <summary>
    /// Until the result is disposed, <see cref="AfterRowsChangedAsync"/> writes the flags of a repair
    /// without stamping, and requests the repair walk in place of the requested one.
    /// </summary>
    public static IDisposable WithoutStamping()
    {
        var previous = Unstamped.Value;
        Unstamped.Value = true;
        return new Restore(() => Unstamped.Value = previous);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>Whether <see cref="DeferIfWideAsync"/> has handed this context's stream flags to the walk.</summary>
    public static bool IsDeferred(NocturneDbContext ctx) => Deferred.Value == ctx;

    /// <summary>
    /// Recomputes the buckets of the rows <paramref name="ids"/> name, deleted or not, or requests the
    /// tenant's history walk when they are more than <see cref="InlineRowLimit"/>. A reading made canonical is
    /// stamped, and the walk asked for stamps, unless <see cref="WithoutStamping"/> is open.
    /// </summary>
    /// <returns>The readings made canonical; none when the walk was requested or deferred.</returns>
    /// <exception cref="InvalidOperationException">No transaction is open on a relational context.</exception>
    public static async Task<IReadOnlyList<Guid>> AfterRowsChangedAsync(
        NocturneDbContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0 || IsDeferred(ctx))
            return [];
        var stamp = !Unstamped.Value;
        if (ids.Count > InlineRowLimit)
        {
            // Stryker disable once Statement : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
            await RequestHistoryAsync(ctx, stamp, ct);
            return [];
        }

        var idArray = ids.ToArray();
        var timestamps = await ctx.WriteWithHistoryClampLiftedAsync(
            token => ctx.SensorGlucose.IgnoreQueryFilters([NocturneDbContext.SoftDeleteFilterKey]).AsNoTracking()
                .Where(e => idArray.Contains(e.Id))
                .Select(e => e.Timestamp)
                .ToListAsync(token),
            ct);
        return (await RecomputeAsync(ctx, timestamps, stamp, ct)).Promoted;
    }

    /// <summary>
    /// Recomputes every bucket one of <paramref name="timestamps"/> falls in, stamping each reading it
    /// makes canonical when <paramref name="stamp"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on a relational context.</exception>
    public static Task<Flipped> RecomputeAsync(
        NocturneDbContext ctx, IEnumerable<DateTime> timestamps, bool stamp, CancellationToken ct) =>
        RecomputeAsync(ctx, timestamps, stamp, stampIfRequested: false, ct);

    /// <summary>
    /// <see cref="RecomputeAsync(NocturneDbContext, IEnumerable{DateTime}, bool, CancellationToken)"/>, which also
    /// stamps when <paramref name="stampIfRequested"/> and the tenant's requested walk is due or held:
    /// read under the stream lock, so a page that sees the device order a request was made for sees the request.
    /// </summary>
    private static Task<Flipped> RecomputeAsync(
        NocturneDbContext ctx, IEnumerable<DateTime> timestamps, bool stamp, bool stampIfRequested, CancellationToken ct)
    {
        if (ctx.Database.IsRelational() && ctx.Database.CurrentTransaction is null)
            throw new InvalidOperationException(
                "Stream flags change in the transaction of the write that moved them; none is open.");

        var runs = Runs(timestamps.Select(t => t.Ticks / BucketTicks));
        if (runs.Count == 0 || IsDeferred(ctx))
            return Task.FromResult(Flipped.None);

        return ctx.WriteWithHistoryClampLiftedAsync(async token =>
        {
            await LockAsync(ctx, token);

            var devices = await DevicesAsync(ctx, token);
            var pool = await VisibleAsync(ctx, await WithBucketsOfShownCopiesAsync(ctx, runs, devices, token), token);
            if (IsContested(pool))
                pool = await AttributedAsync(ctx, pool, devices, token);

            var stampNow = stamp || (stampIfRequested && await RequestedWalkPendingAsync(ctx, token));
            return await WriteAsync(ctx, Differing(pool, devices), stampNow, token);
        }, ct);
    }

    /// <summary>
    /// Walks the tenant's whole history in bucket-aligned pages, oldest first, and recomputes every page
    /// whose stored flags differ from the rule, each in its own transaction. A page that already agrees
    /// takes no lock and writes nothing. A reading it makes canonical is stamped when
    /// <paramref name="stamp"/>, or, without it, when the tenant's requested walk is due or held
    /// (<see cref="RequestedWalkPendingAsync"/>): the flips a person's change asked to stamp are not
    /// written silently by whichever walk reaches them first.
    /// </summary>
    /// <returns>The number of readings whose flag changed.</returns>
    public static async Task<int> RecomputeHistoryAsync(
        NocturneDbContext ctx, int pageSize, bool stamp, CancellationToken ct)
    {
        IReadOnlyList<PatientDevice>? devices = null;
        DateTime? from = null;
        var changed = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var query = ctx.SensorGlucose.AsNoTracking().ExcludeDuplicates();
            if (from is { } start)
                query = query.Where(e => e.Timestamp >= start);
            var page = await Project(query.OrderBy(e => e.Timestamp).ThenBy(e => e.Id).Take(pageSize)).ToListAsync(ct);
            if (page.Count == 0)
                return changed;

            var full = page.Count == pageSize;
            var lastBucket = page[^1].Timestamp.Ticks / BucketTicks;
            if (full)
            {
                var complete = page.Where(r => r.Timestamp.Ticks / BucketTicks < lastBucket).ToList();
                // A bucket wider than a page is read whole, by its range.
                page = complete.Count > 0 ? complete : await VisibleAsync(ctx, [(At(lastBucket), At(lastBucket + 1))], ct);
            }

            if (IsContested(page))
            {
                devices ??= await DevicesAsync(ctx, ct);
                page = await AttributedAsync(ctx, page, devices, ct);
            }

            var stale = Differing(page, devices ?? []);
            if (stale.Count > 0)
                changed += (await ctx.ExecuteInTransactionAsync(async token =>
                {
                    await ctx.PlanForEachArrayAsync(stale.Count, token);
                    return await RecomputeAsync(ctx, stale.Select(r => r.Timestamp), stamp, stampIfRequested: !stamp, token);
                }, ct: ct)).Changed;

            if (!full)
                return changed;
            from = At(page[^1].Timestamp.Ticks / BucketTicks + 1);
        }
    }

    /// <summary>
    /// Takes the tenant's stream lock for the caller's transaction; a transaction that already holds
    /// it takes nothing more. PostgreSQL only.
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on the context.</exception>
    public static Task LockAsync(NocturneDbContext ctx, CancellationToken ct) =>
        IsDeferred(ctx) ? Task.CompletedTask : ctx.LockForTransactionAsync(StreamLockClass, ctx.TenantId, ct);

    /// <summary>
    /// Whether the tenant's requested walk (<see cref="ISensorGlucoseRepository.RecomputeStreamsRequestedJob"/>)
    /// is due or held, as the caller's transaction reads the job ledger.
    /// </summary>
    private static Task<bool> RequestedWalkPendingAsync(NocturneDbContext ctx, CancellationToken ct) =>
        JobLedgerRepository.IsPendingInTransactionAsync(ctx, ISensorGlucoseRepository.RecomputeStreamsRequestedJob, ct);

    /// <summary>
    /// Requests the tenant's history walk in the caller's transaction: the one that stamps what it makes
    /// canonical when <paramref name="stamp"/>, else the repair one, which does not. PostgreSQL only.
    /// </summary>
    public static Task RequestHistoryAsync(NocturneDbContext ctx, bool stamp, CancellationToken ct) =>
        ctx.Database.IsNpgsql()
            ? JobLedgerRepository.RequestInTransactionAsync(
                ctx,
                // Stryker disable once Conditional : the request is a no-op off PostgreSQL, so no SQLite unit test can tell it apart; the PostgreSQL integration tests pin the job it names
                stamp ? ISensorGlucoseRepository.RecomputeStreamsRequestedJob : ISensorGlucoseRepository.RecomputeStreamsRepairJob,
                ct)
            : Task.CompletedTask;

    /// <summary>
    /// The visible readings in any of <paramref name="runs"/>, in one statement whose shape does not
    /// depend on how many runs there are: the bounds go in as two arrays, and each run is a range
    /// read of the visible-row index. SQLite has no arrays, so it reads the span of the runs and keeps
    /// the rows inside one.
    /// </summary>
    private static async Task<List<StreamRow>> VisibleAsync(
        NocturneDbContext ctx, IReadOnlyList<(DateTime From, DateTime To)> runs, CancellationToken ct)
    {
        if (!ctx.Database.IsNpgsql())
        {
            var (first, last) = (runs[0].From, runs[^1].To);
            var span = await Project(ctx.SensorGlucose.AsNoTracking().ExcludeDuplicates()
                    .Where(e => e.Timestamp >= first && e.Timestamp < last))
                .ToListAsync(ct);
            return span.Where(r => runs.Any(run => r.Timestamp >= run.From && r.Timestamp < run.To)).ToList();
        }

        var froms = runs.Select(r => r.From).ToArray();
        var tos = runs.Select(r => r.To).ToArray();
        var tenant = ctx.TenantId;
        return await Project(ctx.SensorGlucose.FromSql(LiveRows.Apply(tenant, $"""
                SELECT g.* FROM unnest({froms}::timestamptz[], {tos}::timestamptz[]) AS run(from_at, to_at)
                CROSS JOIN LATERAL (
                    SELECT * FROM sensor_glucose sg
                    WHERE LIVE_ROWS(sg) AND NOT is_duplicate
                      AND timestamp >= run.from_at AND timestamp < run.to_at) AS g
                """,
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                "sg")).AsNoTracking().ExcludeDuplicates())
            .ToListAsync(ct);
    }

    private static IQueryable<StreamRow> Project(IQueryable<SensorGlucoseEntity> rows) =>
        rows.Select(e => new StreamRow(e.Id, e.Timestamp, e.PatientDeviceId, e.DataSource, e.Device, e.Mgdl, e.Quality, e.IsSecondaryStream));

    private static bool IsContested(IReadOnlyList<StreamRow> pool) =>
        CanonicalGlucoseStream.HasMultipleStreams(pool.Select(r => r.Reading).ToList());

    /// <summary>
    /// <paramref name="pool"/>, whole buckets of visible readings, with each reading that has no device of its own in a
    /// contested bucket given the CGM a live copy it hides is attributed to, the first by priority of several. The copy
    /// shown is the one that arrived first, so an app that names no CGM would otherwise take a registered CGM's
    /// reading out of the bucket.
    /// </summary>
    private static async Task<List<StreamRow>> AttributedAsync(
        NocturneDbContext ctx, List<StreamRow> pool, IReadOnlyList<PatientDevice> devices, CancellationToken ct)
    {
        List<Guid> cgms = [.. devices.Where(d => d.DeviceCategory == DeviceCategory.CGM).InPriorityOrder().Select(d => d.Id)];
        Guid[] unattributed =
        [
            .. pool.GroupBy(r => r.Timestamp.Ticks / BucketTicks)
                .Where(bucket => IsContested([.. bucket]))
                .SelectMany(bucket => bucket)
                .Where(r => r.PatientDeviceId is null)
                .Select(r => r.Id),
        ];
        if (cgms.Count == 0 || unattributed.Length == 0)
            return pool;

        var groupOf = (await DuplicateGroupPrimaries.GroupLinksAsync(ctx, RecordType.SensorGlucose, unattributed, ct))
            .ToLookup(l => l.CanonicalId);
        Guid[] copies = [.. groupOf.SelectMany(group => group.Select(l => l.RecordId)).Except(unattributed)];
        if (copies.Length == 0)
            return pool;

        var deviceOf = await ctx.LookUpPlannedForAsync(copies.Length, token => ctx.SensorGlucose.AsNoTracking()
            .Where(e => copies.Contains(e.Id) && e.PatientDeviceId != null)
            .Select(e => new { e.Id, DeviceId = e.PatientDeviceId!.Value })
            .ToDictionaryAsync(e => e.Id, e => e.DeviceId, token), ct);
        var competesAs = new Dictionary<Guid, Guid>();
        foreach (var group in groupOf)
        {
            var attributedTo = group.Select(l => l.RecordId).Where(deviceOf.ContainsKey).Select(id => deviceOf[id]).ToHashSet();
            var first = cgms.FindIndex(attributedTo.Contains);
            if (first < 0)
                continue;
            foreach (var link in group.Where(l => l.IsPrimary))
                competesAs[link.RecordId] = cgms[first];
        }

        return [.. pool.Select(r => r.PatientDeviceId is null && competesAs.TryGetValue(r.Id, out var cgm) ? r.As(cgm) : r)];
    }

    /// <summary>
    /// <paramref name="runs"/> with the buckets of the readings shown for the hidden copies in them, live or deleted: a
    /// copy written, moved, re-attributed or deleted can change what its shown reading competes as
    /// (<see cref="AttributedAsync"/>).
    /// </summary>
    private static async Task<IReadOnlyList<(DateTime From, DateTime To)>> WithBucketsOfShownCopiesAsync(
        NocturneDbContext ctx, IReadOnlyList<(DateTime From, DateTime To)> runs, IReadOnlyList<PatientDevice> devices,
        CancellationToken ct)
    {
        if (!devices.Any(d => d.DeviceCategory == DeviceCategory.CGM))
            return runs;

        Guid[] hidden = [.. await HiddenAsync(ctx, runs, ct)];
        if (hidden.Length == 0)
            return runs;

        Guid[] shown =
        [
            .. (await DuplicateGroupPrimaries.GroupLinksAsync(ctx, RecordType.SensorGlucose, hidden, ct))
                .Where(l => l.IsPrimary).Select(l => l.RecordId).Distinct(),
        ];
        var elsewhere = (await ctx.LookUpPlannedForAsync(shown.Length, token => ctx.SensorGlucose.AsNoTracking()
                .Where(e => shown.Contains(e.Id) && e.PatientDeviceId == null)
                .Select(e => e.Timestamp)
                .ToListAsync(token), ct))
            .Where(t => !runs.Any(run => t >= run.From && t < run.To))
            .Select(t => t.Ticks / BucketTicks)
            .ToList();
        return elsewhere.Count == 0 ? runs : Runs(runs.SelectMany(BucketsOf).Concat(elsewhere));
    }

    private static IEnumerable<long> BucketsOf((DateTime From, DateTime To) run)
    {
        for (var bucket = run.From.Ticks / BucketTicks; bucket < run.To.Ticks / BucketTicks; bucket++)
            yield return bucket;
    }

    /// <summary>The ids of the hidden copies in any of <paramref name="runs"/>, live or deleted, read as <see cref="VisibleAsync"/> reads.</summary>
    private static async Task<List<Guid>> HiddenAsync(
        NocturneDbContext ctx, IReadOnlyList<(DateTime From, DateTime To)> runs, CancellationToken ct)
    {
        if (!ctx.Database.IsNpgsql())
        {
            var (first, last) = (runs[0].From, runs[^1].To);
            var span = await ctx.SensorGlucose.IncludingDeleted().AsNoTracking()
                .Where(e => e.IsDuplicate && e.Timestamp >= first && e.Timestamp < last)
                .Select(e => new { e.Id, e.Timestamp })
                .ToListAsync(ct);
            return [.. span.Where(r => runs.Any(run => r.Timestamp >= run.From && r.Timestamp < run.To)).Select(r => r.Id)];
        }

        var froms = runs.Select(r => r.From).ToArray();
        var tos = runs.Select(r => r.To).ToArray();
        return await ctx.Database.SqlQuery<Guid>($"""
            SELECT g.id AS "Value" FROM unnest({froms}::timestamptz[], {tos}::timestamptz[]) AS run(from_at, to_at)
            CROSS JOIN LATERAL (
                SELECT sg.id FROM sensor_glucose sg
                WHERE sg.tenant_id = {ctx.TenantId} AND sg.is_duplicate
                  AND sg.timestamp >= run.from_at AND sg.timestamp < run.to_at) AS g
            """).ToListAsync(ct);
    }

    private static async Task<IReadOnlyList<PatientDevice>> DevicesAsync(NocturneDbContext ctx, CancellationToken ct) =>
        (await ctx.PatientDevices.AsNoTracking().ToListAsync(ct)).Select(PatientDeviceMapper.ToDomainModel).ToList();

    /// <summary>The rows of <paramref name="pool"/> whose stored flag differs from the rule.</summary>
    private static List<StreamRow> Differing(IReadOnlyList<StreamRow> pool, IReadOnlyList<PatientDevice> devices)
    {
        var readings = pool.Select(r => r.Reading).ToList();
        var kept = CanonicalGlucoseStream.Select(readings, devices).Select(r => r.Id).ToHashSet();
        return pool.Where(r => r.IsSecondaryStream == kept.Contains(r.Id)).ToList();
    }

    private static async Task<Flipped> WriteAsync(
        NocturneDbContext ctx, List<StreamRow> differing, bool stamp, CancellationToken ct)
    {
        var written = 0;
        List<Guid> promoted = [];
        List<Guid> demoted = [];
        foreach (var rows in differing.GroupBy(r => !r.IsSecondaryStream))
        {
            var secondary = rows.Key;
            // Stryker disable once Linq : the ids are sorted only so a statement names them in a fixed order; the stamp depends on the group of 1000, not the order inside it
            var ids = rows.Select(r => r.Id).Order().ToList();
            if (secondary || !stamp)
            {
                foreach (var chunk in ids.Chunk(WriteChunkSize))
                {
                    written += await ctx.SensorGlucose
                        .Where(e => chunk.Contains(e.Id) && e.IsSecondaryStream != secondary)
                        .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsSecondaryStream, secondary), ct);
                }
            }
            else
            {
                var stampedAt = await HistoryHorizon.StampAsync(ctx, ct);
                foreach (var (chunk, at) in NocturneDbContext.StampGroups(ids, stampedAt))
                {
                    written += await ctx.SensorGlucose
                        .Where(e => chunk.Contains(e.Id) && e.IsSecondaryStream)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(e => e.IsSecondaryStream, false)
                            .SetProperty(e => e.SysUpdatedAt, at), ct);
                }
            }

            (secondary ? demoted : promoted).AddRange(ids);
        }
        return new Flipped(written, promoted, demoted);
    }

    /// <summary>The bucket runs covering <paramref name="buckets"/>, as half-open time ranges.</summary>
    private static List<(DateTime From, DateTime To)> Runs(IEnumerable<long> buckets)
    {
        var ordered = buckets.Distinct().Order().ToList();
        var runs = new List<(DateTime, DateTime)>();
        if (ordered.Count == 0)
            return runs;

        var start = ordered[0];
        var end = start;
        foreach (var bucket in ordered.Skip(1))
        {
            if (bucket - end > MaxRunBucketGap)
            {
                runs.Add((At(start), At(end + 1)));
                start = bucket;
            }
            end = bucket;
        }
        runs.Add((At(start), At(end + 1)));
        return runs;
    }

    private static DateTime At(long bucket) => new(bucket * BucketTicks, DateTimeKind.Utc);

    private sealed record StreamRow(
        Guid Id, DateTime Timestamp, Guid? PatientDeviceId, string? DataSource, string? Device, double Mgdl,
        string? Quality, bool IsSecondaryStream)
    {
        /// <summary>This reading, competing as the registered device <paramref name="patientDeviceId"/>.</summary>
        public StreamRow As(Guid patientDeviceId) =>
            new(Id, Timestamp, patientDeviceId, DataSource, Device, Mgdl, Quality, IsSecondaryStream);

        public SensorGlucose Reading { get; } = new()
        {
            Id = Id,
            Timestamp = Timestamp,
            PatientDeviceId = PatientDeviceId,
            DataSource = DataSource,
            Device = Device,
            Mgdl = Mgdl,
            Quality = SensorGlucoseWireFields.ParseQuality(Quality),
        };
    }
}
