using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.V4;

namespace Nocturne.Infrastructure.Data.Repositories.V4;

/// <summary>
/// Repository for managing APS snapshots in the database. Takes the sync-key upsert and keyed delete
/// of <see cref="SyncUpsertRepositoryBase{TModel,TEntity}"/>, so it keeps only the APS-specific
/// queries.
/// </summary>
public class ApsSnapshotRepository : SyncUpsertRepositoryBase<ApsSnapshot, ApsSnapshotEntity>, IApsSnapshotRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ApsSnapshotRepository"/> class.
    /// </summary>
    /// <param name="contextFactory">The tenant database context factory.</param>
    /// <param name="auditContext">The audit context for tracking mutations (used by the base soft-delete path).</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="changes">Optional; null tells no one of a write.</param>
    // logger is unused but retained for DI + direct test construction.
    public ApsSnapshotRepository(
        INocturneDbContextFactory contextFactory,
        IAuditContext auditContext,
        ILogger<ApsSnapshotRepository> logger,
        IRecordChangePublisher? changes = null)
        : base(contextFactory, auditContext, logger, changes)
    {
    }

    /// <inheritdoc />
    protected override ApsSnapshotEntity ToEntity(ApsSnapshot model) => ApsSnapshotMapper.ToEntity(model);

    /// <inheritdoc />
    protected override ApsSnapshot ToDomain(ApsSnapshotEntity entity) => ApsSnapshotMapper.ToDomainModel(entity);

    /// <inheritdoc />
    protected override void ApplyUpdate(ApsSnapshotEntity target, ApsSnapshot source) =>
        ApsSnapshotMapper.UpdateEntity(target, source);

    /// <inheritdoc />
    /// <remarks>
    /// Raw SQL because the device IOB and COB rules need scalars inside the stored commands, the Loop
    /// status and the OpenAPS extras, and LINQ reaches into a jsonb column only through whole-blob
    /// functions; this reads those scalars in the database and sends none of the blobs. A scalar is sent
    /// only when it is the JSON type the snapshot path (<see cref="ApsStoredColumns.IobCobPoint"/>) reads,
    /// so the two agree. It reads only live rows (<see cref="LiveRows"/>).
    /// </remarks>
    public async Task<IReadOnlyList<ApsIobCobPoint>> GetIobCobPointsAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var openApsExtrasKey = ApsStoredColumns.OpenApsExtrasKey;
        var rows = await ctx.Database.SqlQuery<IobCobRow>(LiveRows.Apply(ctx.TenantId, $"""
            SELECT
                s.timestamp AS "Timestamp",
                s.iob AS "Iob",
                s.bolus_iob AS "BolusIob",
                s.basal_iob AS "BasalIob",
                s.cob AS "Cob",
                s.closed_loop AS "ClosedLoop",
                s.device AS "Device",
                s.correlation_id AS "CorrelationId",
                s.aps_system AS "AidAlgorithm",
                s.legacy_id IS NOT NULL AS "FromDeviceStatus",
                s.loop_json->'cob'->>'timestamp' AS "LoopCobTimestamp",
                CASE WHEN jsonb_typeof(s.enacted_json->'COB') = 'number'
                     THEN s.enacted_json->>'COB' END AS "EnactedCob",
                s.enacted_json->>'timestamp' AS "EnactedTimestamp",
                CASE WHEN jsonb_typeof(s.suggested_json->'COB') = 'number'
                     THEN s.suggested_json->>'COB' END AS "SuggestedCob",
                s.suggested_json->>'timestamp' AS "SuggestedTimestamp",
                CASE WHEN jsonb_typeof(s.loop_json->'iob'->'timestamp') = 'string'
                     THEN s.loop_json->'iob'->>'timestamp' END AS "LoopIobTimestamp",
                CASE WHEN jsonb_typeof(x.iob->'time') = 'string'
                     THEN x.iob->>'time' END AS "OpenApsIobTime",
                CASE WHEN jsonb_typeof(x.iob->'timestamp') = 'string'
                     THEN x.iob->>'timestamp' END AS "OpenApsIobTimestamp",
                CASE WHEN jsonb_typeof(x.iob->'activity') = 'number'
                     THEN x.iob->>'activity' END AS "OpenApsIobActivity"
            FROM aps_snapshots s
            CROSS JOIN LATERAL (SELECT s.additional_properties->{openApsExtrasKey}->'iob' AS iob) x
            WHERE LIVE_ROWS(s)
              AND s.timestamp >= {from} AND s.timestamp <= {to}
            ORDER BY s.timestamp
            """,
            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
            "s")).ToListAsync(ct);

        return [.. rows.Select(r =>
        {
            var algorithm = AlgorithmOf(r.AidAlgorithm);
            return new ApsIobCobPoint(
                DateTime.SpecifyKind(r.Timestamp, DateTimeKind.Utc),
                r.Iob, r.Cob, r.ClosedLoop,
                new ApsCobFacts(
                    algorithm,
                    r.FromDeviceStatus,
                    r.LoopCobTimestamp,
                    ApsStoredColumns.ParseNumber(r.EnactedCob), r.EnactedTimestamp,
                    ApsStoredColumns.ParseNumber(r.SuggestedCob), r.SuggestedTimestamp),
                ApsStoredColumns.IobMills(algorithm, r.LoopIobTimestamp, r.OpenApsIobTime, r.OpenApsIobTimestamp),
                r.BolusIob,
                r.BasalIob,
                ApsStoredColumns.IobActivity(algorithm, r.OpenApsIobActivity),
                r.Device,
                r.CorrelationId);
        })];
    }

    private sealed class IobCobRow
    {
        public DateTime Timestamp { get; init; }
        public double? Iob { get; init; }
        public double? BolusIob { get; init; }
        public double? BasalIob { get; init; }
        public double? Cob { get; init; }
        public bool? ClosedLoop { get; init; }
        public string? Device { get; init; }
        public Guid? CorrelationId { get; init; }
        public string AidAlgorithm { get; init; } = "";
        public bool FromDeviceStatus { get; init; }
        public string? LoopCobTimestamp { get; init; }
        public string? EnactedCob { get; init; }
        public string? EnactedTimestamp { get; init; }
        public string? SuggestedCob { get; init; }
        public string? SuggestedTimestamp { get; init; }
        public string? LoopIobTimestamp { get; init; }
        public string? OpenApsIobTime { get; init; }
        public string? OpenApsIobTimestamp { get; init; }
        public string? OpenApsIobActivity { get; init; }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Raw SQL because <c>DISTINCT ON</c> over a five-minute bucket has no LINQ translation; it reads
    /// only live rows (<see cref="LiveRows"/>).
    /// </para>
    /// <para>
    /// One pass, sorting the curves with their keys. Over 90 days of real Trio data (about 40,000
    /// rows) the sort spills about 6 MB to disk and the query runs in 220-270 ms; picking the
    /// winners over the key columns and joining back for their curves sorted in memory but ran in
    /// 220-360 ms, and before the table was first analysed it planned badly enough to hit the
    /// statement timeout.
    /// </para>
    /// <para>
    /// The window is on the prediction start. The snapshot timestamp, which the index leads on,
    /// bounds the scan: a snapshot is stored no earlier than the command it carries, and within
    /// <see cref="UploadLag"/> of it.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<ApsPredictionPoint>> GetPredictionsAsync(
        DateTime from, DateTime to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var timestampEnd = to + UploadLag;
        var rows = await ctx.Database.SqlQuery<PredictionRow>(LiveRows.Apply(ctx.TenantId, $"""
            SELECT DISTINCT ON (s.device, floor(extract(epoch FROM s.predicted_start_timestamp) / 300))
                s.predicted_start_timestamp AS "PredictedStart",
                s.device AS "Device",
                s.enacted AS "Enacted",
                s.aps_system AS "AidAlgorithm",
                CASE WHEN num_nonnulls(s.predicted_iob_json, s.predicted_zt_json, s.predicted_cob_json,
                                       s.predicted_uam_json) = 0
                     THEN s.predicted_default_json::text END AS "DefaultJson",
                s.predicted_iob_json::text AS "IobJson",
                s.predicted_zt_json::text AS "ZtJson",
                s.predicted_cob_json::text AS "CobJson",
                s.predicted_uam_json::text AS "UamJson"
            FROM aps_snapshots s
            WHERE LIVE_ROWS(s)
              AND s.timestamp >= {from} AND s.timestamp < {timestampEnd}
              AND s.predicted_start_timestamp >= {from} AND s.predicted_start_timestamp < {to}
              AND num_nonnulls(s.predicted_default_json, s.predicted_iob_json, s.predicted_zt_json,
                               s.predicted_cob_json, s.predicted_uam_json) > 0
            ORDER BY s.device, floor(extract(epoch FROM s.predicted_start_timestamp) / 300),
                     s.enacted DESC, s.timestamp DESC, s.id DESC
            """,
            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
            "s")).ToListAsync(ct);

        return [.. rows
            .Select(r => new ApsPredictionPoint(
                DateTime.SpecifyKind(r.PredictedStart, DateTimeKind.Utc),
                r.Device,
                r.Enacted,
                AlgorithmOf(r.AidAlgorithm),
                r.DefaultJson, r.IobJson, r.ZtJson, r.CobJson, r.UamJson))
            .OrderBy(p => p.PredictedStart)];
    }

    /// <summary>How long after a command its last upload is stored.</summary>
    private static readonly TimeSpan UploadLag = TimeSpan.FromHours(1);

    /// <summary>An <c>aps_system</c> as stored, <see cref="AidAlgorithm.Unknown"/> for text no member names.</summary>
    private static AidAlgorithm AlgorithmOf(string? stored) =>
        Enum.TryParse<AidAlgorithm>(stored, out var algorithm) ? algorithm : AidAlgorithm.Unknown;

    private sealed class PredictionRow
    {
        public DateTime PredictedStart { get; init; }
        public string? Device { get; init; }
        public bool Enacted { get; init; }
        public string AidAlgorithm { get; init; } = "";
        public string? DefaultJson { get; init; }
        public string? IobJson { get; init; }
        public string? ZtJson { get; init; }
        public string? CobJson { get; init; }
        public string? UamJson { get; init; }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApsLoopCycle>> GetLoopCyclesAsync(
        DateTime from, DateTime to, CancellationToken ct = default) =>
        [.. (await ReadRunsAsync(from, to, LoopCycleRow, ct)).Select(ToLoopCycle)];

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApsSuggestedLoopCycle>> GetSuggestedLoopCyclesAsync(
        DateTime from, DateTime to, CancellationToken ct = default) =>
        [.. (await ReadRunsAsync(from, to, SuggestedLoopCycleRow, ct)).Select(ToSuggestedLoopCycle)];

    /// <remarks>
    /// Rows are read <see cref="UploadLag"/> past each end, so the uploads of one run are joined whole and
    /// every window that borders on it puts it on the same side.
    /// </remarks>
    private async Task<IEnumerable<LoopCycleColumns>> ReadRunsAsync(
        DateTime from, DateTime to,
        System.Linq.Expressions.Expression<Func<ApsSnapshotEntity, LoopCycleColumns>> row, CancellationToken ct)
    {
        var (first, last) = (from - UploadLag, to + UploadLag);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var snapshots = ctx.ApsSnapshots.AsNoTracking();
        var rows = await snapshots.Where(e => e.Timestamp < first).OrderByDescending(e => e.Timestamp).Take(1).Select(row)
            .Concat(snapshots.Where(e => e.Timestamp >= first && e.Timestamp <= last).Select(row))
            .Concat(snapshots.Where(e => e.Timestamp > last).OrderBy(e => e.Timestamp).Take(1).Select(row))
            .ToListAsync(ct);

        var runs = OnePerRun(rows);
        return runs.Where(r => r.Timestamp < from).TakeLast(1)
            .Concat(runs.Where(r => r.Timestamp >= from && r.Timestamp <= to))
            .Concat(runs.Where(r => r.Timestamp > to).Take(1));
    }

    /// <summary>One row per loop run, oldest first, as <see cref="ApsLoopCycle"/> states.</summary>
    /// <remarks>
    /// Sorted here: with the suggestion's reason in each row, the sort of a 90-day union in SQL spills to disk.
    /// </remarks>
    private static List<LoopCycleColumns> OnePerRun(IEnumerable<LoopCycleColumns> uploads) =>
    [
        .. uploads
            .OrderBy(u => u.Timestamp).ThenBy(u => u.Id)
            .GroupBy(u => DecidedAt(u) is { } decided ? (u.Device, decided, Guid.Empty) : (u.Device, default(DateTime), u.Id))
            .Select(run =>
            {
                var first = run.First();
                var kept = run.LastOrDefault(u => u.Enacted) ?? first;
                kept.OtherUploads = [.. run.Where(u => u.Id != kept.Id).Select(u => u.Id)];
                kept.Timestamp = first.Timestamp;
                return kept;
            }),
    ];

    /// <summary>When the run of <paramref name="upload"/> was decided, or null where the upload does not say.</summary>
    /// <remarks>
    /// The curves of an OpenAPS device status start at its command's own time. Those of Loop start at the reading it
    /// predicted from, which two runs can share, and those of a native v4 upload wherever its app says, but a native
    /// upload is dated by its decision.
    /// </remarks>
    private static DateTime? DecidedAt(LoopCycleColumns upload) =>
        !upload.FromDeviceStatus ? upload.Timestamp
        : AlgorithmOf(upload.AidAlgorithm) == AidAlgorithm.Loop ? null
        : upload.PredictedStart;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApsSnapshotMark>> GetMarksAsync(
        IReadOnlyCollection<string?> devices, DateTime after, DateTime through, int following,
        IReadOnlyCollection<Guid> excluded, CancellationToken ct = default)
    {
        if (devices.Count == 0)
            return [];

        var skipped = excluded.ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        IQueryable<ApsSnapshotEntity> Of(string? device)
        {
            var snapshots = ctx.ApsSnapshots.AsNoTracking().Where(e => !skipped.Contains(e.Id));
            return device is null ? snapshots : snapshots.Where(e => e.Device == device);
        }

        IQueryable<MarkColumns>? query = null;
        foreach (var device in devices.Select(ColumnText.DeviceOrApp).Distinct())
        {
            var marks = Of(device).Where(e => e.Timestamp > after && e.Timestamp <= through).Select(Mark)
                .Concat(Of(device).Where(e => e.Timestamp > through)
                    .OrderBy(e => e.Timestamp).ThenBy(e => e.Id).Take(following).Select(Mark));
            query = query is null ? marks : query.Concat(marks);
        }

        var rows = await query!.ToListAsync(ct);
        return [.. rows.DistinctBy(r => r.Id).Select(r => new ApsSnapshotMark(r.Id, r.LegacyId, r.Device, r.Timestamp))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SentOverride>> GetSentOverridesAsync(
        string? device, DateTime from, bool forward, int offset, int limit, CancellationToken ct = default)
    {
        var stored = ColumnText.DeviceOrApp(device);
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var snapshots = ctx.ApsSnapshots.AsNoTracking().Where(e => e.Device == stored && e.OverrideJson != null);
        snapshots = forward
            ? snapshots.Where(e => e.Timestamp >= from).OrderBy(e => e.Timestamp).ThenBy(e => e.Id)
            : snapshots.Where(e => e.Timestamp < from).OrderByDescending(e => e.Timestamp).ThenByDescending(e => e.Id);
        var page = snapshots.Skip(offset).Take(limit)
            .Select(e => new { e.Id, e.LegacyId, e.Device, e.Timestamp, e.OverrideJson });
        var rows = await ctx.WriteWithHistoryClampLiftedAsync(token => page.ToListAsync(token), ct);
        return
        [
            .. rows.Select(r => new SentOverride(new ApsSnapshotMark(r.Id, r.LegacyId, r.Device, r.Timestamp), r.OverrideJson!)),
        ];
    }

    /// <inheritdoc />
    public async Task<ApsSnapshotMark?> GetNextMarkAsync(
        string? spanSource, DateTime after, DateTime? before, RecordSelector? leaving,
        IReadOnlyCollection<Guid> excluded, CancellationToken ct = default)
    {
        var skipped = excluded.ToList();
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var snapshots = ctx.ApsSnapshots.AsNoTracking()
            .Where(e => e.Timestamp > after && !skipped.Contains(e.Id));
        // A source this long may be a device name cut to the column, or one short of it before a surrogate pair.
        snapshots = spanSource?.Length >= ColumnLengths.StateSpan.Source - 1
            ? snapshots.Where(e => e.Device != null && e.Device.StartsWith(spanSource))
            : snapshots.Where(e => e.Device == spanSource);
        if (before is { } end)
            snapshots = snapshots.Where(e => e.Timestamp < end);
        if (leaving is not null)
            snapshots = snapshots.Where(SourceFilter.NotNamed<ApsSnapshotEntity>(leaving));

        // The start of a name matches more than the cut does, so a device it is wrong for is left out of the next read.
        List<string?> others = [];
        while (true)
        {
            var row = await snapshots.Where(e => !others.Contains(e.Device))
                .OrderBy(e => e.Timestamp).ThenBy(e => e.Id).Select(Mark).FirstOrDefaultAsync(ct);
            if (row is null)
                return null;
            if (StateSpan.StoredSource(row.Device) == spanSource)
                return new ApsSnapshotMark(row.Id, row.LegacyId, row.Device, row.Timestamp);
            others.Add(row.Device);
        }
    }

    private static readonly System.Linq.Expressions.Expression<Func<ApsSnapshotEntity, MarkColumns>> Mark =
        e => new MarkColumns { Id = e.Id, LegacyId = e.LegacyId, Device = e.Device, Timestamp = e.Timestamp };

    /// <summary>Set by member initialisation, which EF can translate on both sides of a union.</summary>
    private sealed class MarkColumns
    {
        public Guid Id { get; init; }
        public string? LegacyId { get; init; }
        public string? Device { get; init; }
        public DateTime Timestamp { get; init; }
    }

    private static ApsLoopCycle ToLoopCycle(LoopCycleColumns r) => new()
    {
        Id = r.Id,
        Timestamp = r.Timestamp,
        AidAlgorithm = AlgorithmOf(r.AidAlgorithm),
        Enacted = r.Enacted,
        ClosedLoop = r.ClosedLoop,
        EnactedRate = r.EnactedRate,
        Iob = r.Iob,
        SensitivityRatio = r.SensitivityRatio,
        OtherUploads = r.OtherUploads,
    };

    internal static ApsSuggestedLoopCycle ToSuggestedLoopCycle(LoopCycleColumns r)
    {
        var reason = string.IsNullOrEmpty(r.Reason) ? null : r.Reason;
        return new ApsSuggestedLoopCycle
        {
            Id = r.Id,
            Timestamp = r.Timestamp,
            AidAlgorithm = AlgorithmOf(r.AidAlgorithm),
            Enacted = r.Enacted,
            ClosedLoop = r.ClosedLoop,
            EnactedRate = r.EnactedRate,
            Iob = r.Iob,
            SensitivityRatio = r.SensitivityRatio,
            OtherUploads = r.OtherUploads,
            HasReason = reason is not null,
            SuggestedChange = r.SuggestedChange,
            LimitReason = reason is not null && ApsSuggestedLoopCycle.NamesALimit(reason) ? reason : null,
        };
    }

    /// <summary>Set by member initialisation, which EF can translate on both sides of a union.</summary>
    internal sealed class LoopCycleColumns
    {
        public Guid Id { get; init; }
        public DateTime Timestamp { get; set; }
        public string? Device { get; init; }
        public DateTime? PredictedStart { get; init; }
        public bool FromDeviceStatus { get; init; }
        public IReadOnlyList<Guid> OtherUploads { get; set; } = [];
        public string AidAlgorithm { get; init; } = "";
        public bool Enacted { get; init; }
        public bool? ClosedLoop { get; init; }
        public double? EnactedRate { get; init; }
        public double? Iob { get; init; }
        public double? SensitivityRatio { get; init; }
        public string? Reason { get; init; }
        public bool? SuggestedChange { get; init; }
    }

    private static readonly System.Linq.Expressions.Expression<Func<ApsSnapshotEntity, LoopCycleColumns>> LoopCycleRow =
        e => new LoopCycleColumns
        {
            Id = e.Id,
            Timestamp = e.Timestamp,
            Device = e.Device,
            PredictedStart = e.PredictedStartTimestamp,
            FromDeviceStatus = e.LegacyId != null,
            AidAlgorithm = e.AidAlgorithm,
            Enacted = e.Enacted,
            ClosedLoop = e.ClosedLoop,
            EnactedRate = e.EnactedRate,
            Iob = e.Iob,
            SensitivityRatio = e.SensitivityRatio,
        };

    /// <summary>
    /// The suggestion is read twice, for its reason and for whether it asked for a change, and the
    /// reason is matched here rather than in SQL: each read of a jsonb column detoasts it again.
    /// </summary>
    private static readonly System.Linq.Expressions.Expression<Func<ApsSnapshotEntity, LoopCycleColumns>> SuggestedLoopCycleRow =
        e => new LoopCycleColumns
        {
            Id = e.Id,
            Timestamp = e.Timestamp,
            Device = e.Device,
            PredictedStart = e.PredictedStartTimestamp,
            FromDeviceStatus = e.LegacyId != null,
            AidAlgorithm = e.AidAlgorithm,
            Enacted = e.Enacted,
            ClosedLoop = e.ClosedLoop,
            EnactedRate = e.EnactedRate,
            Iob = e.Iob,
            SensitivityRatio = e.SensitivityRatio,
            Reason = Jsonb.Text(e.SuggestedJson, "reason"),
            SuggestedChange = e.SuggestedJson == null ? null : EF.Functions.JsonExistAny(e.SuggestedJson, "duration", "units"),
        };

    /// <inheritdoc />
    /// <remarks>
    /// Raw SQL, reading live rows as <see cref="GetPredictionsAsync"/> does so the partial tenant
    /// timestamp index serves it, and written a week of snapshots at a time
    /// so a version that governs months of history is not one long update. The newest row written wins
    /// between versions starting at one instant. A tenant that never stored Loop settings, deleted ones
    /// included, has nothing stamped to clear and returns before reading any snapshot.
    /// </remarks>
    public async Task<int> StampLoopClosedLoopAsync(DateTime from, DateTime? to, CancellationToken ct = default)
    {
        await using var ctx = await ContextFactory.CreateAsync(ct);
        var tenantId = ctx.TenantId;
        var loop = nameof(AidAlgorithm.Loop);
        var everHadLoopSettings = await ctx.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM therapy_settings t
                WHERE t.tenant_id = {tenantId}
                  AND jsonb_typeof(t.loop_settings_json -> 'dosingEnabled') = 'boolean') AS "Value"
            """).SingleAsync(ct);
        if (!everHadLoopSettings)
            return 0;

        var end = to ?? await ctx.Database.SqlQuery<DateTime?>(LiveRows.Apply(tenantId, $"""
            SELECT least(
                (SELECT min(t.timestamp) FROM therapy_settings t
                 WHERE LIVE_ROWS(t) AND t.timestamp > {from}
                   AND jsonb_typeof(t.loop_settings_json -> 'dosingEnabled') = 'boolean'),
                (SELECT max(s.timestamp) FROM aps_snapshots s
                 WHERE LIVE_ROWS(s) AND s.aps_system = {loop})) AS "Value"
            """,
            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
            "t",
            // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
            "s")).SingleAsync(ct);
        if (end is not { } last)
            return 0;

        var changed = 0;
        var start = from;
        do
        {
            // A profile can be dated years before the first snapshot, so each batch starts at a snapshot.
            var next = await ctx.Database.SqlQuery<DateTime?>(LiveRows.Apply(tenantId, $"""
                SELECT min(s.timestamp) AS "Value" FROM aps_snapshots s
                WHERE LIVE_ROWS(s) AND s.aps_system = {loop}
                  AND s.timestamp >= {start} AND s.timestamp <= {last}
                """,
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                "s")).SingleAsync(ct);
            if (next is not { } first)
                break;

            start = first;
            var stop = last - start > StampBatch ? start + StampBatch : last;
            changed += await ctx.Database.ExecuteSqlInterpolatedAsync(LiveRows.Apply(tenantId, $"""
                WITH versions AS (
                    SELECT v.timestamp AS start, lead(v.timestamp) OVER (ORDER BY v.timestamp) AS next, v.closed
                    FROM (
                        SELECT DISTINCT ON (t.timestamp) t.timestamp,
                               (t.loop_settings_json ->> 'dosingEnabled')::boolean AS closed
                        FROM therapy_settings t
                        WHERE LIVE_ROWS(t)
                          AND jsonb_typeof(t.loop_settings_json -> 'dosingEnabled') = 'boolean'
                        ORDER BY t.timestamp, t.id DESC) v)
                UPDATE aps_snapshots s
                SET closed_loop = stamped.closed
                FROM (
                    SELECT x.id, versions.closed
                    FROM aps_snapshots x
                    LEFT JOIN versions ON x.timestamp >= versions.start
                                      AND (versions.next IS NULL OR x.timestamp < versions.next)
                    WHERE LIVE_ROWS(x)
                      AND x.aps_system = {loop}
                      AND x.timestamp >= {start} AND x.timestamp <= {stop}) stamped
                WHERE s.id = stamped.id
                  AND s.closed_loop IS DISTINCT FROM stamped.closed
                """,
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                "t",
                // Stryker disable once String : SQL text and alias arguments are exercised only by the Postgres integration tests, which Stryker.NET does not run
                "x"), ct);
            start = stop;
        } while (start < last);

        return changed;
    }

    private static readonly TimeSpan StampBatch = TimeSpan.FromDays(7);

    /// <inheritdoc />
    public async Task<DateTime?> GetLatestTimestampAsOfAsync(DateTime? asOf, CancellationToken ct = default) =>
        (await NewestAsync("times", asOf, of: null, e => new RowTime(e.Timestamp), r => r.At, ct))?.At;

    private sealed record RowTime(DateTime At);

    private sealed record RatioAt(DateTime At, double? Ratio);

    /// <inheritdoc />
    public async Task<DateTime?> GetLatestEnactedTimestampAsync(DateTime? asOf, CancellationToken ct = default) =>
        (await NewestAsync(
            "enacted times", asOf, rows => rows.Where(e => e.Enacted), e => new RowTime(e.Timestamp), r => r.At, ct))?.At;

    /// <inheritdoc />
    /// <remarks>
    /// A ratio past <see cref="ValueLimits.SensitivityRatio"/> is read as null.
    /// </remarks>
    public async Task<decimal?> GetLatestSensitivityRatioAsync(DateTime? asOf, CancellationToken ct = default)
    {
        var newest = await NewestAsync(
            "sensitivity ratios", asOf, rows => rows.Where(e => e.SensitivityRatio != null),
            e => new RatioAt(e.Timestamp, e.SensitivityRatio), r => r.At, ct);
        return (newest?.Ratio).OrUnknown(ValueLimits.SensitivityRatio)?.ToDecimal();
    }
}
