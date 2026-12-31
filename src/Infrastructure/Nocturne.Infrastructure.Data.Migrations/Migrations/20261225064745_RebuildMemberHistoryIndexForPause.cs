using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Rebuilds the member-change indexes on <c>auth_audit_log</c> with the pause and resume rows in their filter.
    /// Apart from the migration that adds the columns, since a build outside a transaction can be interrupted, and a
    /// retry must not add them twice.
    /// </summary>
    [OverlapSafe("The new filter holds every event type an older version reads, so its reads still use the indexes; while they are rebuilt, the member history reads the table without them.")]
    public partial class RebuildMemberHistoryIndexForPause : Migration
    {
        private const string Before = "event_type IN ('role_assigned', 'role_removed', 'history_limit_changed', 'access_end_changed', 'role_permissions_changed', 'member_joined', 'member_removed', 'team_access_given', 'team_access_stopped', 'team_access_changed', 'team_staff_approved', 'team_staff_declined', 'team_staff_rule_changed', 'team_staff_blocked', 'team_staff_unblocked', 'team_group_person_added', 'team_group_person_removed', 'team_group_staff_added', 'team_group_staff_removed', 'team_group_deleted', 'team_staff_reach_changed')";

        private const string After = "event_type IN ('role_assigned', 'role_removed', 'history_limit_changed', 'access_end_changed', 'role_permissions_changed', 'member_joined', 'member_removed', 'member_paused', 'member_resumed', 'team_access_given', 'team_access_stopped', 'team_access_changed', 'team_staff_approved', 'team_staff_declined', 'team_staff_rule_changed', 'team_staff_blocked', 'team_staff_unblocked', 'team_group_person_added', 'team_group_person_removed', 'team_group_staff_added', 'team_group_staff_removed', 'team_group_deleted', 'team_staff_reach_changed')";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) => Rebuild(migrationBuilder, After);

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) => Rebuild(migrationBuilder, Before);

        private static void Rebuild(MigrationBuilder migrationBuilder, string memberChanges)
        {
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_auth_audit_log_tenant_member_changes");
            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_auth_audit_log_tenant_member_changes",
                $"ON auth_audit_log (tenant_id, created_at DESC, id DESC) WHERE {memberChanges}");
            ConcurrentIndexBuilder.Drop(migrationBuilder, "ix_auth_audit_log_tenant_target_member_changes");
            ConcurrentIndexBuilder.Build(
                migrationBuilder,
                "ix_auth_audit_log_tenant_target_member_changes",
                $"ON auth_audit_log (tenant_id, target_subject_id, created_at DESC, id DESC) WHERE {memberChanges}");
        }
    }
}
