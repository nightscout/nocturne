using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddProvisionedTeamFlagRules : Migration
    {
        private const string Pin = "NULLIF(current_setting('app.current_subject_id', true), '')::uuid";

        private const string Manager =
            $"EXISTS (SELECT 1 FROM team_members m WHERE m.team_id = flag_rules.team_id AND m.subject_id = {Pin} AND m.kind = 'manager')";

        /// <summary>
        /// The rules of a team the instance keeps itself, the demo clinic's, written by its provisioning, which no manager
        /// of the team runs: only on a context with no subject pinned, only for the one team the transaction names in
        /// <c>app.provisioned_team_id</c> (set with <c>set_config(..., true)</c>, so it ends with the transaction), and
        /// only while a demo host names that team as its clinic.
        /// </summary>
        private const string Provisioned =
            $"(NULLIF(current_setting('app.current_subject_id', true), '') IS NULL"
            + " AND flag_rules.team_id = NULLIF(current_setting('app.provisioned_team_id', true), '')::uuid"
            + " AND EXISTS (SELECT 1 FROM tenant_demo_config c WHERE c.clinic_team_id = flag_rules.team_id))";

        private static readonly string[] ManagerCommands = ["update", "delete"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql($"""
                CREATE POLICY instance_provision ON flag_rules
                    USING {Provisioned}
                    WITH CHECK {Provisioned};
                """);

            foreach (var command in ManagerCommands)
                migrationBuilder.Sql(
                    $"ALTER POLICY manager_{command} ON flag_rules USING (subject_id = {Pin} OR {Manager} OR {Provisioned});");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var command in ManagerCommands)
                migrationBuilder.Sql($"ALTER POLICY manager_{command} ON flag_rules USING (subject_id = {Pin} OR {Manager});");

            migrationBuilder.Sql("DROP POLICY instance_provision ON flag_rules;");
        }
    }
}
