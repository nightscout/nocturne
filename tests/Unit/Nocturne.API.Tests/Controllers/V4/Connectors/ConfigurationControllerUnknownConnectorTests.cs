using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V4.Connectors;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.Connectors;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V4.Connectors;

/// <summary>
/// No action stores a row for, or answers with success for, a name that is not a connector. A row left
/// by a connector the code no longer has can be read, turned off and deleted, and nothing else.
/// </summary>
[Trait("Category", "Unit")]
public class ConfigurationControllerUnknownConnectorTests : IDisposable
{
    private const string Retired = "retiredconnector";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly ConnectorConfigurationService _service;
    private readonly ConfigurationController _controller;

    public ConfigurationControllerUnknownConnectorTests()
    {
        _db = TestDbContextFactory.CreateSqlite();
        var tenantId = Guid.CreateVersion7();
        _dbContext = _db.CreateContext(tenantId);
        _dbContext.Tenants.Add(new TenantEntity
        {
            Id = tenantId,
            Slug = "unknown-connector",
            DisplayName = "Unknown connector",
            IsActive = true,
        });
        _dbContext.SaveChanges();

        _service = new ConnectorConfigurationService(
            new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System),
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            new MarkingSecrets(),
            Mock.Of<ISignalRBroadcastService>(),
            new TestAuditActor(),
            Mock.Of<ITenantAccessor>(),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);

        var httpContext = new DefaultHttpContext();
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = Guid.CreateVersion7(),
        };
        httpContext.Items["GrantedScopes"] = (IReadOnlySet<string>)new HashSet<string> { Scope.FullAccess };
        _controller = new ConfigurationController(_service, _service, NullLogger<ConfigurationController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    public static TheoryData<string, string> ActionsAndUnknownNames()
    {
        var data = new TheoryData<string, string>();
        foreach (var action in ActionsTakingAConnector().Select(action => action.Name))
        {
            data.Add(action, "notaconnector");
            data.Add(action, new string('c', 101));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ActionsAndUnknownNames))]
    public async Task ANameThatIsNotAConnector_Is404AndStoresNothing(string action, string connectorName)
    {
        ShouldBeNotFound(await CallAsync(action, connectorName));

        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TurningOffANameThatIsNotAConnector_Is404AndStoresNothing()
    {
        ShouldBeNotFound(await SetActiveAsync("notaconnector", false));

        (await RowsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Dexcom")]
    [InlineData("dexcom")]
    [InlineData("DEXCOM")]
    public async Task AConnectorInAnyCase_WritesTheOneStoredRow(string connectorName)
    {
        await _service.SaveConfigurationAsync("Dexcom", JsonDocument.Parse("""{"enabled":false}"""));

        (await SetActiveAsync(connectorName, true)).Should().BeOfType<NoContentResult>();
        (await _controller.SaveSecrets(connectorName, Password(), CancellationToken.None)).Should().BeOfType<OkObjectResult>();

        (await RowsAsync()).Should().ContainSingle().Which.ConnectorName.Should().Be("dexcom");
        var stored = await _service.GetStoredAsync("dexcom");
        stored!.Response.IsActive.Should().BeTrue();
        stored.HoldsStoredSecret.Should().BeTrue();
    }

    [Fact]
    public async Task AStoredConnectorTheCodeNoLongerHas_IsReadTurnedOffAndDeletedInAnyCase()
    {
        await SeedRetiredAsync(enabled: true);

        (await _controller.GetConfiguration("RetiredConnector", CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>();
        (await SetActiveAsync("RetiredConnector", false)).Should().BeOfType<NoContentResult>();
        (await _service.GetStoredAsync(Retired))!.Response.IsActive.Should().BeFalse();

        (await _controller.DeleteConfiguration("RetiredConnector", NoUnreadRecords.Instance, CancellationToken.None))
            .Should().BeOfType<NoContentResult>();
        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task AStoredConnectorTheCodeNoLongerHas_IsNotTurnedOnGivenSecretsOrSaved()
    {
        await SeedRetiredAsync(enabled: false);

        ShouldBeNotFound(await SetActiveAsync(Retired, true));
        ShouldBeNotFound(await _controller.SaveSecrets(Retired, Password(), CancellationToken.None));
        ShouldBeNotFound((await _controller.SaveConfiguration(
            Retired, JsonDocument.Parse("""{"enabled":true}"""), approvedOrigins: null, CancellationToken.None)).Result);

        var stored = (await _service.GetStoredAsync(Retired))!;
        stored.Response.IsActive.Should().BeFalse();
        stored.HoldsStoredSecret.Should().BeFalse();
    }

    [Fact]
    public void EveryActionThatTakesAConnector_Declares404()
    {
        ActionsTakingAConnector()
            .Where(action => action.GetCustomAttributes<ProducesResponseTypeAttribute>()
                .All(response => response.StatusCode != StatusCodes.Status404NotFound))
            .Select(action => action.Name)
            .Should().BeEmpty();
    }

    private static IEnumerable<MethodInfo> ActionsTakingAConnector() =>
        typeof(ConfigurationController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.GetParameters().Any(parameter => parameter.Name == "connectorName"));

    private async Task<IActionResult?> CallAsync(string action, string connectorName)
    {
        var ct = CancellationToken.None;
        return action switch
        {
            nameof(ConfigurationController.GetConfiguration) =>
                (await _controller.GetConfiguration(connectorName, ct)).Result,
            nameof(ConfigurationController.GetSchema) =>
                (await _controller.GetSchema(connectorName, ct)).Result,
            nameof(ConfigurationController.GetEffectiveConfiguration) =>
                (await _controller.GetEffectiveConfiguration(connectorName, ct)).Result,
            nameof(ConfigurationController.SaveConfiguration) =>
                (await _controller.SaveConfiguration(connectorName, JsonDocument.Parse("{}"), approvedOrigins: null, ct)).Result,
            nameof(ConfigurationController.SaveSecrets) =>
                await _controller.SaveSecrets(connectorName, Password(), ct),
            nameof(ConfigurationController.VerifyCredentials) =>
                (await _controller.VerifyCredentials(connectorName, new VerifyConnectorCredentialsRequest(), [], ct)).Result,
            nameof(ConfigurationController.GetPeople) =>
                (await _controller.GetPeople(connectorName, new VerifyConnectorCredentialsRequest(), [], ct)).Result,
            nameof(ConfigurationController.SetActive) => await SetActiveAsync(connectorName, true),
            nameof(ConfigurationController.AcceptOtherPerson) =>
                await _controller.AcceptOtherPerson(connectorName, new AcceptOtherPersonRequest("person"), ct),
            nameof(ConfigurationController.DeleteConfiguration) =>
                await _controller.DeleteConfiguration(connectorName, NoUnreadRecords.Instance, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Call the new action here."),
        };
    }

    private Task<IActionResult> SetActiveAsync(string connectorName, bool isActive) =>
        _controller.SetActive(connectorName, new SetActiveRequest { IsActive = isActive }, CancellationToken.None);

    private Task SeedRetiredAsync(bool enabled) =>
        _service.SaveConfigurationAsync(Retired, JsonDocument.Parse(JsonSerializer.Serialize(new { enabled })));

    private static Dictionary<string, string> Password() => new() { ["password"] = "s" };

    private Task<List<ConnectorConfigurationEntity>> RowsAsync() =>
        _dbContext.ConnectorConfigurations.AsNoTracking().ToListAsync();

    private static void ShouldBeNotFound(IActionResult? result) =>
        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
}
