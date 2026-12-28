using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// The indexes a source's count of its device statuses without a snapshot reads. A device is cut first to the length a
    /// write now cuts it to: the column has no limit, and an index entry past 2.7 kB fails the build.
    /// </summary>
    /// <remarks>
    /// The index builds end the transaction, so a process killed in one runs the whole migration again on the next boot.
    /// </remarks>
    [OverlapSafe("It builds two indexes concurrently and shortens only device names over 256 characters. An older version reads and writes the column as before, except that the index refuses a device name of several kilobytes that does not compress.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Cuts the device name of a status without a snapshot to 256 characters, where it is longer.")]
    public partial class IndexDeviceStatusExtrasBySource : Migration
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

                        UPDATE device_status_extras SET device = left(device, 256)
                        WHERE tenant_id = t.id AND char_length(device) > 256;
                    END LOOP;
                END $$;
                """);

            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_device_status_extras_tenant_device_source",
                "ON device_status_extras (tenant_id, device, data_source) WHERE deleted_at IS NULL");
            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_device_status_extras_tenant_source_timestamp",
                "ON device_status_extras (tenant_id, data_source, \"timestamp\" DESC) WHERE deleted_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_device_status_extras_tenant_device_source");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_device_status_extras_tenant_source_timestamp");
        }
    }
}
