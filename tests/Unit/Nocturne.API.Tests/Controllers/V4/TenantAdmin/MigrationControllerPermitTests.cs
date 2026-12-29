using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.TenantAdmin;

/// <summary>
/// A test or a start holds the <see cref="PrivateAddressPermit"/> for the source a platform administrator names,
/// where it is on a private network, and for the origins approved for a connector.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationControllerPermitTests
{
    private const string Home = "http://192.168.1.20:1337";

    private readonly Mock<IMigrationJobService> _migrations = new();
    private readonly Mock<IConnectorConfigurationService> _connectors = new();
    private IReadOnlyCollection<string>? _held;

    public MigrationControllerPermitTests()
    {
        _migrations
            .Setup(m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .Callback(() => _held = PrivateAddressPermit.Origins)
            .ReturnsAsync(new MigrationJobInfo { Id = Guid.CreateVersion7(), Mode = MigrationMode.Api, CreatedAt = DateTime.UtcNow });
        _migrations
            .Setup(m => m.TestConnectionAsync(It.IsAny<TestMigrationConnectionRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => _held = PrivateAddressPermit.Origins)
            .ReturnsAsync(new TestMigrationConnectionResult());
        _connectors
            .Setup(c => c.GetSecretsAsync("nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
    }

    private MigrationController Controller(bool platformAdmin)
    {
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, IsPlatformAdmin = platformAdmin };
        var origins = new PrivateOrigins((_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("93.184.216.34")]));
        return new(
            _migrations.Object, _connectors.Object, new SettableTenantAccessor(), origins, TimeProvider.System,
            NullLogger<MigrationController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    public static TheoryData<bool, string, string[]> ApiSources => new()
    {
        { true, Home + "/ns?token=x", [Home] },
        { true, "https://ns.example", [] },
        { false, Home, [] },
    };

    [Theory]
    [MemberData(nameof(ApiSources))]
    public async Task An_API_source_is_tested_and_started_under_the_permit_for_its_origin(bool platformAdmin, string url, string[] permitted)
    {
        await Controller(platformAdmin).TestConnection(
            new TestMigrationConnectionRequest { Mode = MigrationMode.Api, NightscoutUrl = url }, CancellationToken.None);
        _held.Should().Equal(permitted);

        _held = null;
        await Controller(platformAdmin).StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.Api, NightscoutUrl = url }, CancellationToken.None);
        _held.Should().Equal(permitted);
    }

    [Theory]
    [InlineData(true, "mongodb://10.0.0.5:27017")]
    [InlineData(false)]
    public async Task A_database_source_is_tested_and_started_under_the_permit_for_its_servers(bool platformAdmin, params string[] permitted)
    {
        const string connection = "mongodb://owner:pass@10.0.0.5/ns";

        await Controller(platformAdmin).TestConnection(
            new TestMigrationConnectionRequest { Mode = MigrationMode.MongoDb, MongoConnectionString = connection, MongoDatabaseName = "ns" },
            CancellationToken.None);
        _held.Should().Equal(permitted);

        _held = null;
        await Controller(platformAdmin).StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.MongoDb, MongoConnectionString = connection, MongoDatabaseName = "ns" },
            CancellationToken.None);
        _held.Should().Equal(permitted);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task A_start_from_a_connector_has_the_permit_where_its_address_is_approved(bool platformAdmin, bool approved)
    {
        SavedConnector(approved ? [Home] : []);

        await Controller(platformAdmin).StartFromConnector("nightscout", CancellationToken.None);

        _held.Should().Equal(approved ? [Home] : []);
    }

    [Fact]
    public async Task A_start_from_a_connector_whose_address_has_to_be_approved_is_refused_and_names_it()
    {
        SavedConnector([]);
        ToApprove(Home, "http://10.0.0.5");

        var refused = (await Controller(platformAdmin: true).StartFromConnector("nightscout", CancellationToken.None))
            .Result.Should().BeOfType<ObjectResult>().Subject;

        refused.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var problem = refused.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Extensions["code"].Should().Be(ApprovedAddresses.NotApprovedCode);
        problem.Extensions["origins"].Should().BeEquivalentTo(new[] { Home });
        _held.Should().BeNull();
    }

    [Fact]
    public async Task A_start_from_a_connector_does_not_ask_about_an_address_it_does_not_read()
    {
        SavedConnector([Home]);
        ToApprove("http://10.0.0.5");

        await Controller(platformAdmin: true).StartFromConnector("nightscout", CancellationToken.None);

        _held.Should().Equal(Home);
    }

    private void SavedConnector(string[] approved)
    {
        var saved = new ConnectorConfigurationResponse
        {
            ConnectorName = "nightscout",
            Configuration = JsonDocument.Parse(JsonSerializer.Serialize(new { url = Home })),
            ApprovedOrigins = approved,
        };
        _connectors.Setup(c => c.GetConfigurationAsync("nightscout", It.IsAny<CancellationToken>())).ReturnsAsync(saved);
        _connectors.Setup(c => c.GetStoredAsync("nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredConnectorConfiguration(saved, [], false));
    }

    private void ToApprove(params string[] origins) =>
        _connectors
            .Setup(c => c.GetOriginsToApproveAsync(
                "nightscout", It.IsAny<JsonDocument>(), It.IsAny<StoredConnectorConfiguration?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(origins);
}
