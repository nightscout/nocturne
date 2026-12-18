using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// <c>subject_pin</c> on <c>teams</c> and <c>team_members</c> is FOR ALL. PostgreSQL checks a DELETE against USING
    /// alone and an INSERT against WITH CHECK alone, so a staff member's pinned context could delete their team, and any
    /// pinned context could make its subject a member, a manager too, of any team, change its own kind or remove itself.
    /// <c>manager_delete</c> lets only a manager remove a team. A pinned context only reads memberships: the
    /// <c>unpinned_*</c> policies refuse every write to one on it, and every writer of memberships runs with no subject
    /// pinned.
    /// </summary>
    [NotOverlapSafe("Adds row level security policies to teams and team_members that refuse a context pinned to a subject from deleting a team it does not manage or writing any membership. No version writes either on such a context, but a changed policy on an existing table is not overlap-safe.")]
    public partial class NarrowPinnedTeamWrites : Migration
    {
        private const string Unpinned = "NULLIF(current_setting('app.current_subject_id', true), '') IS NULL";
        private const string Pin = "NULLIF(current_setting('app.current_subject_id', true), '')::uuid";

        private static readonly string[] MembershipCommands = ["INSERT", "UPDATE", "DELETE"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                CREATE POLICY manager_delete ON teams AS RESTRICTIVE FOR DELETE
                    USING ({Unpinned} OR EXISTS (SELECT 1 FROM team_members m WHERE m.team_id = teams.id AND m.subject_id = {Pin} AND m.kind = 'manager'));
                """);

            foreach (var command in MembershipCommands)
                migrationBuilder.Sql($"""
                    CREATE POLICY unpinned_{command.ToLowerInvariant()} ON team_members AS RESTRICTIVE FOR {command}
                        {(command == "INSERT" ? "WITH CHECK" : "USING")} ({Unpinned});
                    """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var command in MembershipCommands)
                migrationBuilder.Sql($"DROP POLICY unpinned_{command.ToLowerInvariant()} ON team_members;");

            migrationBuilder.Sql("DROP POLICY manager_delete ON teams;");
        }
    }
}
