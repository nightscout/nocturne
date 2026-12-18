using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Controllers.Admin;

public class ConnectorCaptureAdminControllerTests
{
    private const string Connector = "carelink";
    private const string SecretBody = """{"sg":143,"marker":"only-in-the-body"}""";
    private const string SecretUrl = "https://carelink.example/patient/only-in-the-url";

    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _operatorId = Guid.CreateVersion7();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.Zero));
    private readonly ConnectorResponseCaptureStore _store;
    private readonly Mock<ITenantService> _tenants = new();
    private readonly Mock<IAuthAuditService> _audit = new();

    public ConnectorCaptureAdminControllerTests()
    {
        _store = new ConnectorResponseCaptureStore(_clock);
        _tenants.Setup(t => t.GetByIdAsync(_tenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantDetailDto(_tenantId, "acme", "Acme", true, DateTime.UtcNow, []));
    }

    private ConnectorCaptureAdminController Controller() => new(_store, _tenants.Object, _audit.Object, _clock)
    {
        ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                Items =
                {
                    ["AuthContext"] = new AuthContext
                    {
                        IsAuthenticated = true,
                        AuthType = AuthType.SessionCookie,
                        SubjectId = _operatorId,
                        IsPlatformAdmin = true,
                    },
                },
            },
        },
    };

    [Fact]
    public async Task Arming_arms_the_store_and_writes_an_audit_row_naming_the_tenant_and_connector()
    {
        var until = _clock.GetUtcNow().AddHours(2);

        var result = await Controller().Arm(
            _tenantId, "CareLink", new ArmConnectorCaptureRequest { MaxResponses = 3, Until = until }, default);

        var arm = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<CaptureArm>().Subject;
        arm.ConnectorId.Should().Be(Connector);
        arm.RemainingResponses.Should().Be(3);
        arm.Until.Should().Be(until);
        _store.GetArm(_tenantId, Connector).Should().Be(arm);

        _audit.Verify(a => a.LogAsync(
            AuthAuditEventType.ConnectorCaptureArmed, null, true,
            It.IsAny<string?>(), It.IsAny<string?>(), null,
            It.Is<string?>(d => d!.Contains("\"connector\":\"carelink\"") && d.Contains("\"maxResponses\":3")),
            null, null, _tenantId), Times.Once);
    }

    [Fact]
    public async Task Arming_without_limits_takes_five_responses_for_a_day()
    {
        var result = await Controller().Arm(_tenantId, Connector, new ArmConnectorCaptureRequest(), default);

        var arm = (CaptureArm)((OkObjectResult)result.Result!).Value!;
        arm.RemainingResponses.Should().Be(5);
        arm.Until.Should().Be(_clock.GetUtcNow() + ConnectorResponseCaptureStore.Retention);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(51, 1)]
    [InlineData(5, -1)]
    [InlineData(5, 25)]
    public async Task An_arm_outside_the_limits_is_a_bad_request_and_writes_no_audit_row(int maxResponses, int hoursAhead)
    {
        var result = await Controller().Arm(
            _tenantId, Connector,
            new ArmConnectorCaptureRequest { MaxResponses = maxResponses, Until = _clock.GetUtcNow().AddHours(hoursAhead) },
            default);

        ShouldBeProblem(result.Result, StatusCodes.Status400BadRequest, "Bad Request", "MaxResponses must be between 1 and 50, and Until in the next 24 hours.");
        _store.GetArm(_tenantId, Connector).Should().BeNull();
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Downloading_returns_the_capture_and_writes_an_audit_row_that_holds_neither_its_body_nor_its_url()
    {
        var capture = _store.Add(_tenantId, Connector, "GET", SecretUrl, 200, "application/json", SecretBody);

        var result = await Controller().Download(_tenantId, Connector, capture.Id, default);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(capture);
        _audit.Verify(a => a.LogAsync(
            AuthAuditEventType.ConnectorCaptureDownloaded, null, true,
            It.IsAny<string?>(), It.IsAny<string?>(), null,
            It.Is<string?>(d => d!.Contains(capture.Id.ToString()) && d.Contains("\"connector\":\"carelink\"")
                && !d.Contains("only-in-the-body") && !d.Contains("only-in-the-url")),
            null, null, _tenantId), Times.Once);
    }

    [Fact]
    public async Task Listing_gives_the_arm_and_the_captures_without_their_bodies_and_writes_no_audit_row()
    {
        _store.Arm(_tenantId, Connector, 4, _clock.GetUtcNow().AddHours(1));
        var capture = _store.Add(_tenantId, Connector, "GET", SecretUrl, 200, "application/json", SecretBody);

        var result = await Controller().List(_tenantId, Connector, default);

        var list = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ConnectorCaptureList>().Subject;
        list.Arm!.RemainingResponses.Should().Be(4);
        var summary = list.Captures.Should().ContainSingle().Subject;
        summary.Id.Should().Be(capture.Id);
        summary.BodyLength.Should().Be(SecretBody.Length);
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Disarming_and_clearing_act_on_the_store()
    {
        _store.Arm(_tenantId, Connector, 4, _clock.GetUtcNow().AddHours(1));
        _store.Add(_tenantId, Connector, "GET", SecretUrl, 200, null, SecretBody);
        var controller = Controller();

        (await controller.Disarm(_tenantId, Connector, default)).Should().BeOfType<NoContentResult>();
        (await controller.Clear(_tenantId, Connector, default)).Should().BeOfType<NoContentResult>();

        _store.GetArm(_tenantId, Connector).Should().BeNull();
        _store.List(_tenantId, Connector).Should().BeEmpty();
        ShouldBeProblem(await controller.Disarm(_tenantId, Connector, default), StatusCodes.Status404NotFound, "Not Found", "is not armed");
    }

    [Fact]
    public async Task A_long_unknown_connector_is_quoted_cut_to_the_bound()
    {
        var result = await Controller().Arm(_tenantId, new string('x', 500), new ArmConnectorCaptureRequest(), default);

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be($"No tenant {_tenantId} with a connector '{new string('x', 61)}...' exists.");
    }

    [Fact]
    public async Task An_unknown_tenant_connector_or_capture_is_a_not_found_problem()
    {
        var controller = Controller();
        var unknownTenant = Guid.CreateVersion7();
        var capture = _store.Add(_tenantId, Connector, "GET", SecretUrl, 200, null, SecretBody);

        ShouldBeProblem((await controller.Arm(unknownTenant, Connector, new ArmConnectorCaptureRequest(), default)).Result,
            StatusCodes.Status404NotFound, "Not Found", $"No tenant {unknownTenant} with a connector 'carelink'");
        ShouldBeProblem((await controller.Arm(_tenantId, "No-Such-Connector", new ArmConnectorCaptureRequest(), default)).Result,
            StatusCodes.Status404NotFound, "Not Found", "a connector 'no-such-connector'");
        ShouldBeProblem((await controller.List(unknownTenant, Connector, default)).Result,
            StatusCodes.Status404NotFound, "Not Found", unknownTenant.ToString());
        ShouldBeProblem((await controller.Download(_tenantId, Connector, Guid.CreateVersion7(), default)).Result,
            StatusCodes.Status404NotFound, "Not Found", "No capture");
        ShouldBeProblem((await controller.Download(_tenantId, "dexcom", capture.Id, default)).Result,
            StatusCodes.Status404NotFound, "Not Found", $"No capture {capture.Id}");
        ShouldBeProblem(await controller.Clear(unknownTenant, Connector, default),
            StatusCodes.Status404NotFound, "Not Found", unknownTenant.ToString());
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public void Every_action_is_for_platform_admins_only()
    {
        var type = typeof(ConnectorCaptureAdminController);

        type.GetCustomAttributes<AuthorizeAttribute>().Should().ContainSingle(a => a.Roles == "platform_admin");
        type.GetCustomAttributes<AllowAnonymousAttribute>().Should().BeEmpty();
        type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes(inherit: true))
            .Should().NotContain(a => a is AllowAnonymousAttribute || a is AuthorizeAttribute);
    }

    private static void ShouldBeProblem(object? result, int status, string title, string detail)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(status);
        problem.Title.Should().Be(title);
        problem.Detail.Should().Contain(detail);
    }
}
