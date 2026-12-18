using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Gives <c>alert_deliveries.last_error</c> a length. A value longer than the cap is cut first, per tenant because
    /// the table is under FORCE ROW LEVEL SECURITY, so the narrowing cannot fail on a stored row.
    /// </summary>
    [NotOverlapSafe("Narrows alert_deliveries.last_error from text to varchar(1000). An older version writes a delivery's error at any length (its report endpoint and its own delivery service accept one), and the database refuses such a write once the column is narrowed. The type change also locks the table while it checks every row.")]
    public partial class CapAlertDeliveryLastError : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                DECLARE
                    t RECORD;
                BEGIN
                    FOR t IN SELECT id FROM tenants LOOP
                        PERFORM set_config('app.current_tenant_id', t.id::text, true);

                        UPDATE alert_deliveries SET last_error = left(last_error, 1000)
                        WHERE tenant_id = t.id AND char_length(last_error) > 1000;
                    END LOOP;
                END $$;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "last_error",
                table: "alert_deliveries",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "last_error",
                table: "alert_deliveries",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(1000)",
                oldMaxLength: 1000,
                oldNullable: true);
        }
    }
}
