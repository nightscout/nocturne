using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.TenantAdmin;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Services.Migration;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.TenantAdmin;

/// <summary>
/// A Nightscout URL is accepted as the connector accepts it, a bare host included, and anything
/// that is not an http or https address is refused before a job starts.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationControllerUrlTests
{
    private readonly Mock<IMigrationJobService> _migrations = new();
    private readonly Mock<IConnectorConfigurationService> _connectors = new();

    public MigrationControllerUrlTests()
    {
        _migrations
            .Setup(m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MigrationJobInfo { Id = Guid.CreateVersion7(), Mode = MigrationMode.Api, CreatedAt = DateTime.UtcNow });
        _migrations
            .Setup(m => m.ResolveSource(It.IsAny<MigrationSourceFields>(), It.IsAny<bool>()))
            .Returns((MigrationSourceFields requested, bool _) => requested);
        _connectors
            .Setup(c => c.GetSecretsAsync("nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
    }

    private MigrationController Controller(HttpContext? http = null) =>
        new(_migrations.Object, _connectors.Object, new SettableTenantAccessor(), NoPrivateOrigins.Instance, TimeProvider.System, NullLogger<MigrationController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http ?? new DefaultHttpContext() },
        };

    private static HttpContext InactiveCaller()
    {
        var subjectId = Guid.CreateVersion7();
        var tenantId = Guid.CreateVersion7();
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = subjectId, TenantId = tenantId };
        new RequestMembership(subjectId, tenantId, null) { SubjectIsInactive = true }.StoreOn(http);
        return http;
    }

    [Fact]
    public async Task An_inactive_caller_cannot_start_a_migration_and_no_job_starts()
    {
        var controller = Controller(InactiveCaller());

        var started = await controller.StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.Api, NightscoutUrl = "https://ns.example" }, CancellationToken.None);
        var fromConnector = await controller.StartFromConnector("nightscout", CancellationToken.None);

        started.Result.Should().BeOfType<ChallengeResult>();
        fromConnector.Result.Should().BeOfType<ChallengeResult>();
        _migrations.Verify(
            m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_caller_held_to_the_last_24_hours_cannot_start_a_migration(bool byDirectReasonAlone)
    {
        ConnectorUrl("https://ns.example");
        var http = new DefaultHttpContext
        {
            RequestServices = Infrastructure.TestRequestServices.Build(clamped: !byDirectReasonAlone),
        };
        if (byDirectReasonAlone)
            http.SetGrantCeiling(new GrantCeiling(new HashSet<string> { Scope.FullAccess }, null, HistoryClamped: true));
        var controller = Controller(http);

        var started = await controller.StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.Api, NightscoutUrl = "https://ns.example" }, CancellationToken.None);
        var fromConnector = await controller.StartFromConnector("nightscout", CancellationToken.None);

        started.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        fromConnector.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(403);
        _migrations.Verify(
            m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private void ConnectorUrl(string url) =>
        _connectors
            .Setup(c => c.GetConfigurationAsync("nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "nightscout",
                Configuration = JsonDocument.Parse(JsonSerializer.Serialize(new { url })),
            });

    [Theory]
    [InlineData("https://ns.example")]
    [InlineData(null)]
    public async Task GetHistory_compares_the_runs_with_the_saved_address(string? saved)
    {
        if (saved is not null)
            ConnectorUrl(saved);
        MigrationJobInfo[] runs = [new() { Id = Guid.CreateVersion7(), Mode = MigrationMode.Api, CreatedAt = DateTime.UtcNow }];
        _migrations.Setup(m => m.GetHistoryAsync(It.IsAny<Guid>(), saved, It.IsAny<CancellationToken>())).ReturnsAsync(runs);

        var history = await Controller().GetHistory(CancellationToken.None);

        history.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(runs);
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(0, false)]
    public async Task StartFromConnector_imports_the_history_the_connector_is_set_to(int historyDays, bool bounded)
    {
        _connectors
            .Setup(c => c.GetConfigurationAsync("nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "nightscout",
                Configuration = JsonDocument.Parse(JsonSerializer.Serialize(new { url = "https://ns.example", historyDays })),
            });
        StartMigrationRequest? started = null;
        _migrations
            .Setup(m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .Callback<StartMigrationRequest, TenantContext?, CredentialMaker?, CancellationToken>((request, _, _, _) => started = request)
            .ReturnsAsync(new MigrationJobInfo { Id = Guid.CreateVersion7(), Mode = MigrationMode.Api, CreatedAt = DateTime.UtcNow });

        await Controller().StartFromConnector("nightscout", CancellationToken.None);

        if (bounded)
            started!.StartDate.Should().BeCloseTo(DateTime.UtcNow.AddDays(-historyDays), TimeSpan.FromMinutes(1));
        else
            started!.StartDate.Should().BeNull();
    }

    [Theory]
    [InlineData("{}", "", "")]
    [InlineData("""{"syncBoluses":false}""", "Boluses", "")]
    [InlineData("""{"syncDeviceStatus":false,"syncGlucose":false}""", "Glucose,DeviceStatus", "subjects,treatments,profile,food,activity")]
    [InlineData("""{"syncBoluses":false,"syncCarbIntake":false,"syncManualBG":false,"syncBolusCalculations":false,"syncNotes":false,"syncDeviceEvents":false}""",
        "ManualBG,Boluses,CarbIntake,BolusCalculations,Notes,DeviceEvents", "subjects,entries,devicestatus,profile,food,activity")]
    public async Task StartFromConnector_keeps_the_switches_of_the_connector(string switches, string off, string collections)
    {
        var saved = System.Text.Json.Nodes.JsonNode.Parse(switches)!;
        saved["url"] = "https://ns.example";
        _connectors
            .Setup(c => c.GetConfigurationAsync("nightscout", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "nightscout",
                Configuration = JsonDocument.Parse(saved.ToJsonString()),
            });
        StartMigrationRequest? started = null;
        _migrations
            .Setup(m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .Callback<StartMigrationRequest, TenantContext?, CredentialMaker?, CancellationToken>((request, _, _, _) => started = request)
            .ReturnsAsync(new MigrationJobInfo { Id = Guid.CreateVersion7(), Mode = MigrationMode.Api, CreatedAt = DateTime.UtcNow });

        await Controller().StartFromConnector("nightscout", CancellationToken.None);

        string.Join(',', started!.SwitchedOff.Order()).Should().Be(off);
        string.Join(',', started.Collections).Should().Be(collections);
    }

    private static ProblemDetails ShouldBeRefused(IActionResult? result, string code)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(400);
        var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
        details.Extensions["code"].Should().Be(code);
        return details;
    }

    private static void ShouldBeRefused(IActionResult? result) =>
        ShouldBeRefused(result, MigrationProblemCodes.UrlInvalid).Detail.Should().Be(NightscoutAddress.InvalidUrlMessage);

    private static HttpContext PlatformAdmin()
    {
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, IsPlatformAdmin = true };
        return http;
    }

    [Fact]
    public async Task StartMigration_refuses_a_missing_nightscout_url_with_its_code()
    {
        var response = await Controller(PlatformAdmin()).StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.Api }, CancellationToken.None);

        ShouldBeRefused(response.Result, MigrationProblemCodes.UrlMissing);
    }

    [Theory]
    [InlineData(null, "ns", MigrationProblemCodes.MongoConnectionMissing)]
    [InlineData("mongodb://owner:hunter2@db.example", null, MigrationProblemCodes.MongoDatabaseMissing)]
    public async Task StartMigration_refuses_a_missing_mongo_setting_with_its_code(string? connection, string? database, string code)
    {
        var response = await Controller(PlatformAdmin()).StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.MongoDb, MongoConnectionString = connection, MongoDatabaseName = database },
            CancellationToken.None);

        ShouldBeRefused(response.Result, code);
    }

    [Fact]
    public async Task StartFromConnector_refuses_a_connector_with_no_saved_configuration_without_naming_it()
    {
        var response = await Controller().StartFromConnector("hunter2-connector", CancellationToken.None);

        var details = ShouldBeRefused(response.Result, MigrationProblemCodes.ConnectorNotSaved);
        details.Detail.Should().NotContain("hunter2");
    }

    private void AlreadyRunning() =>
        _migrations
            .Setup(m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MigrationAlreadyRunningException(Guid.Parse("11111111-1111-1111-1111-111111111111")));

    private static void ShouldBeConflict(IActionResult? result)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(409);
        var details = problem.Value.Should().BeOfType<ProblemDetails>().Subject;
        details.Extensions["code"].Should().Be(MigrationProblemCodes.AlreadyRunning);
        details.Detail.Should().NotContain("11111111");
    }

    [Fact]
    public async Task StartMigration_answers_a_run_already_going_with_its_code_and_no_job_id()
    {
        AlreadyRunning();

        var response = await Controller().StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.Api, NightscoutUrl = "https://ns.example" }, CancellationToken.None);

        ShouldBeConflict(response.Result);
    }

    [Fact]
    public async Task StartFromConnector_answers_a_run_already_going_with_its_code_and_no_job_id()
    {
        ConnectorUrl("https://ns.example");
        AlreadyRunning();

        var response = await Controller().StartFromConnector("nightscout", CancellationToken.None);

        ShouldBeConflict(response.Result);
    }

    [Fact]
    public async Task StartFromConnector_refuses_a_saved_connector_with_no_url()
    {
        ConnectorUrl("");

        var response = await Controller().StartFromConnector("nightscout", CancellationToken.None);

        ShouldBeRefused(response.Result, MigrationProblemCodes.ConnectorNoUrl);
    }

    [Theory]
    [InlineData("ftp://ns.example/nightscout")]
    [InlineData("/nightscout")]
    public async Task StartMigration_refuses_an_address_that_is_not_http(string url)
    {
        var response = await Controller().StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.Api, NightscoutUrl = url }, CancellationToken.None);

        ShouldBeRefused(response.Result);
        _migrations.Verify(
            m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData("ns.example/nightscout")]
    [InlineData("https://ns.example/nightscout?token=synthetic-token")]
    public async Task StartMigration_accepts_what_the_connector_accepts(string url)
    {
        var response = await Controller().StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.Api, NightscoutUrl = url }, CancellationToken.None);

        response.Result.Should().BeOfType<AcceptedAtActionResult>();
    }

    [Fact]
    public async Task StartFromConnector_refuses_a_saved_address_that_is_not_http()
    {
        ConnectorUrl("ftp://ns.example/nightscout");

        var response = await Controller().StartFromConnector("nightscout", CancellationToken.None);

        ShouldBeRefused(response.Result);
        _migrations.Verify(
            m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task StartFromConnector_starts_from_a_saved_bare_host()
    {
        ConnectorUrl("ns.example/nightscout");

        var response = await Controller().StartFromConnector("nightscout", CancellationToken.None);

        response.Result.Should().BeOfType<AcceptedAtActionResult>();
        _migrations.Verify(m => m.StartMigrationAsync(
            It.Is<StartMigrationRequest>(r => r.NightscoutUrl == "ns.example/nightscout"),
            It.IsAny<TenantContext?>(),
            It.IsAny<CredentialMaker?>(),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_start_by_a_session_whose_grant_was_revoked_after_it_was_read_is_refused_and_no_job_starts()
    {
        ConnectorUrl("https://ns.example");
        var http = new DefaultHttpContext();
        http.PresentRevokedGrant(Guid.CreateVersion7());
        var controller = Controller(http);
        controller.ProblemDetailsFactory = new EchoingProblemDetailsFactory();

        var started = await controller.StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.Api, NightscoutUrl = "https://ns.example" }, CancellationToken.None);
        var fromConnector = await controller.StartFromConnector("nightscout", CancellationToken.None);

        foreach (var result in new[] { started.Result, fromConnector.Result })
        {
            var problem = result.Should().BeOfType<ObjectResult>().Subject;
            problem.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(HttpContextExtensions.CallerAccessChangedDetail);
        }
        _migrations.Verify(
            m => m.StartMigrationAsync(It.IsAny<StartMigrationRequest>(), It.IsAny<TenantContext?>(), It.IsAny<CredentialMaker?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Each_start_names_the_caller_and_their_access_end_as_the_starter()
    {
        ConnectorUrl("https://ns.example");
        var subjectId = Guid.CreateVersion7();
        var tenantId = Guid.CreateVersion7();
        var end = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = subjectId, TenantId = tenantId };
        var access = new TenantMemberAccess(new HashSet<string> { Scope.FullAccess }, false, end);
        new RequestMembership(subjectId, tenantId, new MembershipFacts(Guid.CreateVersion7(), access, access, null)).StoreOn(http);
        var controller = Controller(http);

        await controller.StartMigration(
            new StartMigrationRequest { Mode = MigrationMode.Api, NightscoutUrl = "https://ns.example" }, CancellationToken.None);
        await controller.StartFromConnector("nightscout", CancellationToken.None);

        _migrations.Verify(
            m => m.StartMigrationAsync(
                It.IsAny<StartMigrationRequest>(),
                It.IsAny<TenantContext?>(),
                new CredentialMaker(subjectId, end, ReadAsMember: true),
                It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }
}
