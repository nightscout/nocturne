using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddPendingIdentityLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "display_name",
                table: "subject_oidc_identities",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "login_name",
                table: "subject_oidc_identities",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "trust_email_for_account_matching",
                table: "oidc_providers",
                type: "boolean",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "pending_identity_links",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    subject_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider_id = table.Column<Guid>(type: "uuid", nullable: false),
                    oidc_subject_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    issuer = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    email = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    login_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    display_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    bound_tenant_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pending_identity_links", x => x.id);
                    table.ForeignKey(
                        name: "FK_pending_identity_links_oidc_providers_provider_id",
                        column: x => x.provider_id,
                        principalTable: "oidc_providers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_pending_identity_links_subjects_subject_id",
                        column: x => x.subject_id,
                        principalTable: "subjects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_pending_identity_links_expires_at",
                table: "pending_identity_links",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_pending_identity_links_provider_id",
                table: "pending_identity_links",
                column: "provider_id");

            migrationBuilder.CreateIndex(
                name: "IX_pending_identity_links_subject_id",
                table: "pending_identity_links",
                column: "subject_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pending_identity_links");

            migrationBuilder.DropColumn(
                name: "display_name",
                table: "subject_oidc_identities");

            migrationBuilder.DropColumn(
                name: "login_name",
                table: "subject_oidc_identities");

            migrationBuilder.DropColumn(
                name: "trust_email_for_account_matching",
                table: "oidc_providers");
        }
    }
}
