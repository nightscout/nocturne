using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models.V4;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Sets <c>closed_loop</c> on the stored Trio and AAPS snapshots from what their uploader reported, by the
    /// rules of <see cref="OrefClosedLoop"/>: Trio from the <c>dosingMode</c> kept in
    /// <c>additional_properties</c>, AAPS from the <c>pump_status</c> of the pump snapshot of the same device
    /// status. A snapshot stored before AAPS was told apart from OpenAPS is labelled <c>OpenAps</c>, so those
    /// are read by the AAPS table too: no other uploader sends one of its strings.
    /// </summary>
    /// <remarks>
    /// Only a row with no value takes one, and one whose mode is unknown keeps none. Each tenant and system
    /// is walked a page at a time, committing each page; FORCE ROW LEVEL SECURITY hides a tenant's rows until
    /// its tenant is set, and the setting is local to a transaction, so it is set again after every
    /// <c>COMMIT</c>. <c>sys_updated_at</c> is left as it is: no served document carries the flag. Running it
    /// again changes nothing. <c>Down</c> clears nothing, since the earlier build reads a null as closed.
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets aps_snapshots.closed_loop, where it was null, from the dosing mode or pump status the uploader reported. The flag is not served and sys_updated_at is left alone; no identity column.")]
    public partial class BackfillOrefClosedLoop : Migration
    {
        internal const int PageSize = 20_000;

        internal static string TrioSql { get; } = PagedSql(["Trio"], $$"""
            UPDATE aps_snapshots s
            SET closed_loop = m.closed
            FROM (VALUES {{ValuesOf(OrefClosedLoop.TrioDosingModes)}}) AS m(mode, closed)
            WHERE s.tenant_id = t.id AND s.aps_system = sys AND s.deleted_at IS NULL
              AND ("timestamp", id) > (after_at, after_id) AND ("timestamp", id) <= (last_at, last_id)
              AND s.closed_loop IS NULL
              AND s.additional_properties #>> '{uploaded:openaps,dosingMode}' = m.mode;
            """);

        internal static string AapsSql { get; } = PagedSql(["AndroidAps", "OpenAps"], $$"""
            UPDATE aps_snapshots s
            SET closed_loop = m.closed
            FROM pump_snapshots p, (VALUES {{ValuesOf(OrefClosedLoop.AapsPumpStatuses)}}) AS m(status, closed)
            WHERE s.tenant_id = t.id AND s.aps_system = sys AND s.deleted_at IS NULL
              AND (s."timestamp", s.id) > (after_at, after_id) AND (s."timestamp", s.id) <= (last_at, last_id)
              AND s.closed_loop IS NULL
              AND p.tenant_id = s.tenant_id AND p.deleted_at IS NULL AND p.correlation_id = s.correlation_id
              AND p.pump_status = m.status;
            """);

        internal static string ValuesOf(IReadOnlyDictionary<string, bool> table) =>
            string.Join(", ", table.Select(entry => $"('{entry.Key.Replace("'", "''")}', {(entry.Value ? "true" : "false")})"));

        /// <summary>Pages on <c>ix_aps_snapshots_tenant_algorithm_timestamp</c>, whose key the update leaves alone.</summary>
        private static string PagedSql(string[] systems, string update) => $$"""
            DO $$
            DECLARE
                t RECORD;
                sys text;
                after_at timestamptz;
                after_id uuid;
                last_at timestamptz;
                last_id uuid;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    FOREACH sys IN ARRAY ARRAY[{{string.Join(", ", systems.Select(system => $"'{system}'"))}}] LOOP
                        after_at := '-infinity';
                        after_id := '00000000-0000-0000-0000-000000000000';
                        LOOP
                            PERFORM set_config('app.current_tenant_id', t.id::text, true);

                            last_at := NULL;
                            last_id := NULL;
                            SELECT "timestamp", id INTO last_at, last_id
                            FROM (
                                SELECT "timestamp", id FROM aps_snapshots
                                WHERE tenant_id = t.id AND aps_system = sys AND deleted_at IS NULL AND closed_loop IS NULL
                                  AND ("timestamp", id) > (after_at, after_id)
                                ORDER BY "timestamp", id
                                LIMIT {{PageSize}}) page
                            ORDER BY "timestamp" DESC, id DESC
                            LIMIT 1;
                            EXIT WHEN last_id IS NULL;

                            {{update}}

                            after_at := last_at;
                            after_id := last_id;
                            COMMIT;
                        END LOOP;
                    END LOOP;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(TrioSql, suppressTransaction: true);
            migrationBuilder.Sql(AapsSql, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
