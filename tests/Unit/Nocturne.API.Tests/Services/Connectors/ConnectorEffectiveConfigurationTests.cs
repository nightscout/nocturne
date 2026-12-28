using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// Characterizes what the connector effective-configuration read returns. The account identifier
/// (username/email) is not a <c>Secret</c> property, so it is included in the effective values;
/// that is why the endpoint returning them must require authentication
/// (<see cref="Controllers.V4.Connectors.ConfigurationControllerAttributeTests"/>). Passwords and
/// other secrets are excluded here regardless of the transport gate.
/// </summary>
public class ConnectorEffectiveConfigurationTests : IDisposable
{
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;

    public ConnectorEffectiveConfigurationTests()
    {
        // Force-load the Glooko connector assembly so the service's reflection-based type lookup
        // (AppDomain scan for [ConnectorRegistration]) can resolve "Glooko".
        _ = typeof(GlookoConnectorConfiguration);

        _db = TestDbContextFactory.CreateSqlite();

        _dbContext = _db.CreateContext(Guid.CreateVersion7());
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
    }

    private ConnectorConfigurationService CreateService(IConfiguration configuration, bool onlySite = true) =>
        new(
            new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System),
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            Mock.Of<ISecretEncryptionService>(),
            Mock.Of<ISignalRBroadcastService>(),
            new TestAuditActor(),
            Mock.Of<ITenantAccessor>(),
            configuration,
            new FixedOnlySite(onlySite),
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            Enumerable.Empty<IConnectorCacheInvalidator>(),
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);

    [Theory]
    [InlineData(null, true)]
    [InlineData("false", false)]
    public async Task GetEffectiveConfiguration_OnAServerWithSeveralSites_HoldsTheServersSwitchAlone(string? enabled, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Glooko:Email"] = "connector-user@example.test",
                ["CONNECT_GLOOKO_ENABLED"] = enabled,
            })
            .Build();

        var effective = await CreateService(configuration, onlySite: false).GetEffectiveConfigurationAsync("Glooko");

        ((string?)effective!["email"]).Should().BeNullOrEmpty();
        effective["enabled"].Should().Be(expected);
    }

    [Fact]
    public async Task GetEffectiveConfiguration_IncludesAccountIdentifier_ExcludesSecret()
    {
        // A connector configured with an account identifier and a secret. The account email is a
        // non-secret field, so a filter that did nothing would return it — this seeds the value the
        // filter and the authorization gate must handle.
        const string accountEmail = "connector-user@example.test";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Glooko:Email"] = accountEmail,
                ["Connectors:Glooko:Password"] = "connector-secret",
            })
            .Build();

        var service = CreateService(configuration);

        var effective = await service.GetEffectiveConfigurationAsync("Glooko");

        effective.Should().NotBeNull();

        // The account identifier is present — this is the data the anonymous leak exposed, and the
        // legitimate authenticated caller still needs it to render the configuration form.
        effective!.Should().ContainKey("email");
        effective["email"].Should().Be(accountEmail);

        // Secrets are never part of the effective values.
        effective.Should().NotContainKey("password");
    }

    [Theory]
    [InlineData("https://ns.example.com/token-abc/", "ns.example.com/…")]
    [InlineData("https://ns.example.com?token=abc", "ns.example.com")]
    [InlineData("https://ns.example.com/site?token=abc", "ns.example.com/…")]
    [InlineData("https://ns.example.com", "ns.example.com")]
    public async Task GetEffectiveConfiguration_ShowsAnAddressOnlyInItsShownForm(string stored, string shown)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Nightscout:Url"] = stored,
                ["Connectors:Nightscout:RealtimeUrl"] = stored,
                ["Connectors:Nightscout:ApiSecret"] = "connector-secret",
            })
            .Build();

        var effective = await CreateService(configuration).GetEffectiveConfigurationAsync("Nightscout");

        effective.Should().NotBeNull();
        effective!["url"].Should().Be(shown);
        effective["realtimeUrl"].Should().Be(shown);
        effective.Should().NotContainKey("apiSecret");
    }

    [Fact]
    public async Task GetEffectiveConfiguration_OfTheInstancesVariables_ShowsTheAccountAndTheHostAndNoSecret()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CONNECT_GLOOKO_EMAIL"] = "connector-user@example.test",
                ["CONNECT_GLOOKO_PASSWORD"] = "variable-secret",
                ["CONNECT_NIGHTSCOUT_URL"] = "https://ns.example.com/path-secret/?token=query-secret",
                ["CONNECT_NIGHTSCOUT_API_SECRET"] = "variable-secret",
            })
            .Build();
        var service = CreateService(configuration);

        var glooko = await service.GetEffectiveConfigurationAsync("Glooko");
        var nightscout = await service.GetEffectiveConfigurationAsync("Nightscout");

        glooko!["email"].Should().Be("connector-user@example.test");
        nightscout!["url"].Should().Be("ns.example.com/…");
        JsonSerializer.Serialize(new { glooko, nightscout }).Should().NotContain("-secret");
    }

    [Fact]
    public async Task GetEffectiveConfiguration_LeavesAnotherConnectorsNonAddressValueAsItIs()
    {
        const string accountEmail = "connector-user@example.test";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Connectors:Glooko:Email"] = accountEmail,
                ["Connectors:Glooko:Server"] = "EU",
            })
            .Build();

        var effective = await CreateService(configuration).GetEffectiveConfigurationAsync("Glooko");

        effective.Should().NotBeNull();
        effective!["email"].Should().Be(accountEmail);
        effective["server"].Should().Be("EU");
    }
}
