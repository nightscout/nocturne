using Microsoft.EntityFrameworkCore;
using Npgsql;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

[Trait("Category", "Unit")]
public class DbUpdateExceptionExtensionsTests
{
    [Theory]
    [InlineData("22001", true)]
    [InlineData("22P05", true)]
    [InlineData("23502", true)]
    [InlineData("23505", true)]
    [InlineData("08006", false)]
    [InlineData("40001", false)]
    [InlineData("53300", false)]
    [InlineData("57014", false)]
    [InlineData("2", false)]
    public void Only_a_data_or_integrity_refusal_is_a_data_error(string sqlState, bool expected)
    {
        var ex = new DbUpdateException("refused", new PostgresException("refused", "ERROR", "ERROR", sqlState));

        ex.IsDataError().Should().Be(expected);
    }

    [Fact]
    public void A_failure_that_is_not_the_database_refusing_a_row_is_not_a_data_error()
    {
        new DbUpdateException("failed", new TimeoutException()).IsDataError().Should().BeFalse();
        new DbUpdateException("failed").IsDataError().Should().BeFalse();
    }

    private static DbUpdateException Refused(string sqlState, string? constraint) =>
        new("refused", new PostgresException(
            "refused", "ERROR", "ERROR", sqlState, null, null, 0, 0, null, null, null, "tenant_members", null, null,
            constraint, null, null, null));

    [Theory]
    [InlineData("23505", "ix_tenant_members_tenant_username", true)]
    [InlineData("23505", "ix_tenant_members_tenant_subject", false)]
    [InlineData("23505", null, false)]
    [InlineData("23503", "ix_tenant_members_tenant_username", false)]
    public void Only_a_violation_of_the_username_index_is_a_member_username_violation(
        string sqlState, string? constraint, bool expected)
    {
        Refused(sqlState, constraint).IsMemberUsernameViolation().Should().Be(expected);
    }

    [Fact]
    public void A_failure_that_is_not_the_database_refusing_a_row_is_not_a_member_username_violation()
    {
        new DbUpdateException("failed", new TimeoutException()).IsMemberUsernameViolation().Should().BeFalse();
        new DbUpdateException("failed").IsMemberUsernameViolation().Should().BeFalse();
    }
}
