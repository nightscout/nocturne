using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// A secret or a record sink the instance sets for every tenant's connector locks the address it goes
/// to, whichever way the instance spells the setting.
/// </summary>
public class ConnectorGuardedKeysTests
{
    [Theory]
    [InlineData("CONNECT_NIGHTSCOUT_API_SECRET", "secret")]
    [InlineData("Connectors:Nightscout:ApiSecret", "secret")]
    public void ASecretOfTheInstanceLocksTheAddress(string key, string value)
    {
        Guarded((key, value)).Should().BeEquivalentTo("url", "realtimeUrl", "writeBackEnabled");
        Refused("""{"url":"https://other.example"}""", (key, value)).Should().Equal("url");
    }

    [Theory]
    [InlineData("CONNECT_NIGHTSCOUT_WRITE_BACK_ENABLED")]
    [InlineData("Connectors:Nightscout:WriteBackEnabled")]
    public void ARecordSinkOfTheInstanceLocksTheAddress(string key)
    {
        Guarded((key, "true")).Should().BeEquivalentTo("url", "realtimeUrl");
        Refused("""{"url":"https://other.example"}""", (key, "true")).Should().Equal("url");
    }

    [Fact]
    public void AnInstanceThatSetsNeitherLeavesTheAddressOpen()
    {
        Guarded().Should().Equal("writeBackEnabled");
        Refused("""{"url":"https://other.example"}""").Should().BeEmpty();
    }

    [Theory]
    [InlineData("nightscout", "CONNECT_NIGHTSCOUT_API_SECRET", true)]
    [InlineData("nightscout", "CONNECT_NIGHTSCOUT_URL", false)]
    [InlineData("no-such-connector", "CONNECT_NIGHTSCOUT_API_SECRET", false)]
    public void TheInstanceGuardsAConnectorItHoldsASecretFor(string connector, string key, bool expected) =>
        OnTheGuard([(key, "https://mine.example")], guard => guard.IsGuardedByTheInstance(connector)).Should().Be(expected);

    private static IReadOnlyList<string> Guarded(params (string Key, string Value)[] instance) =>
        OnTheGuard(instance, guard => guard.GetGuardedKeys("nightscout", Stored()));

    private static IReadOnlyList<string> Refused(string saved, params (string Key, string Value)[] instance) =>
        OnTheGuard(instance, guard => guard.GetGuardedRefusals("nightscout", JsonDocument.Parse(saved), Stored()));

    private static T OnTheGuard<T>(
        (string Key, string Value)[] instance, Func<IConnectorConfigurationGuard, T> judge)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        using var context = db.CreateContext(Guid.CreateVersion7());

        return judge(ConnectorHistoryReachTests.ConfigurationService(
            context,
            new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
            new ConfigurationBuilder()
                .AddInMemoryCollection(instance.Select(s => KeyValuePair.Create(s.Key, (string?)s.Value)))
                .Build()));
    }

    private static StoredConnectorConfiguration Stored() => new(new ConnectorConfigurationResponse(), [], HoldsStoredSecret: false);
}
