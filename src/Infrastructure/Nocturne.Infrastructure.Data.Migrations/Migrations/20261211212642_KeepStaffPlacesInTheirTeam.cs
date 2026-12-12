using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Refuses a staff place whose <c>team_id</c> is not its group's team, on every context, or not its staff member's
    /// team, wherever the membership is readable, and deletes any place already written whose team is not its group's.
    /// The policy on <c>team_group_staff</c> checks only that the caller manages the row's <c>team_id</c>, so a staff
    /// member who manages another team could name that team on a place in a group of their own team, and the policies
    /// that read places would then show them the group.
    /// </summary>
    /// <remarks>
    /// A trigger rather than a policy that reads <c>team_members</c>: that table shows a pinned context only its own
    /// row, so such a policy would refuse a manager placing someone else. The trigger reads under the caller's policies
    /// too. A group it cannot read is not one of a team the caller manages, so it refuses the place. It checks the staff
    /// member's team only where it reads the membership: every one with no subject pinned, where every writer of places
    /// runs, and on a pinned context the caller's own, the only membership through which a place shows the caller a
    /// group. It runs after the row's policies, so a write the policies refuse is still refused for want of privilege. It
    /// names its tables with their schema and fixes its search path, since a caller's temporary table would otherwise
    /// stand in for them.
    /// </remarks>
    [NotOverlapSafe("Deletes any staff place whose team is not its group's, then adds a trigger to team_group_staff that refuses a place whose team is not its group's or its staff member's. No version writes such a place, but a deletion of existing rows and a trigger that can refuse a write are not overlap-safe.")]
    public partial class KeepStaffPlacesInTheirTeam : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DELETE FROM team_group_staff s USING team_groups g WHERE g.id = s.team_group_id AND s.team_id <> g.team_id;
                """);
            migrationBuilder.Sql("""
                CREATE FUNCTION team_group_staff_in_one_team() RETURNS trigger
                    LANGUAGE plpgsql
                    SET search_path = pg_catalog, public, pg_temp
                AS $$
                BEGIN
                    IF NEW.team_id IS DISTINCT FROM (SELECT g.team_id FROM public.team_groups g WHERE g.id = NEW.team_group_id)
                        OR EXISTS (SELECT 1 FROM public.team_members m WHERE m.id = NEW.team_member_id AND m.team_id <> NEW.team_id) THEN
                        RAISE EXCEPTION 'A staff place must be of its group''s team and its staff member''s team'
                            USING ERRCODE = 'check_violation';
                    END IF;
                    RETURN NULL;
                END
                $$;
                """);
            migrationBuilder.Sql("""
                CREATE TRIGGER in_one_team AFTER INSERT OR UPDATE ON team_group_staff
                    FOR EACH ROW EXECUTE FUNCTION team_group_staff_in_one_team();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER in_one_team ON team_group_staff;");
            migrationBuilder.Sql("DROP FUNCTION team_group_staff_in_one_team();");
        }
    }
}
