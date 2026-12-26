using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Gives each demo tenant a kind, the existing one being the host, and the host the demo clinic's team. The index
    /// goes through <see cref="ConcurrentIndexBuilder"/>, so every step before it can run twice.
    /// </summary>
    public partial class AddDemoTenantKinds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE tenant_demo_config
                    ADD COLUMN IF NOT EXISTS clinic_team_id uuid,
                    ADD COLUMN IF NOT EXISTS kind character varying(16) NOT NULL DEFAULT 'host';

                ALTER TABLE tenant_demo_config
                    DROP CONSTRAINT IF EXISTS ck_tenant_demo_config_kind,
                    ADD CONSTRAINT ck_tenant_demo_config_kind CHECK (kind IN ('host', 'person'));

                ALTER TABLE tenant_demo_config
                    DROP CONSTRAINT IF EXISTS "FK_tenant_demo_config_teams_clinic_team_id",
                    ADD CONSTRAINT "FK_tenant_demo_config_teams_clinic_team_id"
                        FOREIGN KEY (clinic_team_id) REFERENCES teams (id) ON DELETE SET NULL;
                """);

            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_tenant_demo_config_clinic_team_id", "ON tenant_demo_config (clinic_team_id)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_tenant_demo_config_clinic_team_id");

            migrationBuilder.DropForeignKey(
                name: "FK_tenant_demo_config_teams_clinic_team_id",
                table: "tenant_demo_config");

            migrationBuilder.DropCheckConstraint(
                name: "ck_tenant_demo_config_kind",
                table: "tenant_demo_config");

            migrationBuilder.DropColumn(
                name: "clinic_team_id",
                table: "tenant_demo_config");

            migrationBuilder.DropColumn(
                name: "kind",
                table: "tenant_demo_config");
        }
    }
}
