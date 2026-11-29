using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGoals : Migration
    {
        /// <summary>
        /// Gives <c>goals.write</c> to every built-in Admin, Caretaker and Clinician that lacks it, edited or not, as
        /// AddSleepPermissionAtomsToSeedRoles gave the sleep atoms. A second run changes nothing.
        /// </summary>
        internal const string GrantSql = """
            UPDATE tenant_roles
            SET permissions = permissions || '["goals.write"]'::jsonb
            WHERE slug IN ('admin', 'caretaker', 'clinician') AND is_system
              AND NOT permissions @> '["goals.write"]'::jsonb;
            """;

        internal const string RevokeSql = """
            UPDATE tenant_roles
            SET permissions = permissions - 'goals.write'
            WHERE slug IN ('admin', 'caretaker', 'clinician') AND is_system
              AND permissions @> '["goals.write"]'::jsonb;
            """;

        /// <inheritdoc />
        /// <remarks>No per-tenant loop for the grant: <c>tenant_roles</c> carries no row level security policy.</remarks>
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "goals",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    dataset = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    field = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    days = table.Column<int>(type: "integer", nullable: false),
                    comparison = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    value = table.Column<double>(type: "double precision", nullable: false),
                    due_on = table.Column<DateOnly>(type: "date", nullable: true),
                    state = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    previous_goal_id = table.Column<Guid>(type: "uuid", nullable: true),
                    proposed_by = table.Column<Guid>(type: "uuid", nullable: true),
                    agreed_by = table.Column<Guid>(type: "uuid", nullable: true),
                    agreed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ended_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    writer_grant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "CURRENT_TIMESTAMP"),
                    deleted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deleted_by_user = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_goals", x => x.id);
                    table.CheckConstraint("ck_goals_agreed_at", "(agreed_at IS NULL) = (state IN ('proposed', 'declined'))");
                    table.CheckConstraint("ck_goals_comparison", "comparison IN ('at_least', 'at_most')");
                    table.CheckConstraint("ck_goals_days", "days BETWEEN 1 AND 90");
                    table.CheckConstraint("ck_goals_ended_at", "(ended_at IS NULL) = (state IN ('proposed', 'active'))");
                    table.CheckConstraint("ck_goals_state", "state IN ('proposed', 'active', 'reached', 'retired', 'declined')");
                    table.CheckConstraint("ck_goals_value", "value >= 0");
                    table.ForeignKey(
                        name: "FK_goals_goals_previous_goal_id",
                        column: x => x.previous_goal_id,
                        principalTable: "goals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_goals_subjects_agreed_by",
                        column: x => x.agreed_by,
                        principalTable: "subjects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_goals_subjects_proposed_by",
                        column: x => x.proposed_by,
                        principalTable: "subjects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_goals_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "goal_events",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    goal_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    subject_id = table.Column<Guid>(type: "uuid", nullable: true),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_goal_events", x => x.id);
                    table.CheckConstraint("ck_goal_events_kind", "kind IN ('set', 'proposed', 'agreed', 'declined', 'reached', 'retired', 'replaced')");
                    table.ForeignKey(
                        name: "FK_goal_events_goals_goal_id",
                        column: x => x.goal_id,
                        principalTable: "goals",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_goal_events_subjects_subject_id",
                        column: x => x.subject_id,
                        principalTable: "subjects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_goal_events_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            foreach (var table in new[] { "goals", "goal_events" })
            {
                migrationBuilder.Sql($"ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;");
                migrationBuilder.Sql($"ALTER TABLE {table} FORCE ROW LEVEL SECURITY;");
                migrationBuilder.Sql(
                    $"""
                    DROP POLICY IF EXISTS tenant_isolation ON {table};
                    CREATE POLICY tenant_isolation ON {table}
                        USING (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid)
                        WITH CHECK (tenant_id = NULLIF(current_setting('app.current_tenant_id', true), '')::uuid);
                    """);
            }

            migrationBuilder.Sql(GrantSql);

            migrationBuilder.CreateIndex(
                name: "IX_goal_events_goal_id",
                table: "goal_events",
                column: "goal_id");

            migrationBuilder.CreateIndex(
                name: "IX_goal_events_subject_id",
                table: "goal_events",
                column: "subject_id");

            migrationBuilder.CreateIndex(
                name: "IX_goal_events_tenant_id",
                table: "goal_events",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ux_goal_events_one_reached",
                table: "goal_events",
                column: "goal_id",
                unique: true,
                filter: "kind = 'reached'");

            migrationBuilder.CreateIndex(
                name: "IX_goals_agreed_by",
                table: "goals",
                column: "agreed_by");

            migrationBuilder.CreateIndex(
                name: "IX_goals_previous_goal_id",
                table: "goals",
                column: "previous_goal_id");

            migrationBuilder.CreateIndex(
                name: "IX_goals_proposed_by",
                table: "goals",
                column: "proposed_by");

            migrationBuilder.CreateIndex(
                name: "IX_goals_tenant_id",
                table: "goals",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ux_goals_one_active_per_fact",
                table: "goals",
                columns: new[] { "tenant_id", "dataset", "field" },
                unique: true,
                filter: "state = 'active' AND deleted_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RevokeSql);

            migrationBuilder.DropTable(
                name: "goal_events");

            migrationBuilder.DropTable(
                name: "goals");
        }
    }
}
