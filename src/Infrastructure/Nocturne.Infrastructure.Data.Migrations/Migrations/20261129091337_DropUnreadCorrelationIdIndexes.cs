using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Drops the <c>correlation_id</c> indexes of <c>sensor_glucose</c>, <c>temp_basals</c> and
    /// <c>notes</c> (<see cref="NocturneDbContext.V4CorrelationUnindexedEntities"/>) through
    /// <see cref="ConcurrentIndexBuilder"/>: a plain drop takes an <c>AccessExclusiveLock</c> that blocks
    /// every read and write of the two largest record tables while it waits.
    /// </summary>
    public partial class DropUnreadCorrelationIdIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_temp_basals_correlation_id");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_sensor_glucose_correlation_id");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_notes_correlation_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_temp_basals_correlation_id", "ON temp_basals (correlation_id)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_sensor_glucose_correlation_id", "ON sensor_glucose (correlation_id)");
            ConcurrentIndexBuilder.Build(
                migrationBuilder, "ix_notes_correlation_id", "ON notes (correlation_id)");
        }
    }
}
