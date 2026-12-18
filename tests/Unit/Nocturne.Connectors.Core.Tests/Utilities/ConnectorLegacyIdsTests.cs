using FluentAssertions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Utilities;

public class ConnectorLegacyIdsTests
{
    [ConnectorRegistration("Declared", "declared", "DECLARED", "Declared", "declared-connector", LegacyIdPrefix = "declared", Manufacturer = null, Relay = false)]
    private sealed class DeclaredConfig : BaseConnectorConfiguration;

    [ConnectorRegistration("Sourced", "sourced", "SOURCED", "Sourced", "sourced-connector", Manufacturer = null, Relay = false)]
    private sealed class SourcedConfig : BaseConnectorConfiguration;

    [ConnectorRegistration("Unsourced", "unsourced", "UNSOURCED", "Unsourced", Manufacturer = null, Relay = false)]
    private sealed class UnsourcedConfig : BaseConnectorConfiguration;

    [Fact]
    public void Of_JoinsThePrefixAndThePartsWithUnderscores()
    {
        new ConnectorLegacyIds("tandem").Of("usermode", 456961L, 456965L)
            .Should().Be("tandem_usermode_456961_456965");
    }

    [Fact]
    public void Of_WritesAMissingPartAsEmpty()
    {
        new ConnectorLegacyIds("glooko").Of("kind", null, "x").Should().Be("glooko_kind__x");
    }

    [Theory]
    [InlineData("glooko_basal_12", "12")]
    [InlineData("glooko_basal_", "")]
    [InlineData("glooko_basal_12_3", "12_3")]
    [InlineData("glooko_basal", null)]
    [InlineData("glooko_basals_12", null)]
    [InlineData("glooko_v2_basal_12", null)]
    [InlineData("GLOOKO_basal_12", null)]
    [InlineData("tandem_basal_12", null)]
    public void KeyAfter_IsWhatFollowsTheKindInAKeyOfTheConnector(string legacyId, string? key) =>
        new ConnectorLegacyIds("glooko").KeyAfter("basal", legacyId).Should().Be(key);

    [Fact]
    public void Hashed_IsThePrefixAndTheSha1OfThePrefixedParts()
    {
        var ids = new ConnectorLegacyIds("glooko");

        ids.Hashed("ssv2_note", 123L, null).Should().Be("glooko_e70bfa5ddb335f949654b96d9b59d1b637c81ef3");
        ids.Hashed("ssv2_note", 123L, "felt low").Should().Be("glooko_843d731bd29e619dc85e3e8e52afb6e61c215948");
    }

    [Fact]
    public void For_ReadsTheDeclaredPrefix()
    {
        ConnectorLegacyIds.For<DeclaredConfig>().Prefix.Should().Be("declared");
    }

    [Fact]
    public void For_FallsBackToTheDataSourceIdWhenNoPrefixIsDeclared()
    {
        ConnectorLegacyIds.For<SourcedConfig>().Prefix.Should().Be("sourced-connector");
    }

    [Fact]
    public void For_RefusesARegistrationWithNeitherAPrefixNorADataSource()
    {
        FluentActions.Invoking(ConnectorLegacyIds.For<UnsourcedConfig>)
            .Should().Throw<InvalidOperationException>();
    }
}
