using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.Services.Alerts;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Services;
using Xunit;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

/// <summary>
/// A clock face hands its alerts to anyone holding its link, so only a member who may read alerts
/// can turn them on, and the face stops serving them once its owner may not.
/// </summary>
[Trait("Category", "Unit")]
public class ClockFaceAlertsGateTests
{
    private readonly Mock<IClockFaceService> _faces = new();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _tenant = Guid.NewGuid();

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Create_RefusesAlertsToACallerWhoCannotReadThem(bool showAlerts, bool allowMarkSeen)
    {
        var result = await Faces(Scope.GlucoseRead, Scope.ReportsRead).Create(new CreateClockFaceRequest
        {
            Name = "Kitchen",
            Config = WithAlerts(showAlerts, allowMarkSeen),
        });

        result.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        _faces.Verify(f => f.CreateAsync(It.IsAny<string>(), It.IsAny<CreateClockFaceRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("iob", Scope.TreatmentsRead)]
    [InlineData("trackers", Scope.AlertsRead)]
    public async Task Create_RefusesAnElementTheCallerCannotRead(string type, string scope)
    {
        var result = await Faces(Scope.GlucoseRead).Create(new CreateClockFaceRequest
        {
            Name = "Kitchen",
            Config = new ClockFaceConfig { Rows = [new ClockRow { Elements = [new ClockElement { Type = type }] }] },
        });

        result.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.Scopes.Should().Equal(scope);
    }

    [Fact]
    public async Task Create_RefusesAPartTheCallerReadsOnlyThroughATeam()
    {
        var controller = Faces(Scope.GlucoseRead, Scope.TreatmentsRead);
        // A team reason lets the caller read treatments, but a face gives them to anyone with its link.
        controller.HttpContext.SetGrantCeiling(new GrantCeiling(new HashSet<string> { Scope.GlucoseRead }, null, false));

        var result = await controller.Create(new CreateClockFaceRequest
        {
            Name = "Kitchen",
            Config = new ClockFaceConfig { Rows = [new ClockRow { Elements = [new ClockElement { Type = "iob" }] }] },
        });

        result.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.Scopes.Should().Equal(Scope.TreatmentsRead);
    }

    [Fact]
    public async Task Create_AdmitsAlertsFromACallerWhoReadsThem()
    {
        _faces.Setup(f => f.CreateAsync(It.IsAny<string>(), It.IsAny<CreateClockFaceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = Guid.NewGuid() });

        var result = await Faces(Scope.GlucoseRead, Scope.AlertsRead).Create(new CreateClockFaceRequest
        {
            Name = "Kitchen",
            Config = WithAlerts(true, true),
        });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
    }

    [Fact]
    public async Task Update_KeepsAlertsTheFaceAlreadyShowedForAnOwnerWhoLostThem()
    {
        var id = Guid.NewGuid();
        _faces.Setup(f => f.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = WithAlerts(true, false) });
        _faces.Setup(f => f.UpdateAsync(id, It.IsAny<string>(), It.IsAny<UpdateClockFaceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id });

        var kept = await Faces(Scope.GlucoseRead).Update(id, new UpdateClockFaceRequest { Config = WithAlerts(true, false) });
        var widened = await Faces(Scope.GlucoseRead).Update(id, new UpdateClockFaceRequest { Config = WithAlerts(true, true) });

        kept.Result.Should().BeOfType<OkObjectResult>();
        widened.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    public static TheoryData<string, ClockSettings> AlertSettingsTurnedOff => new()
    {
        { "all of them", new ClockSettings() },
        { "showing alerts, with what acts on them", new ClockSettings { ShowAlerts = false } },
        { "marking seen", new ClockSettings { ShowAlerts = true, AllowAcknowledge = true, AllowSnooze = true } },
        { "acknowledging", new ClockSettings { ShowAlerts = true, AllowMarkSeen = true, AllowSnooze = true } },
        { "snoozing", new ClockSettings { ShowAlerts = true, AllowMarkSeen = true, AllowAcknowledge = true } },
    };

    [Theory]
    [MemberData(nameof(AlertSettingsTurnedOff))]
    public async Task Update_LetsAMemberWhoCannotReadAlertsTurnOneOff_ButNotBackOn(string turnedOff, ClockSettings off)
    {
        var id = Guid.NewGuid();
        var allOn = new ClockSettings { ShowAlerts = true, AllowMarkSeen = true, AllowAcknowledge = true, AllowSnooze = true };
        _faces.Setup(f => f.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig { Settings = allOn } });
        _faces.Setup(f => f.UpdateAsync(id, It.IsAny<string>(), It.IsAny<UpdateClockFaceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id });

        var result = await Faces(Scope.GlucoseRead).Update(id, new UpdateClockFaceRequest { Config = new ClockFaceConfig { Settings = off } });

        result.Result.Should().BeOfType<OkObjectResult>(turnedOff);

        _faces.Setup(f => f.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig { Settings = off } });

        var backOn = await Faces(Scope.GlucoseRead).Update(id, new UpdateClockFaceRequest { Config = new ClockFaceConfig { Settings = allOn } });

        backOn.Result.Should().BeOfType<ScopeForbiddenResult>(turnedOff)
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task AFaceWhoseOwnerCannotReadAlerts_ServesNoneAndRecordsNothing()
    {
        var id = Guid.NewGuid();
        _faces.Setup(f => f.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = WithAlerts(true, true) });
        var contexts = new Mock<INocturneDbContextFactory>(MockBehavior.Strict);
        var controller = Alerts(contexts.Object, ownerPermissions: [Scope.GlucoseRead]);

        var alerts = await controller.GetClockAlerts(id);
        var seen = await controller.MarkClockAlertSeen(id, Guid.NewGuid());

        alerts.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeEquivalentTo(Array.Empty<ClockAlertDto>());
        seen.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task AFaceThatDoesNotExist_AnswersTheCodedNotFound()
    {
        var controller = Alerts(new Mock<INocturneDbContextFactory>(MockBehavior.Strict).Object, [Scope.AlertsRead]);

        (await controller.GetClockAlerts(Guid.NewGuid())).Result.ShouldBeFaceNotFound();
    }

    [Fact]
    public async Task ASnoozedAlarm_SoundsAgainOnceTheSnoozeLapsesOnTheApisClock()
    {
        var alarms = new AlarmTestTenant();
        await alarms.SeedAsync(AlertRuleSeverity.Warning, snoozedUntil: AlarmTestTenant.Now.AddMinutes(5), snoozeCount: 1);
        var id = Guid.NewGuid();
        _faces.Setup(f => f.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = WithAlerts(true, false) });
        var controller = Alerts(
            alarms.Contexts.AsNocturneFactory(), [Scope.GlucoseRead, Scope.AlertsRead],
            time: alarms.Time, tenantId: AlarmTestTenant.Tenant);

        var snoozed = Only(await controller.GetClockAlerts(id));
        alarms.Time.Advance(TimeSpan.FromMinutes(6));
        var lapsed = Only(await controller.GetClockAlerts(id));

        snoozed.Sounding.Should().BeFalse();
        snoozed.Sound.Should().BeNull();
        snoozed.SnoozedUntil.Should().Be(AlarmTestTenant.Now.AddMinutes(5));
        lapsed.Sounding.Should().BeTrue();
        lapsed.Sound.Should().Be(ClockAlarmSound.Alarm);
        lapsed.SnoozedUntil.Should().BeNull();
    }

    private static ClockAlertDto Only(ActionResult<ClockAlertDto[]> result) =>
        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ClockAlertDto[]>()
            .Which.Should().ContainSingle().Subject;

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Create_RefusesAcknowledgeOrSnoozeToACallerWhoOnlyReadsAlerts(bool acknowledge, bool snooze)
    {
        var result = await Faces(Scope.GlucoseRead, Scope.AlertsRead).Create(new CreateClockFaceRequest
        {
            Name = "Kitchen",
            Config = WithActions(acknowledge, snooze),
        });

        result.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.Scopes.Should().Equal(Scope.AlertsReadWrite);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Create_RefusesAcknowledgeOrSnoozeToACallerWhoChangesAlertsOnlyThroughATeam(bool acknowledge, bool snooze)
    {
        var controller = Faces(Scope.GlucoseRead, Scope.AlertsReadWrite);
        controller.HttpContext.SetGrantCeiling(
            new GrantCeiling(new HashSet<string> { Scope.GlucoseRead, Scope.AlertsRead }, null, false));

        var result = await controller.Create(new CreateClockFaceRequest
        {
            Name = "Kitchen",
            Config = WithActions(acknowledge, snooze),
        });

        result.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.Scopes.Should().Equal(Scope.AlertsReadWrite);
    }

    [Fact]
    public async Task Update_AdmitsAcknowledgeAndSnoozeFromAnOwnerWhoChangesAlertsDirectly()
    {
        var id = Guid.NewGuid();
        _faces.Setup(f => f.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = WithAlerts(true, false) });
        _faces.Setup(f => f.UpdateAsync(id, It.IsAny<string>(), It.IsAny<UpdateClockFaceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id });

        var result = await Faces(Scope.GlucoseRead, Scope.AlertsReadWrite)
            .Update(id, new UpdateClockFaceRequest { Config = WithActions(true, true) });

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    public static TheoryData<string, bool, bool, string[]?, bool> FacesThatOfferNoAction => new()
    {
        { "opt-ins off", false, false, [Scope.GlucoseRead, Scope.AlertsReadWrite], true },
        { "owner lost alerts.readwrite", true, true, [Scope.GlucoseRead, Scope.AlertsRead], true },
        { "owner inactive or departed", true, true, null, true },
        { "owner changes alerts only through a team", true, true, [Scope.GlucoseRead, Scope.AlertsReadWrite], false },
    };

    [Theory]
    [MemberData(nameof(FacesThatOfferNoAction))]
    public async Task AFaceThatDoesNotOfferAnAction_RefusesItWithoutReadingOrWriting(
        string because, bool acknowledge, bool snooze, string[]? ownerPermissions, bool direct)
    {
        var id = Guid.NewGuid();
        _faces.Setup(f => f.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = WithActions(acknowledge, snooze) });
        var contexts = new Mock<INocturneDbContextFactory>(MockBehavior.Strict);
        var controller = Alerts(contexts.Object, ownerPermissions, direct);

        var acknowledged = await controller.AcknowledgeClockAlert(id, Guid.NewGuid());
        var snoozed = await controller.SnoozeClockAlert(id, Guid.NewGuid(), new ClockSnoozeRequest());

        acknowledged.Should().BeOfType<NotFoundResult>(because);
        snoozed.Should().BeOfType<NotFoundResult>(because);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(60)]
    public async Task ASnoozeLongerThanAClockMayMake_IsRefused(int minutes)
    {
        var id = Guid.NewGuid();
        _faces.Setup(f => f.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = WithActions(false, true) });
        var controller = Alerts(
            new Mock<INocturneDbContextFactory>(MockBehavior.Strict).Object, [Scope.GlucoseRead, Scope.AlertsReadWrite]);

        var result = await controller.SnoozeClockAlert(id, Guid.NewGuid(), new ClockSnoozeRequest { Minutes = minutes });

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private static ClockFaceConfig WithActions(bool acknowledge, bool snooze) => new()
    {
        Settings = new ClockSettings { ShowAlerts = true, AllowAcknowledge = acknowledge, AllowSnooze = snooze },
    };

    private static ClockFaceConfig WithAlerts(bool showAlerts, bool allowMarkSeen) => new()
    {
        Settings = new ClockSettings { ShowAlerts = showAlerts, AllowMarkSeen = allowMarkSeen },
    };

    private ClockFacesController Faces(params string[] scopes)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.SetAuthContext(new AuthContext { IsAuthenticated = true, SubjectId = _owner });
        httpContext.SetGrantedScopes(new HashSet<string>(scopes));
        return new ClockFacesController(
            _faces.Object, Mock.Of<ISensorGlucoseRepository>(), Mock.Of<ICanonicalGlucoseService>(), Mock.Of<ITenantMemberService>(),
            SettableTenantAccessor.Resolved(_tenant), Mock.Of<IGlucoseStatusClassifier>(),
            Mock.Of<IAlertRepository>(), Mock.Of<ICategoryReadContext>(), TimeProvider.System,
            Mock.Of<ILogger<ClockFacesController>>())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }

    private ClockFaceAlertsController Alerts(
        INocturneDbContextFactory contexts, string[]? ownerPermissions, bool direct = true,
        TimeProvider? time = null, Guid? tenantId = null)
    {
        var members = new Mock<ITenantMemberService>();
        var access = ownerPermissions is null ? null : new TenantMemberAccess(new HashSet<string>(ownerPermissions), false, null);
        members.Setup(m => m.GetMembershipFactsAsync(_owner, tenantId ?? _tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(access is null ? null : new TenantMembershipFacts(Guid.NewGuid(), access, direct ? access : null, null));
        var tenant = SettableTenantAccessor.Resolved(tenantId ?? _tenant);
        var actions = new ClockAlertActions(
            contexts,
            Mock.Of<IAlertAcknowledgementService>(MockBehavior.Strict),
            Mock.Of<IAlertSnoozeService>(MockBehavior.Strict),
            Nocturne.API.Tests.Services.Alerts.Lifecycles.Engine(),
            tenant,
            TimeProvider.System,
            Mock.Of<ILogger<ClockAlertActions>>());

        return new ClockFaceAlertsController(
            _faces.Object, contexts, new AlertReceiptService(contexts, new OAuthGrantRepository(contexts), TimeProvider.System),
            actions, members.Object, tenant, time ?? TimeProvider.System)
        {
            ControllerContext = new ControllerContext
            {
                // An owner who is gone reads as clamped, which the request's services carry.
                HttpContext = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() },
            },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }
}
