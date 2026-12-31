using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Joins the device statuses and meals that were sent as one document and are stored under several correlation ids,
    /// because an uploader limited to the last 24 hours sent an old one again without seeing its stored rows. The live
    /// snapshots of a status, and the live bolus and carb intake of a meal, get one correlation id when they have one
    /// legacy id and one time. Halves with different times stay apart, as no row says which time is right.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A status takes the id of its first stored snapshot. An id that another row of the status holds at another time
    /// goes before it, so that the join takes no row away from one it is with. An id that a row of another legacy id
    /// holds, live or deleted, is not used, since <c>CorrelationIdRepair</c> can take it apart: with
    /// no other left the status gets a new one. The extras rows and sensor state reports of a replaced id name no
    /// status, so they follow by their time, and stay where a snapshot of another status has that id and time.
    /// </para>
    /// <para>
    /// A meal takes the id of its bolus. The rows on the replaced id follow when they have the legacy id of the meal or
    /// none. An id of the bolus that is batch damage as <c>CorrelationIdRepair</c> tells it is replaced as well: that
    /// repair moves no row without a legacy id, and would leave those that had followed. A meal stays split when either
    /// id is on another live bolus or carb intake, since the join could pair the wrong amounts.
    /// </para>
    /// <para>
    /// Each changed row moves its <c>sys_updated_at</c>, <see cref="NocturneDbContext.SystemTimestampGroupSize"/> rows of a
    /// table to a millisecond, so that a history client reads the joined record. A tenant with a split raises
    /// one notice of what was joined and what stayed apart. Running it again changes nothing. <c>Down</c> does nothing:
    /// which rows were apart is not kept.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Rewrites correlation_id on existing device status and meal rows. A build still serving can be one that splits a record an uploader limited to 24 hours sends again, which nothing revisits.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Gives the rows of one split device status or meal one correlation id and moves sys_updated_at. correlation_id is a link between records: no insulin, carbs, time, duration or rate and no identity column.")]
    public partial class JoinSplitStatusesAndMeals : Migration
    {
        private static readonly string[] Snapshots = ["aps_snapshots", "pump_snapshots", "uploader_snapshots"];

        private static readonly string[] SnapshotParts = ["device_status_extras", "sensor_state_reports"];

        private static readonly string[] MealCompanions =
            ["bolus_calculations", "bg_checks", "notes", "device_events", "temp_basals"];

        /// <summary>The tables <c>CorrelationIdRepair</c> tells a shared id by.</summary>
        private static readonly string[] Keyed =
        [
            .. Snapshots, "sensor_glucose", "meter_glucose", "calibrations", "boluses", "carb_intakes",
            .. MealCompanions, "profile_activations",
        ];

        /// <summary><see cref="LegacyIdCase.Stored"/> of a legacy id column.</summary>
        private static string Key(string column) =>
            $"CASE WHEN length({column}) IN (32, 36) AND {column} ~ '{LegacyIdCase.UuidShapedPattern}' THEN lower({column}) ELSE {column} END";

        private static string Each(string[] tables, string separator, Func<string, string> sql) =>
            string.Join(separator, tables.Select(sql));

        private static string LiveRows(string table) => $"""
            SELECT '{table}' AS tbl, id, correlation_id AS cid, {Key("legacy_id")} AS key, "timestamp" AS at, sys_created_at AS created
            FROM {table}
            WHERE tenant_id = t.id AND deleted_at IS NULL AND correlation_id IS NOT NULL AND legacy_id <> ''
            """;

        /// <summary>Moves the rows of <paramref name="table"/> that <paramref name="changes"/> names from its <c>cid</c> to its <c>target</c>.</summary>
        private static string Rewrite(string table, string changes) => $"""
            {table}_joined AS (
                UPDATE {table} x
                SET correlation_id = c.target,
                    sys_updated_at = stamped_at + ((c.position - 1) / {NocturneDbContext.SystemTimestampGroupSize}) * interval '1 millisecond'
                FROM {changes} c
                WHERE c.tbl = '{table}' AND x.tenant_id = t.id AND x.id = c.id AND x.correlation_id = c.cid
                RETURNING x.id)
            """;

        internal static readonly string JoinSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                stamped_at timestamptz := date_trunc('milliseconds', now());
                statuses bigint;
                snapshots bigint;
                parts bigint;
                parts_unclear bigint;
                statuses_other_time bigint;
                meals bigint;
                meal_rows bigint;
                meals_shared bigint;
                meals_other_time bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH stored AS MATERIALIZED (
                        {{Each(Snapshots, "\nUNION ALL\n", LiveRows)}}),
                    several AS MATERIALIZED (
                        SELECT key FROM stored GROUP BY key HAVING min(cid::text) <> max(cid::text)),
                    candidates AS MATERIALIZED (
                        SELECT s.* FROM stored s JOIN several USING (key)),
                    split AS MATERIALIZED (
                        SELECT key, at FROM candidates GROUP BY key, at HAVING min(cid::text) <> max(cid::text)),
                    times AS MATERIALIZED (
                        SELECT key, cid, min(at) <> max(at) AS held_at_another_time FROM candidates GROUP BY key, cid),
                    members AS MATERIALIZED (
                        SELECT c.*, times.held_at_another_time
                        FROM candidates c JOIN split USING (key, at) JOIN times USING (key, cid)),
                    shared AS MATERIALIZED (
                        {{Each(Keyed, "\nUNION\n", table => $"""
                            SELECT m.key, m.cid FROM members m
                            JOIN {table} o ON o.tenant_id = t.id AND o.correlation_id = m.cid
                            WHERE o.legacy_id <> '' AND {Key("o.legacy_id")} <> m.key
                            """)}}),
                    targets AS MATERIALIZED (
                        SELECT m.key, m.at, coalesce(
                            (array_agg(m.cid ORDER BY m.held_at_another_time DESC, m.created, m.id) FILTER (WHERE s.cid IS NULL))[1],
                            {{AddJobLedger.UuidV7}}) AS target
                        FROM members m LEFT JOIN shared s ON s.key = m.key AND s.cid = m.cid
                        GROUP BY m.key, m.at),
                    changes AS MATERIALIZED (
                        SELECT m.tbl, m.id, m.key, m.at, m.cid, g.target,
                               row_number() OVER (PARTITION BY m.tbl ORDER BY m.id) AS position
                        FROM members m JOIN targets g USING (key, at)
                        WHERE m.cid <> g.target),
                    replaced AS MATERIALIZED (
                        SELECT DISTINCT key, at, cid, target FROM changes),
                    unclear AS MATERIALIZED (
                        {{Each(Snapshots, "\nUNION\n", table => $"""
                            SELECT r.cid, r.at FROM replaced r
                            JOIN {table} o ON o.tenant_id = t.id AND o.correlation_id = r.cid AND o."timestamp" = r.at
                            WHERE {Key("o.legacy_id")} IS DISTINCT FROM r.key
                            """)}}),
                    held_parts AS MATERIALIZED (
                        {{Each(SnapshotParts, "\nUNION ALL\n", table => $"""
                            SELECT '{table}' AS tbl, p.id, p.correlation_id AS cid, p."timestamp" AS at
                            FROM {table} p
                            WHERE p.tenant_id = t.id AND p.deleted_at IS NULL
                              AND (p.correlation_id, p."timestamp") IN (SELECT cid, at FROM replaced)
                            """)}}),
                    part_changes AS MATERIALIZED (
                        SELECT p.tbl, p.id, p.cid, r.target, row_number() OVER (PARTITION BY p.tbl ORDER BY p.id) AS position
                        FROM held_parts p JOIN replaced r USING (cid, at)
                        WHERE NOT EXISTS (SELECT 1 FROM unclear u WHERE u.cid = p.cid AND u.at = p.at)),
                    {{Each(Snapshots, ",\n", table => Rewrite(table, "changes"))}},
                    {{Each(SnapshotParts, ",\n", table => Rewrite(table, "part_changes"))}}
                    SELECT (SELECT count(*) FROM targets),
                           {{Each(Snapshots, " + ", table => $"(SELECT count(*) FROM {table}_joined)")}},
                           {{Each(SnapshotParts, " + ", table => $"(SELECT count(*) FROM {table}_joined)")}},
                           (SELECT count(*) FROM held_parts p JOIN unclear u USING (cid, at)),
                           (SELECT count(*) FROM (
                               SELECT c.key FROM candidates c LEFT JOIN targets g USING (key, at)
                               GROUP BY c.key
                               HAVING min(coalesce(g.target, c.cid)::text) <> max(coalesce(g.target, c.cid)::text)) apart)
                    INTO statuses, snapshots, parts, parts_unclear, statuses_other_time;

                    WITH bolus AS MATERIALIZED (
                        {{LiveRows("boluses")}}),
                    carbs AS MATERIALIZED (
                        {{LiveRows("carb_intakes")}}),
                    halves AS MATERIALIZED (
                        SELECT b.key, b.at = c.at AS same_time, b.id AS bolus_id, b.cid AS bolus_cid, c.id AS carbs_id, c.cid
                        FROM bolus b JOIN carbs c USING (key)
                        WHERE b.cid <> c.cid),
                    ids AS MATERIALIZED (
                        SELECT bolus_cid AS cid FROM halves WHERE same_time UNION SELECT cid FROM halves WHERE same_time),
                    doses AS MATERIALIZED (
                        SELECT o.id, o.correlation_id AS cid FROM ids JOIN boluses o ON o.tenant_id = t.id AND o.correlation_id = ids.cid AND o.deleted_at IS NULL
                        UNION ALL
                        SELECT o.id, o.correlation_id FROM ids JOIN carb_intakes o ON o.tenant_id = t.id AND o.correlation_id = ids.cid AND o.deleted_at IS NULL),
                    clear AS MATERIALIZED (
                        SELECT h.* FROM halves h
                        WHERE h.same_time
                          AND NOT EXISTS (SELECT 1 FROM doses d WHERE d.cid = h.bolus_cid AND d.id <> h.bolus_id)
                          AND NOT EXISTS (SELECT 1 FROM doses d WHERE d.cid = h.cid AND d.id <> h.carbs_id)
                          AND NOT EXISTS (
                            SELECT 1 FROM halves o
                            WHERE o.key = h.key AND (o.bolus_id, o.carbs_id) <> (h.bolus_id, h.carbs_id))),
                    damaged AS MATERIALIZED (
                        SELECT cid FROM (
                            {{Each(Keyed, "\nUNION ALL\n", table => $"""
                                SELECT c.bolus_cid AS cid, {Key("o.legacy_id")} <> c.key AS of_another,
                                       {ConnectorWrittenRows.SqlPredicate(table, "o.data_source", "o.legacy_id")} AS linked
                                FROM clear c JOIN {table} o ON o.tenant_id = t.id AND o.correlation_id = c.bolus_cid
                                WHERE o.legacy_id <> ''
                                """)}}) held
                        GROUP BY cid HAVING bool_or(of_another) AND NOT bool_or(linked)),
                    joined AS MATERIALIZED (
                        SELECT c.*, CASE WHEN d.cid IS NULL THEN c.bolus_cid ELSE {{AddJobLedger.UuidV7}} END AS target
                        FROM clear c LEFT JOIN damaged d ON d.cid = c.bolus_cid),
                    changes AS MATERIALIZED (
                        SELECT tbl, id, cid, target, row_number() OVER (PARTITION BY tbl ORDER BY id) AS position
                        FROM (
                            SELECT 'carb_intakes' AS tbl, carbs_id AS id, cid, target FROM joined
                            UNION ALL
                            SELECT 'boluses', bolus_id, bolus_cid, target FROM joined WHERE target <> bolus_cid
                            UNION ALL
                            {{Each(MealCompanions, "\nUNION ALL\n", table => $"""
                                SELECT '{table}', o.id, j.cid, j.target FROM joined j
                                JOIN {table} o ON o.tenant_id = t.id AND o.correlation_id = j.cid AND o.deleted_at IS NULL
                                WHERE coalesce(o.legacy_id, '') = '' OR {Key("o.legacy_id")} = j.key
                                UNION ALL
                                SELECT '{table}', o.id, j.bolus_cid, j.target FROM joined j
                                JOIN {table} o ON o.tenant_id = t.id AND o.correlation_id = j.bolus_cid AND o.deleted_at IS NULL
                                WHERE j.target <> j.bolus_cid AND {Key("o.legacy_id")} = j.key
                                """)}}) moved),
                    {{Each(["boluses", "carb_intakes", .. MealCompanions], ",\n", table => Rewrite(table, "changes"))}}
                    SELECT (SELECT count(*) FROM joined),
                           {{Each(["boluses", "carb_intakes", .. MealCompanions], " + ", table => $"(SELECT count(*) FROM {table}_joined)")}},
                           (SELECT count(DISTINCT key) FROM halves WHERE same_time) - (SELECT count(*) FROM joined),
                           (SELECT count(*) FROM (SELECT key FROM halves GROUP BY key HAVING NOT bool_or(same_time)) apart)
                    INTO meals, meal_rows, meals_shared, meals_other_time;

                    IF statuses + statuses_other_time + meals + meals_shared + meals_other_time > 0 THEN
                        RAISE NOTICE 'Split records in tenant %: joined % device statuses (% snapshots, % extras rows and sensor state reports moved) and % meals (% rows moved); left apart % device statuses and % meals with different times, % meals whose correlation id another dose has, and % extras rows and sensor state reports with several owners',
                            t.id, statuses, snapshots, parts, meals, meal_rows, statuses_other_time, meals_other_time, meals_shared, parts_unclear;
                    END IF;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(JoinSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
