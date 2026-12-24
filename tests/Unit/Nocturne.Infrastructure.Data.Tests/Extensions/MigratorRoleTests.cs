using FluentAssertions;
using Nocturne.Infrastructure.Data.Extensions;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

[Trait("Category", "Unit")]
public class MigratorRoleTests
{
    [Theory]
    [InlineData("Host=db;Username=nocturne-migrator;Password=x", "nocturne-migrator")]
    [InlineData("Host=db;User ID=Owner;Password=x", "Owner")]
    public void TheRoleIsTheUserOfTheMigratorConnectionString(string connectionString, string role) =>
        DatabaseInitializationExtensions.MigratorRole(connectionString).Should().Be(role);

    [Fact]
    public void AConnectionStringWithNoUserIsRefused() =>
        FluentActions.Invoking(() => DatabaseInitializationExtensions.MigratorRole("Host=db"))
            .Should().Throw<InvalidOperationException>().WithMessage("*names no Username*");
}
