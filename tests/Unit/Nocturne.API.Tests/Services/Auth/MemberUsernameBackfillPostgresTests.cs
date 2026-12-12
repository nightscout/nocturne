using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Auth;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// The startup copy of <c>subjects.username</c> onto memberships (<see cref="MemberUsernameBackfill"/>)
/// on PostgreSQL under the runtime role and Row Level Security, against the real unique index.
/// </summary>
[Trait("Category", "Integration")]
public class MemberUsernameBackfillPostgresTests(MemberUsernameBackfillPostgresTests.Database database)
    : IClassFixture<MemberUsernameBackfillPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("member_username_backfill");

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.SuperuserConnectionString, tenant);
        return tenant;
    }

    private async Task<Guid> SeedMemberAsync(Guid tenant, string? subjectUsername, string? memberUsername = null)
    {
        var subject = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsync(
            database.SuperuserConnectionString,
            "INSERT INTO subjects (id, name, username) VALUES (@id, 'Name', @username)",
            ("id", subject), ("username", (object?)subjectUsername ?? DBNull.Value));
        var member = Guid.CreateVersion7();
        await NpgsqlTestCommands.ExecuteAsTenantAsync(
            database.SuperuserConnectionString, tenant,
            "INSERT INTO tenant_members (id, tenant_id, subject_id, username) VALUES (@id, @tenant, @subject, @username)",
            ("id", member), ("tenant", tenant), ("subject", subject), ("username", (object?)memberUsername ?? DBNull.Value));
        return member;
    }

    private async Task<string?> UsernameOfAsync(Guid tenant, Guid member)
    {
        var rows = await NpgsqlTestCommands.QueryAsTenantAsync(
            database.SuperuserConnectionString, tenant,
            "SELECT username FROM tenant_members WHERE id = @id",
            r => r.IsDBNull(0) ? null : r.GetString(0),
            ("id", member));
        return rows.Single();
    }

    private async Task<(MemberUsernameBackfill.Summary Summary, ListLogger Logger)> RunAsync()
    {
        await using var provider = TestContexts.BuildProvider(database.AppConnectionString);
        var logger = new ListLogger();
        var summary = await MemberUsernameBackfill.RunAsync(
            provider.GetRequiredService<INocturneDbContextFactory>(), logger, CancellationToken.None);
        return (summary, logger);
    }

    [Fact]
    public async Task A_free_username_is_copied_and_a_subject_without_one_is_left_null()
    {
        var tenant = await SeedTenantAsync();
        var named = await SeedMemberAsync(tenant, "alice");
        var unnamed = await SeedMemberAsync(tenant, null);

        var (summary, _) = await RunAsync();

        summary.Copied.Should().BeGreaterThanOrEqualTo(1);
        (await UsernameOfAsync(tenant, named)).Should().Be("alice");
        (await UsernameOfAsync(tenant, unnamed)).Should().BeNull();
    }

    [Fact]
    public async Task A_username_two_memberships_would_take_is_copied_to_neither_and_is_logged_as_a_count()
    {
        var tenant = await SeedTenantAsync();
        var first = await SeedMemberAsync(tenant, "dupe-name");
        var second = await SeedMemberAsync(tenant, "dupe-name");
        var other = await SeedMemberAsync(tenant, "solo-name");

        var (summary, logger) = await RunAsync();

        summary.DuplicateGroupsSkipped.Should().BeGreaterThanOrEqualTo(1);
        summary.FailedTenants.Should().NotContain(tenant);
        (await UsernameOfAsync(tenant, first)).Should().BeNull();
        (await UsernameOfAsync(tenant, second)).Should().BeNull();
        (await UsernameOfAsync(tenant, other)).Should().Be("solo-name");
        logger.Text.Should().NotContain(text => text.Contains("dupe-name") || text.Contains("solo-name")
            || text.Contains(first.ToString()) || text.Contains(second.ToString()) || text.Contains(other.ToString()));
        logger.Messages.Should().Contain(message => message.StartsWith("Member usernames:"));
    }

    [Fact]
    public async Task A_username_a_membership_already_holds_is_copied_to_no_one()
    {
        var tenant = await SeedTenantAsync();
        var holder = await SeedMemberAsync(tenant, null, memberUsername: "taken");
        var claimant = await SeedMemberAsync(tenant, "taken");
        var free = await SeedMemberAsync(tenant, "not-taken");

        var (summary, _) = await RunAsync();

        summary.FailedTenants.Should().NotContain(tenant);
        (await UsernameOfAsync(tenant, holder)).Should().Be("taken");
        (await UsernameOfAsync(tenant, claimant)).Should().BeNull();
        (await UsernameOfAsync(tenant, free)).Should().Be("not-taken");
    }

    [Fact]
    public async Task The_skipped_count_is_distinct_usernames_not_memberships()
    {
        var tenant = await SeedTenantAsync();
        await SeedMemberAsync(tenant, "trio");
        await SeedMemberAsync(tenant, "trio");
        await SeedMemberAsync(tenant, "trio");
        await SeedMemberAsync(tenant, "pair");
        await SeedMemberAsync(tenant, "pair");
        await SeedMemberAsync(tenant, "single");
        var other = await SeedTenantAsync();
        await SeedMemberAsync(other, "elsewhere");
        await SeedMemberAsync(other, "elsewhere");
        await using var provider = TestContexts.BuildProvider(database.AppConnectionString);

        var result = await MemberUsernameBackfill.CopyTenantAsync(
            provider.GetRequiredService<INocturneDbContextFactory>(), tenant, CancellationToken.None);

        result.Should().Be((1, 2));
    }

    [Fact]
    public async Task A_real_violation_of_the_username_index_is_run_once_more_and_the_tenant_finishes()
    {
        var tenant = await SeedTenantAsync();
        await SeedMemberAsync(tenant, null, memberUsername: "raced");
        var late = await SeedMemberAsync(tenant, null);
        var free = await SeedMemberAsync(tenant, "free-name");
        await using var provider = TestContexts.BuildProvider(database.AppConnectionString);
        var contexts = provider.GetRequiredService<INocturneDbContextFactory>();
        var calls = 0;

        var summary = await MemberUsernameBackfill.RunAsync(
            [tenant],
            async id =>
            {
                if (++calls == 1)
                {
                    await using var db = await contexts.CreateForTenantAsync(id, CancellationToken.None);
                    await db.Database.ExecuteSqlRawAsync(
                        "UPDATE tenant_members SET username = 'raced' WHERE id = {0}", late);
                }
                return await MemberUsernameBackfill.CopyTenantAsync(contexts, id, CancellationToken.None);
            },
            new ListLogger(),
            CancellationToken.None);

        calls.Should().Be(2);
        summary.FailedTenants.Should().NotContain(tenant);
        summary.Copied.Should().Be(1);
        (await UsernameOfAsync(tenant, free)).Should().Be("free-name");
    }

    [Fact]
    public async Task The_comparison_is_case_sensitive_like_the_index()
    {
        var tenant = await SeedTenantAsync();
        var lower = await SeedMemberAsync(tenant, "casey");
        var upper = await SeedMemberAsync(tenant, "Casey");

        await RunAsync();

        (await UsernameOfAsync(tenant, lower)).Should().Be("casey");
        (await UsernameOfAsync(tenant, upper)).Should().Be("Casey");
    }

    [Fact]
    public async Task The_same_username_in_two_tenants_is_copied_in_both()
    {
        var first = await SeedTenantAsync();
        var second = await SeedTenantAsync();
        var inFirst = await SeedMemberAsync(first, "shared");
        var inSecond = await SeedMemberAsync(second, "shared");

        await RunAsync();

        (await UsernameOfAsync(first, inFirst)).Should().Be("shared");
        (await UsernameOfAsync(second, inSecond)).Should().Be("shared");
    }

    [Fact]
    public async Task A_second_run_copies_nothing_and_skips_the_same_groups_until_the_duplicate_is_resolved()
    {
        var tenant = await SeedTenantAsync();
        var first = await SeedMemberAsync(tenant, "twice");
        var second = await SeedMemberAsync(tenant, "twice");
        var free = await SeedMemberAsync(tenant, "once");

        var (firstRun, _) = await RunAsync();
        var (secondRun, _) = await RunAsync();

        firstRun.FailedTenants.Should().NotContain(tenant);
        secondRun.FailedTenants.Should().NotContain(tenant);
        firstRun.Copied.Should().BeGreaterThanOrEqualTo(1);
        secondRun.Copied.Should().Be(0);
        secondRun.DuplicateGroupsSkipped.Should().Be(firstRun.DuplicateGroupsSkipped);
        (await UsernameOfAsync(tenant, free)).Should().Be("once");

        await NpgsqlTestCommands.ExecuteAsync(
            database.SuperuserConnectionString,
            "UPDATE subjects SET username = 'renamed' WHERE id = (SELECT subject_id FROM tenant_members WHERE id = @id)",
            ("id", second));

        var (resolved, _) = await RunAsync();

        resolved.Copied.Should().BeGreaterThanOrEqualTo(2);
        (await UsernameOfAsync(tenant, first)).Should().Be("twice");
        (await UsernameOfAsync(tenant, second)).Should().Be("renamed");
    }
}
