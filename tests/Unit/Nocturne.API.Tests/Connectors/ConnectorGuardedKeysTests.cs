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
    public async Task ASecretOfTheInstanceLocksTheAddress(string key, string value)
    {
        (await Guarded((key, value))).Should().BeEquivalentTo("url", "realtimeUrl", "writeBackEnabled");
        (await Refused("""{"url":"https://other.example"}""", (key, value))).Should().Equal("url");
    }

    [Theory]
    [InlineData("CONNECT_NIGHTSCOUT_WRITE_BACK_ENABLED")]
    [InlineData("Connectors:Nightscout:WriteBackEnabled")]
    public async Task ARecordSinkOfTheInstanceLocksTheAddress(string key)
    {
        (await Guarded((key, "true"))).Should().BeEquivalentTo("url", "realtimeUrl");
        (await Refused("""{"url":"https://other.example"}""", (key, "true"))).Should().Equal("url");
    }

    [Fact]
    public async Task AnInstanceThatSetsNeitherLeavesTheAddressOpen()
    {
        (await Guarded()).Should().Equal("writeBackEnabled");
        (await Refused("""{"url":"https://other.example"}""")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("nightscout", "CONNECT_NIGHTSCOUT_API_SECRET", true)]
    [InlineData("nightscout", "CONNECT_NIGHTSCOUT_URL", false)]
    [InlineData("no-such-connector", "CONNECT_NIGHTSCOUT_API_SECRET", false)]
    public async Task TheInstanceGuardsAConnectorItHoldsASecretFor(string connector, string key, bool expected) =>
        (await OnTheGuard([(key, "https://mine.example")], guard => guard.IsGuardedByTheInstanceAsync(connector, default))).Should().Be(expected);

    [Fact]
    public async Task ASecretOfAServerWithSeveralSitesGuardsNoSite() =>
        (await OnTheGuard(
            [("CONNECT_NIGHTSCOUT_API_SECRET", "s")], guard => guard.IsGuardedByTheInstanceAsync("nightscout", default), onlySite: false))
            .Should().BeFalse();

    private static Task<IReadOnlyList<string>> Guarded(params (string Key, string Value)[] instance) =>
        OnTheGuard(instance, guard => guard.GetGuardedKeysAsync("nightscout", Stored(), default));

    private static Task<IReadOnlyList<string>> Refused(string saved, params (string Key, string Value)[] instance) =>
        OnTheGuard(instance, guard => guard.GetGuardedRefusalsAsync("nightscout", JsonDocument.Parse(saved), Stored(), default));

    private static async Task<T> OnTheGuard<T>(
        (string Key, string Value)[] instance, Func<IConnectorConfigurationGuard, Task<T>> judge, bool onlySite = true)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        using var context = db.CreateContext(Guid.CreateVersion7());

        return await judge(ConnectorHistoryReachTests.ConfigurationService(
            context,
            new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
            new ConfigurationBuilder()
                .AddInMemoryCollection(instance.Select(s => KeyValuePair.Create(s.Key, (string?)s.Value)))
                .Build(),
            onlySite));
    }

    private static StoredConnectorConfiguration Stored() => new(new ConnectorConfigurationResponse(), [], HoldsStoredSecret: false);
}
