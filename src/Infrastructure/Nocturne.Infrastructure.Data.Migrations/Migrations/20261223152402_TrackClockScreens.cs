using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [NotOverlapSafe("Drops clock_faces.last_visible_at. An older version that has the column in its model fails every read of a clock.")]
    public partial class TrackClockScreens : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "last_visible_at",
                table: "clock_faces");

            migrationBuilder.AddColumn<string>(
                name: "screens",
                table: "clock_faces",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "screens",
                table: "clock_faces");

            migrationBuilder.AddColumn<DateTime>(
                name: "last_visible_at",
                table: "clock_faces",
                type: "timestamp with time zone",
                nullable: true);
        }
    }
}
