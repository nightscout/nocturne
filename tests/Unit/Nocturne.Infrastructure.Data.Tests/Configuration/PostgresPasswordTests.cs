using System.Data.Common;
using FluentAssertions;
using Nocturne.Infrastructure.Data.Configuration;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Configuration;

[Trait("Category", "Unit")]
public class PostgresPasswordTests
{
    /// <summary>As the Helm chart renders it, for a database named <c>a"b;c$(d)</c>.</summary>
    private const string Rendered =
        "Host=\"db\";Port=\"5432\";Database=\"a\"\"b;c$(d)\";Username=\"nocturne_app\";SslMode=\"prefer\"";

    [Theory]
    [InlineData("a;Host=evil")]
    [InlineData("a=b;c'd\"e")]
    [InlineData("'quoted'")]
    [InlineData("\"quoted\"")]
    [InlineData(" spaces ")]
    [InlineData("a$$p:'x'\\x\\\\")]
    [InlineData("/?#%20@")]
    [InlineData("two\nlines")]
    [InlineData("return\r")]
    public void ThePasswordIsUsedAsItIsAndTheOtherValuesStay(string password)
    {
        var parsed = new NpgsqlConnectionStringBuilder(PostgresPassword.In(Rendered, password));

        parsed.Password.Should().Be(password);
        parsed.Host.Should().Be("db");
        parsed.Port.Should().Be(5432);
        parsed.Database.Should().Be("a\"b;c$(d)");
        parsed.Username.Should().Be("nocturne_app");
        parsed.SslMode.Should().Be(SslMode.Prefer);
    }

    [Theory]
    [InlineData("abc\n")]
    [InlineData("abc\n\n")]
    [InlineData("a;c\n")]
    public void ANewlineAtTheEndIsNotPartOfIt(string password) =>
        new NpgsqlConnectionStringBuilder(PostgresPassword.In(Rendered, password)).Password
            .Should().Be(password.TrimEnd());

    [Theory]
    [InlineData("Host=db;Password=old")]
    [InlineData("Host=db;pwd=old")]
    [InlineData("Host=db;PSW=old")]
    public void ItReplacesAPasswordTheStringNames(string connectionString) =>
        new NpgsqlConnectionStringBuilder(PostgresPassword.In(connectionString, "new")).Password.Should().Be("new");

    [Theory]
    [InlineData("Host=db;Password=own", null)]
    [InlineData("Host=db;Password=own", "")]
    [InlineData(null, "new")]
    [InlineData("", "new")]
    public void WithNothingToSetTheStringIsUnchanged(string? connectionString, string? password) =>
        PostgresPassword.In(connectionString, password).Should().Be(connectionString);

    [Fact]
    public void ItNamesNoKeywordTheOperatorDidNot() =>
        new DbConnectionStringBuilder { ConnectionString = PostgresPassword.In("Host=db;Minimum Pool Size=0", "x")! }
            .Keys.Cast<string>().Should().BeEquivalentTo("host", "minimum pool size", "password");
}
