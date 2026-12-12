using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Refuses an UPDATE that changes the owner of a team-owned row, for every role. A policy cannot compare a row's old
    /// and new values, so a manager of two teams could move a row between them, or a rule between a team and themselves,
    /// past the owner's limit lock and with no row in the team's history. A row changes owner only by being deleted and
    /// written again.
    /// </summary>
    /// <remarks>
    /// The triggers run after the row's policies, so a move the policies refuse is still refused for want of privilege.
    /// </remarks>
    [NotOverlapSafe("Adds triggers to team_groups, team_group_people, team_group_staff and flag_rules that refuse an update changing a row's owning team, group or subject. No version makes such an update, but a trigger that can refuse a write is not overlap-safe.")]
    public partial class RefuseTeamRowOwnerChanges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE FUNCTION refuse_owner_change() RETURNS trigger
                    LANGUAGE plpgsql
                    SET search_path = pg_catalog, public, pg_temp
                AS $$
                BEGIN
                    RAISE EXCEPTION 'The owner of a row of % cannot change', TG_TABLE_NAME
                        USING ERRCODE = 'check_violation';
                END
                $$;
                """);

            migrationBuilder.Sql("""
                CREATE TRIGGER owner_fixed AFTER UPDATE ON team_groups
                    FOR EACH ROW WHEN (OLD.team_id IS DISTINCT FROM NEW.team_id)
                    EXECUTE FUNCTION refuse_owner_change();
                CREATE TRIGGER owner_fixed AFTER UPDATE ON team_group_people
                    FOR EACH ROW WHEN (OLD.team_group_id IS DISTINCT FROM NEW.team_group_id)
                    EXECUTE FUNCTION refuse_owner_change();
                CREATE TRIGGER owner_fixed AFTER UPDATE ON team_group_staff
                    FOR EACH ROW WHEN (OLD.team_group_id IS DISTINCT FROM NEW.team_group_id OR OLD.team_id IS DISTINCT FROM NEW.team_id)
                    EXECUTE FUNCTION refuse_owner_change();
                CREATE TRIGGER owner_fixed AFTER UPDATE ON flag_rules
                    FOR EACH ROW WHEN (OLD.subject_id IS DISTINCT FROM NEW.subject_id OR OLD.team_id IS DISTINCT FROM NEW.team_id)
                    EXECUTE FUNCTION refuse_owner_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER owner_fixed ON team_groups;
                DROP TRIGGER owner_fixed ON team_group_people;
                DROP TRIGGER owner_fixed ON team_group_staff;
                DROP TRIGGER owner_fixed ON flag_rules;
                DROP FUNCTION refuse_owner_change();
                """);
        }
    }
}
