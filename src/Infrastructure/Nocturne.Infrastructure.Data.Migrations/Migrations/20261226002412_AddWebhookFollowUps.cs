using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Whether a webhook channel is told that an alert it got has ended or was acknowledged, off for every
    /// stored one, and on a delivery when its channel was told of the end.
    /// </summary>
    [OverlapSafe]
    public partial class AddWebhookFollowUps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "sends_follow_ups",
                table: "alert_rule_channels",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "resolved_told_at",
                table: "alert_deliveries",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "sends_follow_ups",
                table: "alert_rule_channels");

            migrationBuilder.DropColumn(
                name: "resolved_told_at",
                table: "alert_deliveries");
        }
    }
}
