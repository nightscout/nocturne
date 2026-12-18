using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Identity;
using Nocturne.Infrastructure.Data.Entities;
using Npgsql;

namespace Nocturne.API.Tests.Services.Identity;

[Trait("Category", "Unit")]
public class AccessRequestUsernameRetryTests
{
    private static DbUpdateException Violation(string constraint) =>
        new("save failed", new PostgresException(
            "x", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: constraint));

    private static DbUpdateException TakenUsername => Violation(TenantMemberEntity.UsernameIndexName);

    [Fact]
    public async Task An_approval_that_loses_the_username_once_runs_again_and_answers_the_second_run()
    {
        var runs = 0;

        var answer = await AccessRequestUsername.RetryAsync(() =>
            ++runs == 1 ? Task.FromException<string>(TakenUsername) : Task.FromResult("approved"));

        answer.Should().Be("approved");
        runs.Should().Be(2);
    }

    [Fact]
    public async Task An_approval_that_loses_the_username_at_every_run_stops_after_three_and_throws()
    {
        var runs = 0;

        var act = () => AccessRequestUsername.RetryAsync<string>(() =>
        {
            runs++;
            return Task.FromException<string>(TakenUsername);
        });

        await act.Should().ThrowAsync<DbUpdateException>();
        runs.Should().Be(3);
    }

    [Fact]
    public async Task Another_unique_violation_is_not_run_again()
    {
        var runs = 0;

        var act = () => AccessRequestUsername.RetryAsync<string>(() =>
        {
            runs++;
            return Task.FromException<string>(Violation("ix_tenant_members_tenant_subject"));
        });

        await act.Should().ThrowAsync<DbUpdateException>();
        runs.Should().Be(1);
    }
}
