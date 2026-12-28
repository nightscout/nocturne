using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Dexcom.Configurations;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>
/// The connector form shows a value the server's own settings give and leaves it out of the save, so
/// a required field may be missing exactly when the server gives it a value and the tenant stores none.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorConfigurationRequiredFieldTests : IDisposable
{
    private const string Account = "server-account";
    private const string ServerUrl = "https://server.example/hidden-path";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;

    public ConnectorConfigurationRequiredFieldTests()
    {
        _ = typeof(DexcomConnectorConfiguration);
        _ = typeof(NightscoutConnectorConfiguration);

        _db = TestDbContextFactory.CreateSqlite();
        var tenantId = Guid.CreateVersion7();
        _dbContext = _db.CreateContext(tenantId);
        _dbContext.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "required", DisplayName = "Required", IsActive = true });
        _dbContext.SaveChanges();
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("Dexcom", "Connectors:Dexcom:Username", Account)]
    [InlineData("Nightscout", "Connectors:Nightscout:Url", ServerUrl)]
    public async Task A_required_field_the_server_gives_may_be_left_out_and_is_not_copied(string connector, string key, string value)
    {
        var service = Service(new() { [key] = value });

        var saved = await SaveAsync(service, connector, """{"enabled":true}""");

        var response = saved.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ConnectorConfigurationResponse>().Subject;
        response.Configuration.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("enabled");
        var stored = await service.GetConfigurationAsync(connector);
        stored!.Configuration.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("enabled");
    }

    [Theory]
    [InlineData("Dexcom", "username", "Connectors:Dexcom:Server", "US")]
    [InlineData("Dexcom", "username", "Connectors:Dexcom:Username", "  ")]
    [InlineData("Dexcom", "username", "Connectors:Glooko:Email", Account)]
    [InlineData("Nightscout", "url", "Connectors:Nightscout:RealtimeUrl", ServerUrl)]
    public async Task A_required_field_nothing_gives_a_value_is_refused(string connector, string field, string key, string value)
    {
        var service = Service(new() { [key] = value });

        var saved = await SaveAsync(service, connector, """{"enabled":true}""");

        var refusal = saved.Result.Should().BeAssignableTo<ObjectResult>().Subject;
        refusal.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        JsonSerializer.Serialize(refusal.Value).Should().Contain($"Required field \\u0027{field}\\u0027 is missing");
        (await service.GetConfigurationAsync(connector)).Should().BeNull();
    }

    [Fact]
    public async Task A_save_that_drops_the_stored_account_for_the_servers_is_refused()
    {
        var service = Service(new() { ["Connectors:Dexcom:Username"] = Account });
        await service.SaveConfigurationAsync("Dexcom", JsonDocument.Parse("""{"username":"own-account"}"""));

        var saved = await SaveAsync(service, "Dexcom", """{"enabled":true}""");

        saved.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        (await service.GetConfigurationAsync("Dexcom"))!.Configuration.RootElement
            .GetProperty("username").GetString().Should().Be("own-account");
    }

    [Fact]
    public async Task A_blank_stored_account_does_not_keep_a_save_from_leaving_it_out()
    {
        var service = Service(new() { ["Connectors:Dexcom:Username"] = Account });
        await service.SaveConfigurationAsync("Dexcom", JsonDocument.Parse("""{"username":""}"""));

        (await SaveAsync(service, "Dexcom", """{"enabled":true}""")).Result.Should().BeOfType<OkObjectResult>();
    }

    private ConnectorConfigurationService Service(Dictionary<string, string?> settings) => new(
        new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System),
        new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
        new OAuthGrantRepository(_dbContext.AsFactory()),
        new MarkingSecrets(),
        Mock.Of<ISignalRBroadcastService>(),
        new TestAuditActor(),
        Mock.Of<ITenantAccessor>(),
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
        FixedOnlySite.Yes,
        NoPrivateOrigins.Instance,
        Mock.Of<IHostEnvironment>(),
        [],
        TimeProvider.System,
        NullLogger<ConnectorConfigurationService>.Instance);

    private static Task<ActionResult<ConnectorConfigurationResponse>> SaveAsync(
        ConnectorConfigurationService service, string connector, string configuration)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = Guid.CreateVersion7(),
        };
        httpContext.Items["GrantedScopes"] = MemberScopeResolver.Resolve(
            new HashSet<string>(RoleSeeds.Permissions[RoleSeeds.Owner]), AuthType.SessionCookie, new HashSet<string>());

        return new ConfigurationController(service, service, NullLogger<ConfigurationController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        }.SaveConfiguration(connector, JsonDocument.Parse(configuration), approvedOrigins: null, default);
    }
}
