using Microsoft.EntityFrameworkCore.Storage;
using Nocturne.API.Services.Auth;
using Nocturne.Tests.Shared.Logging;
using Npgsql;

namespace Nocturne.API.Tests.Services.Auth;

/// <summary>
/// How <see cref="MemberUsernameBackfill"/> treats a tenant whose statement fails, with the per-tenant
/// copy stood in for.
/// </summary>
[Trait("Category", "Unit")]
public class MemberUsernameBackfillTests
{
    private readonly ListLogger _logger = new();
    private readonly Guid _tenant = Guid.NewGuid();

    private static PostgresException Violation(string sqlState, string constraint) =>
        new("failed", "ERROR", "ERROR", sqlState, constraintName: constraint);

    private Task<MemberUsernameBackfill.Summary> RunAsync(Func<int, (int, int)> attempt, out Func<int> calls)
    {
        var count = 0;
        calls = () => count;
        return MemberUsernameBackfill.RunAsync(
            [_tenant],
            _ => Task.FromResult(attempt(++count)),
            _logger,
            CancellationToken.None);
    }

    [Fact]
    public async Task A_lost_race_on_the_index_is_run_once_more()
    {
        var summary = await RunAsync(
            call => call == 1 ? throw Violation("23505", "ix_tenant_members_tenant_username") : (2, 1),
            out var calls);

        calls().Should().Be(2);
        summary.Copied.Should().Be(2);
        summary.DuplicateGroupsSkipped.Should().Be(1);
        summary.FailedTenants.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_lost_race_leaves_the_tenant_unfinished()
    {
        var summary = await RunAsync(
            _ => throw Violation("23505", "ix_tenant_members_tenant_username"), out var calls);

        calls().Should().Be(2);
        summary.FailedTenants.Should().Equal(_tenant);
        summary.Copied.Should().Be(0);
    }

    [Theory]
    [InlineData("23505", "some_other_index")]
    [InlineData("40001", "ix_tenant_members_tenant_username")]
    public async Task Any_other_database_failure_is_not_run_again(string sqlState, string constraint)
    {
        var summary = await RunAsync(_ => throw Violation(sqlState, constraint), out var calls);

        calls().Should().Be(1);
        summary.FailedTenants.Should().Equal(_tenant);
    }

    [Fact]
    public async Task A_retry_limit_failure_leaves_the_tenant_unfinished_and_the_rest_still_run()
    {
        var other = Guid.NewGuid();
        var summary = await MemberUsernameBackfill.RunAsync(
            [_tenant, other],
            tenant => tenant == _tenant
                ? throw new RetryLimitExceededException("retries exhausted")
                : Task.FromResult((3, 0)),
            _logger,
            CancellationToken.None);

        summary.FailedTenants.Should().Equal(_tenant);
        summary.Copied.Should().Be(3);
        summary.TenantsChecked.Should().Be(2);
    }
}
