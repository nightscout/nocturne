using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Npgsql;
using NpgsqlTypes;

namespace Nocturne.Infrastructure.Data.Repositories.Health;

/// <inheritdoc cref="IHealthSourceRepository"/>
/// <remarks>
/// A heart rate series can hold millions of rows, so neither read scans it. Both step through the index on tenant,
/// source and time: from one source name to the next, and to the first record of each day. <c>min</c> over the
/// records of one source would walk the tenant's history by time until it meets one, so each end is read in an order that
/// names the source as well, which stops at the first row of the index. An equality or a <c>min</c> would let PostgreSQL
/// drop the source from that order; <c>BETWEEN</c> and <c>IS NULL</c> do not. The copies of another Nocturne instance
/// are read by their origin through an index of their own, which PostgreSQL takes only for a query that names their data
/// source as a literal.
/// </remarks>
public sealed class HealthSourceRepository(INocturneDbContextFactory contexts) : IHealthSourceRepository
{
    public async Task<IReadOnlyList<HealthSourceExtent>> GetExtentsAsync(HealthMetric metric, CancellationToken ct = default)
    {
        await using var db = await contexts.CreateAsync(ct);
        var table = Table(metric);
        var sql = LiveRows.Expand($$"""
            WITH RECURSIVE named AS (
                (SELECT a.data_source FROM {{table}} a WHERE LIVE_ROWS(a) AND a.data_source IS NOT NULL
                 ORDER BY a.data_source LIMIT 1)
                UNION ALL
                SELECT (SELECT b.data_source FROM {{table}} b WHERE LIVE_ROWS(b) AND b.data_source > named.data_source
                        ORDER BY b.data_source LIMIT 1)
                FROM named WHERE named.data_source IS NOT NULL
            ),
            origins AS (
                (SELECT g.origin_source FROM {{table}} g
                 WHERE LIVE_ROWS(g) AND g.data_source = {{Copied}} AND g.origin_source IS NOT NULL
                 ORDER BY g.origin_source LIMIT 1)
                UNION ALL
                SELECT (SELECT h.origin_source FROM {{table}} h
                        WHERE LIVE_ROWS(h) AND h.data_source = {{Copied}} AND h.origin_source > origins.origin_source
                        ORDER BY h.origin_source LIMIT 1)
                FROM origins WHERE origins.origin_source IS NOT NULL
            ),
            extents AS (
                SELECT named.data_source,
                       (SELECT c.timestamp FROM {{table}} c
                        WHERE LIVE_ROWS(c) AND c.data_source BETWEEN named.data_source AND named.data_source
                        ORDER BY c.data_source DESC, c.timestamp LIMIT 1) AS oldest,
                       (SELECT d.timestamp FROM {{table}} d
                        WHERE LIVE_ROWS(d) AND d.data_source BETWEEN named.data_source AND named.data_source
                        ORDER BY d.data_source, d.timestamp DESC LIMIT 1) AS newest
                FROM named WHERE named.data_source <> {{Copied}}
                UNION ALL
                SELECT NULL,
                       (SELECT e.timestamp FROM {{table}} e WHERE LIVE_ROWS(e) AND e.data_source IS NULL
                        ORDER BY e.data_source DESC, e.timestamp LIMIT 1),
                       (SELECT f.timestamp FROM {{table}} f WHERE LIVE_ROWS(f) AND f.data_source IS NULL
                        ORDER BY f.data_source, f.timestamp DESC LIMIT 1)
                UNION ALL
                SELECT {{Copied}} || '/' || origins.origin_source,
                       (SELECT i.timestamp FROM {{table}} i
                        WHERE LIVE_ROWS(i) AND i.data_source = {{Copied}}
                          AND i.origin_source BETWEEN origins.origin_source AND origins.origin_source
                        ORDER BY i.origin_source DESC, i.timestamp LIMIT 1),
                       (SELECT j.timestamp FROM {{table}} j
                        WHERE LIVE_ROWS(j) AND j.data_source = {{Copied}}
                          AND j.origin_source BETWEEN origins.origin_source AND origins.origin_source
                        ORDER BY j.origin_source, j.timestamp DESC LIMIT 1)
                FROM origins WHERE origins.origin_source IS NOT NULL
                UNION ALL
                SELECT {{Copied}},
                       (SELECT k.timestamp FROM {{table}} k
                        WHERE LIVE_ROWS(k) AND k.data_source = {{Copied}} AND k.origin_source IS NULL
                        ORDER BY k.origin_source DESC, k.timestamp LIMIT 1),
                       (SELECT l.timestamp FROM {{table}} l
                        WHERE LIVE_ROWS(l) AND l.data_source = {{Copied}} AND l.origin_source IS NULL
                        ORDER BY l.origin_source, l.timestamp DESC LIMIT 1)
            )
            SELECT data_source AS "DataSource", oldest AS "Oldest", newest AS "Newest" FROM extents
            WHERE oldest IS NOT NULL AND newest IS NOT NULL
            """, "@tenant", "a", "b", "c", "d", "e", "f", "g", "h", "i", "j", "k", "l");
        return await db.Database
            .SqlQueryRaw<HealthSourceExtent>(sql, new NpgsqlParameter("tenant", db.TenantId))
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<HealthSourceDay>> GetDaysAsync(
        HealthMetric metric, IReadOnlyList<string?> sources, IReadOnlyList<DateTime> starts, CancellationToken ct = default)
    {
        if (sources.Count == 0 || starts.Count < 2)
            return [];

        await using var db = await contexts.CreateAsync(ct);
        var days = new List<HealthSourceDay>();
        foreach (var source in sources)
            days.AddRange(await DaysOfAsync(db, metric, source, starts, ct));
        return days;
    }

    private static async Task<List<HealthSourceDay>> DaysOfAsync(
        NocturneDbContext db, HealthMetric metric, string? source, IReadOnlyList<DateTime> starts, CancellationToken ct)
    {
        var table = Table(metric);
        var (dataSource, origin) = HealthSourceName.Parse(source);
        string OfSource(string alias) => dataSource switch
        {
            null => $"{alias}.data_source IS NULL",
            DataSources.NocturneRemoteConnector =>
                $"{alias}.data_source = {Copied} AND {alias}.origin_source {(origin is null ? "IS NULL" : "= @origin")}",
            _ => $"{alias}.data_source = @source",
        };
        var sql = LiveRows.Expand($$"""
            SELECT @source AS "DataSource", (day.number - 1)::int AS "Day", EXISTS (
                SELECT 1 FROM {{table}} b
                WHERE LIVE_ROWS(b) AND {{OfSource("b")}}
                  AND b.timestamp >= day.starts AND b.timestamp < day.ends {{CanOwn(metric, "b")}}) AS "CanOwn"
            FROM unnest(@starts, @ends) WITH ORDINALITY AS day(starts, ends, number)
            WHERE EXISTS (
                SELECT 1 FROM {{table}} a
                WHERE LIVE_ROWS(a) AND {{OfSource("a")}}
                  AND a.timestamp >= day.starts AND a.timestamp < day.ends)
            """, "@tenant", "a", "b");
        return await db.Database
            .SqlQueryRaw<HealthSourceDay>(
                sql,
                new NpgsqlParameter("tenant", db.TenantId),
                new NpgsqlParameter("source", NpgsqlDbType.Text) { Value = (object?)source ?? DBNull.Value },
                new NpgsqlParameter("origin", NpgsqlDbType.Text) { Value = (object?)origin ?? DBNull.Value },
                new NpgsqlParameter("starts", starts.SkipLast(1).ToArray()),
                new NpgsqlParameter("ends", starts.Skip(1).ToArray()))
            .ToListAsync(ct);
    }

    private const string Copied = $"'{DataSources.NocturneRemoteConnector}'";

    private static string Table(HealthMetric metric) => metric switch
    {
        HealthMetric.Steps => "step_counts",
        HealthMetric.HeartRate => "heart_rates",
        _ => throw new ArgumentOutOfRangeException(nameof(metric), metric, null),
    };

    /// <summary><see cref="StepCount.IsPossibleRunningTotal"/> in SQL, negated.</summary>
    private static string CanOwn(HealthMetric metric, string alias) => metric != HealthMetric.Steps
        ? string.Empty
        : $"""
            AND NOT (({alias}.source & {StepCount.PossibleRunningTotalFlag}) <> 0
                AND (lower(coalesce({alias}.type, '')) = '{StepCount.XDripStepsTotalType}'
                    OR coalesce({alias}.sync_identifier, '') LIKE '{StepCount.XDripStepsTotalType}:%'))
            """;
}
