using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Tests.Extensions;

[Trait("Category", "Unit")]
public class LiveRowsTests
{
    private static readonly Guid Tenant = Guid.Parse("0197a0a0-0000-7000-8000-000000000001");

    [Fact]
    public void OneAliasGetsItsTenantAndSoftDeletePredicates()
    {
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var query = LiveRows.Apply(Tenant, $"SELECT * FROM aps_snapshots s WHERE LIVE_ROWS(s) AND s.timestamp > {from}", "s");

        query.Format.Should().Be("SELECT * FROM aps_snapshots s WHERE s.tenant_id = {1} AND s.deleted_at IS NULL AND s.timestamp > {0}");
        query.GetArguments().Should().Equal(from, Tenant);
    }

    [Fact]
    public void TwoAliasesEachGetTheirOwnPredicatesAndShareOneTenantParameter()
    {
        var query = LiveRows.Apply(
            Tenant,
            $"SELECT 1 FROM therapy_settings t, aps_snapshots x WHERE LIVE_ROWS(t) AND LIVE_ROWS(x)",
            "t", "x");

        query.Format.Should().Be(
            "SELECT 1 FROM therapy_settings t, aps_snapshots x WHERE t.tenant_id = {0} AND t.deleted_at IS NULL"
            + " AND x.tenant_id = {0} AND x.deleted_at IS NULL");
        query.GetArguments().Should().Equal(Tenant);
    }

    [Fact]
    public void TheTenantIsAParameterAndNeverInTheText()
    {
        var query = LiveRows.Apply(Tenant, $"SELECT 1 FROM boluses b WHERE LIVE_ROWS(b)", "b");

        query.Format.Should().NotContain(Tenant.ToString());
        query.GetArguments().Should().Equal(Tenant);
    }

    [Fact]
    public void AnAliasUsedInTwoPlacesIsExpandedInBoth()
    {
        LiveRows.Expand("(SELECT 1 FROM a x WHERE LIVE_ROWS(x)) UNION (SELECT 1 FROM b x WHERE LIVE_ROWS(x))", "@tenant", "x")
            .Should().Be("(SELECT 1 FROM a x WHERE x.tenant_id = @tenant AND x.deleted_at IS NULL)"
                + " UNION (SELECT 1 FROM b x WHERE x.tenant_id = @tenant AND x.deleted_at IS NULL)");
    }

    [Fact]
    public void AMissingTokenThrows()
    {
        var act = () => LiveRows.Apply(Tenant, $"SELECT * FROM boluses b WHERE b.id = {Guid.Empty}", "b");

        act.Should().Throw<ArgumentException>().WithMessage("*LIVE_ROWS(b)*");
    }

    [Fact]
    public void AGivenAliasWithNoTokenThrowsWhenAnotherHasOne()
    {
        var act = () => LiveRows.Expand("SELECT 1 FROM a t, b x WHERE LIVE_ROWS(t)", "@tenant", "t", "x");

        act.Should().Throw<ArgumentException>().WithMessage("*LIVE_ROWS(x)*");
    }

    [Fact]
    public void ATokenForAnAliasThatWasNotGivenThrows()
    {
        var act = () => LiveRows.Expand("SELECT 1 FROM a t, b x WHERE LIVE_ROWS(t) AND LIVE_ROWS(x)", "@tenant", "t", "y");

        act.Should().Throw<ArgumentException>().WithMessage("*names LIVE_ROWS(x), which is not one of t, y. (Parameter 'sql')");
    }

    [Fact]
    public void ABareTokenThrows()
    {
        var act = () => LiveRows.Expand("SELECT 1 FROM a t WHERE LIVE_ROWS", "@tenant", "t");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void NoAliasThrows()
    {
        var act = () => LiveRows.Expand("SELECT 1", "@tenant");

        act.Should().Throw<ArgumentException>().WithMessage("No alias is named.*").And.ParamName.Should().Be("aliases");
    }

    [Theory]
    [InlineData("@tenant")]
    [InlineData("$1")]
    [InlineData("{0}")]
    public void TheCallersPlaceholderIsTheTenantParameter(string placeholder) =>
        LiveRows.Expand("WHERE LIVE_ROWS(s)", placeholder, "s")
            .Should().Be($"WHERE s.tenant_id = {placeholder} AND s.deleted_at IS NULL");
}
