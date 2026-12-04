using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWrappedLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "wrapped_links",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_by_subject_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    year = table.Column<int>(type: "integer", nullable: false),
                    slide_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    final = table.Column<bool>(type: "boolean", nullable: false),
                    format_version = table.Column<int>(type: "integer", nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: true),
                    referral_link = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    token_encrypted = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    revoked_by_subject_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_wrapped_links", x => x.id);
                    table.CheckConstraint("ck_wrapped_links_kind", "(kind = 'story' AND slide_kind IS NULL) OR (kind = 'card' AND slide_kind IS NOT NULL)");
                    table.CheckConstraint("ck_wrapped_links_revoked", "revoked_at IS NOT NULL OR payload IS NOT NULL");
                    table.ForeignKey(
                        name: "FK_wrapped_links_subjects_created_by_subject_id",
                        column: x => x.created_by_subject_id,
                        principalTable: "subjects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_wrapped_links_subjects_revoked_by_subject_id",
                        column: x => x.revoked_by_subject_id,
                        principalTable: "subjects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_wrapped_links_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "wrapped_link_images",
                columns: table => new
                {
                    link_id = table.Column<Guid>(type: "uuid", nullable: false),
                    format = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    data = table.Column<byte[]>(type: "bytea", nullable: false),
                    content_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    byte_size = table.Column<int>(type: "integer", nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_wrapped_link_images", x => new { x.link_id, x.format });
                    table.CheckConstraint("ck_wrapped_link_images_format", "format IN ('card', 'preview')");
                    table.ForeignKey(
                        name: "FK_wrapped_link_images_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_wrapped_link_images_wrapped_links_link_id",
                        column: x => x.link_id,
                        principalTable: "wrapped_links",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "wrapped_link_routes",
                columns: table => new
                {
                    token_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    link_id = table.Column<Guid>(type: "uuid", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_wrapped_link_routes", x => x.token_hash);
                    table.ForeignKey(
                        name: "FK_wrapped_link_routes_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_wrapped_link_routes_wrapped_links_link_id",
                        column: x => x.link_id,
                        principalTable: "wrapped_links",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            // wrapped_link_routes stays a platform table: a token resolves through it before any tenant is known.
            foreach (var table in new[] { "wrapped_links", "wrapped_link_images" })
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

            migrationBuilder.CreateIndex(
                name: "IX_wrapped_link_images_tenant_id",
                table: "wrapped_link_images",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_wrapped_link_routes_expires_at",
                table: "wrapped_link_routes",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_wrapped_link_routes_tenant_id",
                table: "wrapped_link_routes",
                column: "tenant_id");

            migrationBuilder.CreateIndex(
                name: "ux_wrapped_link_routes_link",
                table: "wrapped_link_routes",
                column: "link_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_wrapped_links_created_by_subject_id",
                table: "wrapped_links",
                column: "created_by_subject_id");

            migrationBuilder.CreateIndex(
                name: "IX_wrapped_links_revoked_by_subject_id",
                table: "wrapped_links",
                column: "revoked_by_subject_id");

            migrationBuilder.CreateIndex(
                name: "ix_wrapped_links_tenant_year",
                table: "wrapped_links",
                columns: new[] { "tenant_id", "year" });

            migrationBuilder.CreateIndex(
                name: "ux_wrapped_links_live",
                table: "wrapped_links",
                columns: new[] { "tenant_id", "created_by_subject_id", "year", "kind", "slide_kind" },
                unique: true,
                filter: "revoked_at IS NULL")
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "wrapped_link_images");

            migrationBuilder.DropTable(
                name: "wrapped_link_routes");

            migrationBuilder.DropTable(
                name: "wrapped_links");
        }
    }
}
