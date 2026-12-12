using System.Text.RegularExpressions;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// An account of another server may hold data roles only, which <c>MembershipReasons</c> enforces where
/// a role is given and where a role is edited, and every read counts its permissions as data only
/// (<see cref="MemberPermissions.CountedFor"/>). A migration writes role permissions with neither check,
/// so one that adds a permission of <see cref="Scope.AdministrativePermissions"/> to an existing role can
/// leave a remote account holding a role that is not data only: nothing is granted, but the stored row
/// disagrees with the rule.
/// <para>
/// A migration after the baseline that does so must say how it handles those holders: a
/// <c>DELETE FROM</c> both <c>tenant_member_reason_roles</c> and <c>tenant_member_roles</c> that reads the
/// account's <c>kind</c>, or an entry in <see cref="HandledByReason"/> naming why no remote account can hold the
/// role. Both tables are needed because a role is held on the row or on a reason
/// (<c>MembershipReasons.RefuseRemoteHoldersAsync</c> checks the union), and neither cleanup holds alone: for
/// a member whose only reason is direct the row wins and <c>MembershipReasons.AlignWithRow</c> copies the
/// row's roles back into the reason, so a reason-only cleanup is undone; for a member whose reasons win, a
/// row-only cleanup is projected again. The permissions come from <see cref="Scope.AdministrativePermissions"/> itself.
/// </para>
/// <para>
/// Shapes this cannot see, which review has to catch: a permission added through <c>jsonb_set</c>,
/// <c>jsonb_insert</c>, <c>jsonb_build_array(...)</c>, <c>to_jsonb(...)</c> or the <c>UpdateData</c> builder
/// rather than a double-quoted permission in the <c>SET</c> clause; a role row inserted with the
/// permission rather than updated; and an <c>UPDATE</c> whose target or permission is an interpolated hole.
/// The whole source is read, not only <c>Up</c>, because the SQL sits in constants, so a <c>Down</c> that
/// adds one back reads as an offender and needs an entry too.
/// </para>
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class RemoteHolderRoleWideningGuardTests
{
    /// <summary>
    /// Migrations that add an administrative permission to a role and do not clean up remote holders,
    /// each with the reason none can hold it.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> HandledByReason = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["20261202220526_GrantSettingsAdminToAdminRoles"] =
            "The built-in Admin role already holds members.manage and roles.manage, so it was never data only and no remote account could be given it.",
    };

    private static readonly Regex RoleUpdate = new(
        @"(?=UPDATE\s+(\S+)\s([^;]*))", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex Where = new(@"\bWHERE\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Quoted = new(@"""([^""\s]+)""", RegexOptions.Compiled);

    private static readonly Regex ReasonRoleCleanup = new(
        @"DELETE\s+FROM\s+tenant_member_reason_roles\b[^;]*\bkind\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex MemberRoleCleanup = new(
        @"DELETE\s+FROM\s+tenant_member_roles\b[^;]*\bkind\b",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static bool CleansUpRemoteHolders(string source)
    {
        var unescaped = MigrationSourceFiles.Unescaped(source);
        return ReasonRoleCleanup.IsMatch(unescaped) && MemberRoleCleanup.IsMatch(unescaped);
    }

    /// <summary>
    /// The administrative permissions <paramref name="source"/> adds to <c>tenant_roles</c>: those quoted in
    /// the <c>SET</c> clause of an <c>UPDATE</c>.
    /// </summary>
    private static IReadOnlyList<string> AdministrativePermissionsAdded(string source) =>
        [.. RoleUpdate.Matches(MigrationSourceFiles.Unescaped(source))
            .Where(statement => MigrationSourceFiles.BareTableName(statement.Groups[1].Value) == "tenant_roles")
            .Select(statement => Where.Split(statement.Groups[2].Value)[0])
            .SelectMany(set => Quoted.Matches(set).Select(q => q.Groups[1].Value))
            .Where(Scope.AdministrativePermissions.Contains)
            .Distinct(StringComparer.Ordinal)];

    /// <summary>The administrative permissions a migration adds with no handling of remote holders.</summary>
    private static IReadOnlyList<string> Unhandled(string name, string source) =>
        HandledByReason.ContainsKey(name) || CleansUpRemoteHolders(source)
            ? []
            : AdministrativePermissionsAdded(source);

    [Fact]
    public void No_migration_widens_a_role_with_an_administrative_permission_without_handling_remote_holders()
    {
        var offenders = MigrationSourceFiles.All()
            .Where(f => !MigrationSourceFiles.Name(f).EndsWith("_Baseline", StringComparison.Ordinal))
            .Select(f => (Name: MigrationSourceFiles.Name(f), Added: Unhandled(MigrationSourceFiles.Name(f), MigrationSourceFiles.Source(f))))
            .Where(m => m.Added.Count > 0)
            .Select(m => $"{m.Name} adds {string.Join(", ", m.Added)}")
            .ToList();

        offenders.Should().BeEmpty(
            "a migration that gives a role an administrative permission must delete the remote accounts' hold on it (reading subjects.kind) or be named in HandledByReason with why none can hold it");
    }

    [Fact]
    public void Every_reasoned_migration_still_adds_an_administrative_permission()
    {
        var sources = MigrationSourceFiles.All().ToDictionary(MigrationSourceFiles.Name, MigrationSourceFiles.Source);

        foreach (var name in HandledByReason.Keys)
        {
            sources.Should().ContainKey(name);
            AdministrativePermissionsAdded(sources[name]).Should().NotBeEmpty(
                $"{name} needs no entry once it adds none, and an entry that excuses nothing hides the next one");
        }
    }

    [Fact]
    public void A_migration_adding_an_administrative_permission_to_a_role_is_reported()
    {
        const string source = """"
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = permissions || '["tenant.settings"]'::jsonb
                WHERE slug = 'caretaker' AND is_system;
                """;
            """";

        Unhandled("20270101000000_WidenCaretaker", source).Should().Equal(Scope.TenantSettings);
    }

    [Fact]
    public void A_migration_adding_a_data_permission_to_a_role_is_not_reported()
    {
        const string source = """"
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = permissions || '["goals.write"]'::jsonb
                WHERE slug = 'caretaker' AND is_system;
                """;
            """";

        Unhandled("20270101000000_GrantGoals", source).Should().BeEmpty();
    }

    [Fact]
    public void A_migration_that_removes_an_administrative_permission_is_not_reported()
    {
        const string source = """"
            internal const string RevokeSql = """
                UPDATE tenant_roles
                SET permissions = permissions - 'tenant.settings'
                WHERE slug = 'caretaker' AND is_system;
                """;
            """";

        Unhandled("20270101000000_NarrowCaretaker", source).Should().BeEmpty();
    }

    [Fact]
    public void A_permission_quoted_only_in_the_where_clause_is_not_an_addition()
    {
        const string source = """"
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = permissions || '["goals.write"]'::jsonb
                WHERE permissions @> '["tenant.settings"]'::jsonb;
                """;
            """";

        Unhandled("20270101000000_GrantGoals", source).Should().BeEmpty();
    }

    [Fact]
    public void A_migration_that_also_removes_remote_holders_of_the_role_from_both_tables_is_handled()
    {
        const string source = """"
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = permissions || '["tenant.settings"]'::jsonb
                WHERE slug = 'caretaker' AND is_system;
                """;
            internal const string CleanupSql = """
                DELETE FROM tenant_member_reason_roles rr
                USING tenant_member_reasons r JOIN tenant_members m ON m.id = r.tenant_member_id
                JOIN subjects s ON s.id = m.subject_id
                WHERE rr.tenant_member_reason_id = r.id AND s.kind <> 'Local';
                DELETE FROM tenant_member_roles mr
                USING tenant_members m JOIN subjects s ON s.id = m.subject_id
                WHERE mr.tenant_member_id = m.id AND s.kind <> 'Local';
                """;
            """";

        Unhandled("20270101000000_WidenCaretaker", source).Should().BeEmpty();
    }

    [Fact]
    public void A_cleanup_of_the_member_role_rows_alone_does_not_handle_remote_holders()
    {
        const string source = """"
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = permissions || '["tenant.settings"]'::jsonb
                WHERE slug = 'caretaker' AND is_system;
                """;
            internal const string CleanupSql = """
                DELETE FROM tenant_member_roles mr
                USING tenant_members m JOIN subjects s ON s.id = m.subject_id
                WHERE mr.tenant_member_id = m.id AND s.kind <> 'Local';
                """;
            """";

        Unhandled("20270101000000_WidenCaretaker", source).Should().Equal(Scope.TenantSettings);
    }

    [Fact]
    public void A_cleanup_of_the_reason_roles_alone_does_not_handle_remote_holders()
    {
        const string source = """"
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = permissions || '["tenant.settings"]'::jsonb
                WHERE slug = 'caretaker' AND is_system;
                """;
            internal const string CleanupSql = """
                DELETE FROM tenant_member_reason_roles rr
                USING tenant_member_reasons r JOIN tenant_members m ON m.id = r.tenant_member_id
                JOIN subjects s ON s.id = m.subject_id
                WHERE rr.tenant_member_reason_id = r.id AND s.kind <> 'Local';
                """;
            """";

        Unhandled("20270101000000_WidenCaretaker", source).Should().Equal(Scope.TenantSettings);
    }

    [Fact]
    public void An_update_in_prose_before_the_statement_does_not_hide_it()
    {
        const string source = """"
            // Then update the seeded role so settings reach it.
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = permissions || '["tenant.settings"]'::jsonb
                WHERE slug = 'caretaker' AND is_system;
                """;
            """";

        Unhandled("20270101000000_WidenCaretaker", source).Should().Equal(Scope.TenantSettings);
    }

    [Fact]
    public void A_wholesale_rewrite_naming_an_administrative_permission_is_reported()
    {
        const string source = """"
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = '["glucose.read","tenant.settings"]'::jsonb
                WHERE slug = 'caretaker';
                """;
            """";

        Unhandled("20270101000000_WidenCaretaker", source).Should().Equal(Scope.TenantSettings);
    }

    [Fact]
    public void A_permission_in_an_escaped_string_literal_is_reported()
    {
        const string source = "const string GrantSql = \"UPDATE tenant_roles SET permissions = permissions || '[\\\"tenant.settings\\\"]'::jsonb\";";

        Unhandled("20270101000000_WidenCaretaker", source).Should().Equal(Scope.TenantSettings);
    }

    [Theory]
    [InlineData("public.tenant_roles")]
    [InlineData("\"tenant_roles\"")]
    [InlineData("\\\"tenant_roles\\\"")]
    public void A_qualified_or_quoted_role_table_is_reported(string table)
    {
        var source = $"UPDATE {table} SET permissions = permissions || '[\"tenant.settings\"]'::jsonb WHERE slug = 'caretaker';";

        Unhandled("20270101000000_WidenCaretaker", source).Should().Equal(Scope.TenantSettings);
    }

    [Fact]
    public void A_cleanup_that_never_reads_the_accounts_kind_does_not_handle_remote_holders()
    {
        const string source = """"
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = permissions || '["tenant.settings"]'::jsonb
                WHERE slug = 'caretaker' AND is_system;
                """;
            internal const string CleanupSql = """
                DELETE FROM tenant_member_roles WHERE tenant_role_id IS NULL;
                """;
            """";

        Unhandled("20270101000000_WidenCaretaker", source).Should().Equal(Scope.TenantSettings);
    }

    [Fact]
    public void A_migration_named_with_a_reason_is_handled()
    {
        const string source = """"
            internal const string GrantSql = """
                UPDATE tenant_roles
                SET permissions = permissions || '["settings.admin"]'::jsonb
                WHERE slug = 'admin' AND is_system;
                """;
            """";

        Unhandled("20261202220526_GrantSettingsAdminToAdminRoles", source).Should().BeEmpty();
    }

    [Fact]
    public void Every_administrative_permission_is_read_from_the_scope_set()
    {
        foreach (var permission in Scope.AdministrativePermissions)
        {
            var source = $"UPDATE tenant_roles SET permissions = permissions || '[\"{permission}\"]'::jsonb;";

            AdministrativePermissionsAdded(source).Should().Equal(permission);
        }
    }
}
