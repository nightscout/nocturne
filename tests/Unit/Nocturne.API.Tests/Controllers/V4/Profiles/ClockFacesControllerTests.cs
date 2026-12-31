using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Platform;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Platform;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

[Trait("Category", "Unit")]
public class ClockFacesControllerTests
{
    private readonly Mock<IClockFaceService> _clockFaceServiceMock = new();
    private readonly Mock<ISensorGlucoseRepository> _sensorGlucoseRepositoryMock = new();
    private readonly Mock<ICanonicalGlucoseService> _canonicalGlucose = new();
    private readonly Mock<ILogger<ClockFacesController>> _loggerMock = new();
    private readonly Mock<IAlertRepository> _alertRepositoryMock = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 6, 11, 12, 6, 0, TimeSpan.Zero));
    private readonly Mock<ITenantMemberService> _members = new();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _tenant = Guid.NewGuid();

    public ClockFacesControllerTests()
    {
        OwnerHolds(Scope.GlucoseRead);
        _alertRepositoryMock
            .Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<AlertRuleSnapshot>());
    }

    private void OwnerHolds(params string[] permissions)
    {
        var access = new TenantMemberAccess(new HashSet<string>(permissions), false, null);
        _members.Setup(m => m.GetMembershipFactsAsync(_owner, _tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantMembershipFacts(Guid.NewGuid(), access, access, null));
    }

    private ClockFacesController CreateController(AuthContext? auth = null)
    {
        var controller = new ClockFacesController(
            _clockFaceServiceMock.Object,
            _sensorGlucoseRepositoryMock.Object,
            _canonicalGlucose.Object,
            _members.Object,
            SettableTenantAccessor.Resolved(_tenant),
            new GlucoseStatusClassifier(new ConfigurationBuilder().Build(), NullLogger<GlucoseStatusClassifier>.Instance),
            _alertRepositoryMock.Object,
            Mock.Of<ICategoryReadContext>(),
            _time,
            _loggerMock.Object);

        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton(Mock.Of<ICategoryReadContext>()).BuildServiceProvider(),
        };
        httpContext.SetAuthContext(auth ?? new AuthContext { IsAuthenticated = true, AuthType = AuthType.SessionCookie, SubjectId = _owner });
        httpContext.SetGrantedScopes(new HashSet<string> { Scope.SharingManage, Scope.GlucoseRead });
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };
        controller.ProblemDetailsFactory = new EchoingProblemDetailsFactory();

        return controller;
    }

    private static ClockFaceConfig ConfigWith(string glucoseUnits, string timeFormat) => new()
    {
        Settings = new ClockSettings { GlucoseUnits = glucoseUnits, TimeFormat = timeFormat },
    };

    public static TheoryData<string, string, string> InvalidSettings => new()
    {
        { "mmol/L", "24", "settings.glucoseUnits" },
        { "", "24", "settings.glucoseUnits" },
        { "mmol", "24h", "settings.timeFormat" },
        { "mmol", "auto", "settings.timeFormat" },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public async Task Create_RejectsAnInvalidUnitOrTimeFormat(
        string glucoseUnits, string timeFormat, string field)
    {
        var result = await CreateController().Create(new CreateClockFaceRequest
        {
            Name = "Bedside",
            Config = ConfigWith(glucoseUnits, timeFormat),
        });

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(400);
        ((ProblemDetails)problem.Value!).Detail.Should().StartWith(field);
        _clockFaceServiceMock.Verify(
            s => s.CreateAsync(It.IsAny<string>(), It.IsAny<CreateClockFaceRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static ClockFaceConfig WithThreshold(string type, string threshold) => new()
    {
        Rows = [new ClockRow { Elements = [new ClockElement { Type = type, VisibilityThreshold = threshold }] }],
    };

    [Fact]
    public async Task Create_RejectsAnUnknownVisibilityThreshold()
    {
        var result = await CreateController().Create(new CreateClockFaceRequest
        {
            Name = "Bedside",
            Config = WithThreshold("trackers", "critical"),
        });

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(400);
        ((ProblemDetails)problem.Value!).Detail.Should().StartWith("visibilityThreshold");
    }

    [Fact]
    public async Task Update_RejectsAnUnknownVisibilityThreshold()
    {
        var result = await CreateController().Update(Guid.NewGuid(), new UpdateClockFaceRequest
        {
            Config = WithThreshold("trackers", "critical"),
        });

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
    }

    [Fact]
    public async Task Create_SavesAnElementWithAnEmptyVisibilityThreshold()
    {
        _clockFaceServiceMock
            .Setup(s => s.CreateAsync(It.IsAny<string>(), It.IsAny<CreateClockFaceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = Guid.NewGuid() });

        var result = await CreateController().Create(new CreateClockFaceRequest
        {
            Name = "Bedside",
            Config = WithThreshold("sg", ""),
        });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
    }

    [Fact]
    public async Task Create_RejectsAConfigWithNoSettings()
    {
        var result = await CreateController().Create(new CreateClockFaceRequest
        {
            Name = "Bedside",
            Config = new ClockFaceConfig { Settings = null! },
        });

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
    }

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public async Task Update_RejectsAnInvalidUnitOrTimeFormat(
        string glucoseUnits, string timeFormat, string field)
    {
        var result = await CreateController().Update(Guid.NewGuid(), new UpdateClockFaceRequest
        {
            Config = ConfigWith(glucoseUnits, timeFormat),
        });

        var problem = result.Result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(400);
        ((ProblemDetails)problem.Value!).Detail.Should().StartWith(field);
        _clockFaceServiceMock.Verify(
            s => s.UpdateAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<UpdateClockFaceRequest>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Update_AllowsARenameThatCarriesNoConfig()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString() });
        _clockFaceServiceMock
            .Setup(s => s.UpdateAsync(id, It.IsAny<string>(), It.IsAny<UpdateClockFaceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id });

        var result = await CreateController().Update(id, new UpdateClockFaceRequest { Name = "Kitchen" });

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Update_OfAnotherMembersFace_IsNotFound_BeforeItsPartsAreJudged()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = Guid.NewGuid().ToString(), Config = new ClockFaceConfig() });

        // The caller lacks treatments.read: judging the parts first would answer 403 and tell them
        // the face has no IOB yet.
        var result = await CreateController().Update(id, new UpdateClockFaceRequest
        {
            Config = new ClockFaceConfig { Rows = [new ClockRow { Elements = [new ClockElement { Type = "iob" }] }] },
        });

        result.Result.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Create_SavesAFaceThatLeavesUnitsAndTimeFormatAtTheirDefaults()
    {
        _clockFaceServiceMock
            .Setup(s => s.CreateAsync(It.IsAny<string>(), It.IsAny<CreateClockFaceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = Guid.NewGuid() });

        var result = await CreateController().Create(new CreateClockFaceRequest
        {
            Name = "Bedside",
            Config = new ClockFaceConfig(),
        });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
    }

    [Fact]
    public async Task Create_WithoutAConfig_LeavesTheStarterLayoutToTheService()
    {
        _clockFaceServiceMock
            .Setup(s => s.CreateAsync(It.IsAny<string>(), It.IsAny<CreateClockFaceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = Guid.NewGuid() });

        var result = await CreateController().Create(new CreateClockFaceRequest { Name = "Bedside" });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        _clockFaceServiceMock.Verify(
            s => s.CreateAsync(It.IsAny<string>(), It.Is<CreateClockFaceRequest>(r => r.Config == null), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("mg/dl", "12")]
    [InlineData("mmol", "24")]
    public async Task Create_SavesAFaceWithValidUnitsAndTimeFormat(string glucoseUnits, string timeFormat)
    {
        _clockFaceServiceMock
            .Setup(s => s.CreateAsync(It.IsAny<string>(), It.IsAny<CreateClockFaceRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = Guid.NewGuid() });

        var result = await CreateController().Create(new CreateClockFaceRequest
        {
            Name = "Bedside",
            Config = ConfigWith(glucoseUnits, timeFormat),
        });

        result.Result.Should().BeOfType<CreatedAtActionResult>();
    }

    public static TheoryData<string> Writes => new() { "Create", "Update", "Delete" };

    private static IActionResult? Gate(string action, AuthContext? auth, IEnumerable<string> scopes) =>
        ActionGate.Evaluate(typeof(ClockFacesController), action, new HashSet<string>(scopes), auth);

    [Theory]
    [MemberData(nameof(Writes))]
    public void AGuestSession_IsRefused(string action)
    {
        var guest = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.Guest,
            ActingAsSubjectId = Guid.NewGuid(),
        };

        Gate(action, guest, Scope.NormalizeGuest(Scope.AllowedGuestScopes))
            .Should().BeOfType<ScopeForbiddenResult>();
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public void APublicShareViewer_IsRefused(string action)
    {
        Gate(action, auth: null, Scope.PublicShareScopes)
            .Should().BeOfType<UnauthorizedResult>();
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public void AMemberWhoManagesSharing_IsAdmitted(string action)
    {
        var admin = new AuthContext { IsAuthenticated = true, AuthType = AuthType.SessionCookie, SubjectId = Guid.NewGuid() };

        Gate(action, admin, Scope.NormalizeMemberPermissions(RoleSeeds.Permissions[RoleSeeds.Admin]))
            .Should().BeNull();
        Gate(action, admin, Scope.NormalizeMemberPermissions(RoleSeeds.Permissions[RoleSeeds.Owner]))
            .Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public void AMemberWhoCannotManageSharing_IsRefused(string action)
    {
        var caretaker = new AuthContext { IsAuthenticated = true, AuthType = AuthType.SessionCookie, SubjectId = Guid.NewGuid() };

        Gate(action, caretaker, Scope.NormalizeMemberPermissions(RoleSeeds.Permissions[RoleSeeds.Caretaker]))
            .Should().BeOfType<ScopeForbiddenResult>();
    }

    [Fact]
    public async Task ACallerWithNoSubject_SavesNoFace()
    {
        var instanceKey = new AuthContext { IsAuthenticated = true, SubjectId = null };
        var controller = CreateController(instanceKey);
        var id = Guid.NewGuid();

        var created = await controller.Create(new CreateClockFaceRequest { Name = "Bedside" });
        var updated = await controller.Update(id, new UpdateClockFaceRequest { Name = "Kitchen" });
        var deleted = await controller.Delete(id);

        created.Result.Should().BeOfType<UnauthorizedResult>();
        updated.Result.Should().BeOfType<UnauthorizedResult>();
        deleted.Should().BeOfType<UnauthorizedResult>();
        _clockFaceServiceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ACallerWithNoSubject_ReadsNoFacesAndAnEmptyStarter()
    {
        var controller = CreateController(new AuthContext { IsAuthenticated = true, SubjectId = null });

        var list = await controller.List();
        var starter = await controller.GetStarter();

        list.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<IEnumerable<ClockFaceListItem>>().Which.Should().BeEmpty();
        starter.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ClockFaceConfig>().Which.Rows.Should().BeEmpty();
        _clockFaceServiceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetGlucose_ReturnsNotFound_AndNeverReadsGlucose_WhenClockDoesNotExist()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClockFace?)null);

        var result = await CreateController().GetGlucose(id);

        result.Result.ShouldBeFaceNotFound();

        // The clock UUID is the capability: with no valid clock, no glucose is ever read.
        _sensorGlucoseRepositoryMock.Verify(
            r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()),
            Times.Never);
    }

    [Fact]
    public async Task GetGlucose_ReturnsTheLatestReadingWithTheChangeOfItsStream_NotTheDeltaItCarries()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig() });

        var newest = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Timestamp = new DateTime(2026, 6, 11, 12, 5, 0, DateTimeKind.Utc),
            Mgdl = 120,
            Direction = GlucoseDirection.Flat,
            Delta = 40,
            DataSource = "dexcom",
        };
        var previous = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Timestamp = new DateTime(2026, 6, 11, 12, 0, 0, DateTimeKind.Utc),
            Mgdl = 117,
            Direction = GlucoseDirection.FortyFiveUp,
            DataSource = "dexcom",
        };

        _sensorGlucoseRepositoryMock
            .Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(new[] { newest });
        _canonicalGlucose
            .Setup(c => c.GetStreamSeriesAsync(newest, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([(previous, null), (newest, null)]);

        var result = await CreateController().GetGlucose(id);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var dtos = ok.Value.Should().BeAssignableTo<ClockGlucoseDto[]>().Subject;

        dtos.Should().ContainSingle();
        dtos[0].Mills.Should().Be(newest.Mills);
        dtos[0].ServerMills.Should().Be(_time.GetUtcNow().ToUnixTimeMilliseconds());
        dtos[0].Mgdl.Should().Be(120);
        dtos[0].Direction.Should().Be("Flat");
        dtos[0].Delta.Should().Be(3);
        dtos[0].OutsideSensorRange.Should().BeNull();
        dtos[0].DataSource.Should().Be("dexcom");
    }

    [Fact]
    public async Task GetGlucose_SaysThatTheReadingWasPastTheSensorsRange()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig() });
        _sensorGlucoseRepositoryMock
            .Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(
            [
                new SensorGlucose
                {
                    Id = Guid.NewGuid(), Timestamp = new DateTime(2026, 6, 11, 12, 5, 0, DateTimeKind.Utc), Mgdl = 401,
                    OutsideSensorRange = SensorRangeSide.Above,
                },
            ]);

        var result = await CreateController().GetGlucose(id);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<ClockGlucoseDto[]>()
            .Which.Single().OutsideSensorRange.Should().Be(SensorRangeSide.Above);
    }

    [Fact]
    public async Task GetGlucose_ServesNoReadingWhenTheNewestHasNoValue()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig() });
        _sensorGlucoseRepositoryMock
            .Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(
            [
                new SensorGlucose
                {
                    Id = Guid.NewGuid(), Timestamp = _time.GetUtcNow().UtcDateTime.AddMinutes(-1), Mgdl = 0,
                },
            ]);

        var result = await CreateController().GetGlucose(id);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<ClockGlucoseDto[]>().Which.Should().BeEmpty();
    }

    [Fact]
    public async Task GetGlucose_RequestsOnlyTheLatestCanonicalReading()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig() });
        _sensorGlucoseRepositoryMock
            .Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());

        await CreateController().GetGlucose(id);

        _sensorGlucoseRepositoryMock.Verify(
            r => r.GetTrustedAsync(
                null, It.IsAny<DateTime?>(), 1, 0, true, It.IsAny<CancellationToken>(), null, GlucoseStreams.Canonical),
            Times.Once);
    }

    [Fact]
    public async Task GetGlucose_ReadsOnlyReadingsDatedNoLaterThanTheClockSkewBound()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var current = new SensorGlucose { Timestamp = now.AddMinutes(4), Mgdl = 110 };
        var ahead = new SensorGlucose { Timestamp = now.AddHours(3), Mgdl = 300 };
        var earlier = new SensorGlucose { Timestamp = now.AddMinutes(-5), Mgdl = 100 };
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig() });
        _sensorGlucoseRepositoryMock
            .Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? _, DateTime? to, int limit, int _, bool _, CancellationToken _, string? _, GlucoseStreams _) =>
                new[] { ahead, current, earlier }.Where(r => r.Timestamp <= to).Take(limit).ToArray());

        var result = await CreateController().GetGlucose(id);

        var dtos = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<ClockGlucoseDto[]>().Subject;
        dtos.Select(d => d.Mgdl).Should().Equal(110);
    }

    private Guid AFaceShowing(params double[] newestFirstMgdl) => AFaceShowing(new ClockFaceConfig(), newestFirstMgdl);

    private static ClockFaceConfig ShowingAlerts() => new() { Settings = new ClockSettings { ShowAlerts = true } };

    private Guid AFaceShowing(ClockFaceConfig config, params double[] newestFirstMgdl)
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = config });
        var newestAt = _time.GetUtcNow().UtcDateTime.AddMinutes(-1);
        _sensorGlucoseRepositoryMock
            .Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(newestFirstMgdl
                .Select((mgdl, i) => new SensorGlucose { Timestamp = newestAt.AddMinutes(-5 * i), Mgdl = mgdl })
                .ToArray());
        return id;
    }

    private void TenantAlertsAbove(int mgdl, string @operator = ">") =>
        _alertRepositoryMock
            .Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new AlertRuleSnapshot(
                    Guid.NewGuid(), _tenant, "High", AlertConditionType.Threshold,
                    $$"""{"schema_version":2,"operator":"{{@operator}}","value":{{mgdl}}}""",
                    AlertRuleSeverity.Warning, "{}", 0, false, null),
            ]);

    private async Task<ClockGlucoseDto[]> ReadGlucoseAsync(Guid id) =>
        (await CreateController().GetGlucose(id)).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<ClockGlucoseDto[]>().Subject;

    [Theory]
    [InlineData(40, GlucoseStatus.UrgentLow)]
    [InlineData(70, GlucoseStatus.Low)]
    [InlineData(120, GlucoseStatus.InRange)]
    [InlineData(200, GlucoseStatus.High)]
    [InlineData(300, GlucoseStatus.UrgentHigh)]
    public async Task GetGlucose_GivesTheNewestReadingItsRange(double mgdl, GlucoseStatus expected)
    {
        var dtos = await ReadGlucoseAsync(AFaceShowing(mgdl, 120));

        dtos[0].Status.Should().Be(expected);
    }

    [Theory]
    [InlineData(">=", GlucoseStatus.High)]
    [InlineData(">", GlucoseStatus.InRange)]
    public async Task GetGlucose_AReadingExactlyOnTheLimitOfARule_FollowsTheRule(string @operator, GlucoseStatus expected)
    {
        OwnerHolds(Scope.GlucoseRead, Scope.AlertsRead);
        TenantAlertsAbove(140, @operator);

        var dtos = await ReadGlucoseAsync(AFaceShowing(ShowingAlerts(), 140));

        dtos[0].Status.Should().Be(expected);
    }

    [Fact]
    public async Task GetGlucose_WhenTheOwnerMayNotGiveAlertsRead_ClassifiesAgainstTheDefaults_AndNeverReadsTheRules()
    {
        TenantAlertsAbove(140);

        var dtos = await ReadGlucoseAsync(AFaceShowing(ShowingAlerts(), 170));

        dtos[0].Status.Should().Be(GlucoseStatus.InRange,
            "a link without alerts.read must not let anyone probe where the owner's thresholds sit");
        _alertRepositoryMock.Verify(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetGlucose_WhenTheFaceReadsNoAlerts_ClassifiesAgainstTheDefaults_ThoughItsOwnerMayGiveAlertsRead()
    {
        OwnerHolds(Scope.GlucoseRead, Scope.AlertsRead);
        TenantAlertsAbove(140);

        var dtos = await ReadGlucoseAsync(AFaceShowing(170));

        dtos[0].Status.Should().Be(GlucoseStatus.InRange,
            "a face saved without alerts.read reads only what it shows, and its range must not reveal the thresholds");
        _alertRepositoryMock.Verify(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    public static TheoryData<string, ClockFaceConfig> FacesThatReadAlerts => new()
    {
        { "shows the alerts that fire", ShowingAlerts() },
        {
            "shows trackers",
            new ClockFaceConfig { Rows = [new ClockRow { Elements = [new ClockElement { Type = "trackers" }] }] }
        },
    };

    [Theory]
    [MemberData(nameof(FacesThatReadAlerts))]
    public async Task GetGlucose_WhenTheFaceReadsAlertsItsOwnerMayGive_ClassifiesAgainstTheTenantsThresholds(
        string _, ClockFaceConfig config)
    {
        OwnerHolds(Scope.GlucoseRead, Scope.AlertsRead);
        TenantAlertsAbove(140);

        var dtos = await ReadGlucoseAsync(AFaceShowing(config, 170));

        dtos[0].Status.Should().Be(GlucoseStatus.High);
    }

    [Fact]
    public async Task GetGlucose_WhenTheReadIsCancelled_Throws_RatherThanServingTheReadingWithoutARange()
    {
        OwnerHolds(Scope.GlucoseRead, Scope.AlertsRead);
        _alertRepositoryMock
            .Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var id = AFaceShowing(ShowingAlerts(), 170);

        var read = () => CreateController().GetGlucose(id);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetGlucose_WhenTheRulesCannotBeRead_ServesTheReadingWithoutARange()
    {
        OwnerHolds(Scope.GlucoseRead, Scope.AlertsRead);
        _alertRepositoryMock
            .Setup(r => r.GetEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("refused"));

        var dtos = await ReadGlucoseAsync(AFaceShowing(ShowingAlerts(), 170));

        dtos.Should().ContainSingle();
        dtos[0].Mgdl.Should().Be(170);
        dtos[0].Status.Should().BeNull();
    }

    public static TheoryData<string, string[]> OwnersWhoMayNotGiveGlucose => new()
    {
        { "an owner whose glucose access is gone", [Scope.TreatmentsRead] },
        { "an owner who left", [] },
    };

    [Theory]
    [MemberData(nameof(OwnersWhoMayNotGiveGlucose))]
    public async Task GetGlucose_ReadsNothing_WhenTheOwnerMayNotGiveGlucose(string _, string[] ownerPermissions)
    {
        var id = Guid.NewGuid();
        var owner = ownerPermissions.Length == 0 ? Guid.NewGuid() : _owner;
        OwnerHolds(ownerPermissions);
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = owner.ToString(), Config = new ClockFaceConfig() });

        var result = await CreateController().GetGlucose(id);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<ClockGlucoseDto[]>().Which.Should().BeEmpty();
        _sensorGlucoseRepositoryMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetGlucose_ReadsNothing_WhenTheOwnerReadsGlucoseOnlyThroughATeam()
    {
        var id = Guid.NewGuid();
        var sum = new TenantMemberAccess(new HashSet<string> { Scope.GlucoseRead }, false, null);
        _members.Setup(m => m.GetMembershipFactsAsync(_owner, _tenant, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TenantMembershipFacts(Guid.NewGuid(), sum, null, null));
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig() });

        var result = await CreateController().GetGlucose(id);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<ClockGlucoseDto[]>().Which.Should().BeEmpty();
        _sensorGlucoseRepositoryMock.VerifyNoOtherCalls();
    }

    private Guid AFaceWithNoReadings()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig() });
        _sensorGlucoseRepositoryMock
            .Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(Array.Empty<SensorGlucose>());
        return id;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetGlucose_RecordsAHeartbeatWithThePagesScreenAndVisibility(bool visible)
    {
        var id = AFaceWithNoReadings();

        var screen = Guid.NewGuid();

        var controller = CreateController();
        controller.Request.Headers[ClockFacesController.ScreenHeader] = screen.ToString();

        var result = await controller.GetGlucose(id, visible);

        result.Result.Should().BeOfType<OkObjectResult>();
        _clockFaceServiceMock.Verify(s => s.RecordHeartbeatAsync(It.Is<ClockFace>(f => f.Id == id), screen, visible, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetGlucose_ServesAndRecordsAPageWhoseScreenIdDoesNotParse()
    {
        var id = AFaceWithNoReadings();
        var controller = CreateController();
        controller.Request.Headers[ClockFacesController.ScreenHeader] = "not an id";

        var result = await controller.GetGlucose(id, visible: true);

        result.Result.Should().BeOfType<OkObjectResult>();
        _clockFaceServiceMock.Verify(s => s.RecordHeartbeatAsync(It.Is<ClockFace>(f => f.Id == id), null, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetGlucose_RecordsNoHeartbeat_WhenTheCallerSendsNoVisibility()
    {
        var id = AFaceWithNoReadings();

        await CreateController().GetGlucose(id);

        _clockFaceServiceMock.Verify(
            s => s.RecordHeartbeatAsync(It.IsAny<ClockFace>(), It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetById_AnswersTheCodedNotFound_ForAClockThatDoesNotExist()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClockFace?)null);

        (await CreateController().GetById(id)).Result.ShouldBeFaceNotFound();
    }

    [Fact]
    public async Task GetGlucose_RecordsNoHeartbeat_ForAClockThatDoesNotExist()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClockFace?)null);

        var result = await CreateController().GetGlucose(id, visible: true);

        result.Result.ShouldBeFaceNotFound();
        _clockFaceServiceMock.Verify(
            s => s.RecordHeartbeatAsync(It.IsAny<ClockFace>(), It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetGlucose_RecordsAHeartbeat_WhenTheOwnerMayNotGiveGlucose()
    {
        var id = Guid.NewGuid();
        OwnerHolds(Scope.TreatmentsRead);
        _clockFaceServiceMock
            .Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig() });

        var result = await CreateController().GetGlucose(id, visible: true);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<ClockGlucoseDto[]>().Which.Should().BeEmpty();
        _clockFaceServiceMock.Verify(s => s.RecordHeartbeatAsync(It.Is<ClockFace>(f => f.Id == id), null, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    public static TheoryData<Exception> HeartbeatFailures => new()
    {
        new NpgsqlException("refused"),
    };

    [Theory]
    [MemberData(nameof(HeartbeatFailures))]
    public async Task GetGlucose_ServesTheReadings_WhenTheHeartbeatFails(Exception failure)
    {
        var id = AFaceWithNoReadings();
        var heartbeats = new ClockFaceService(
            new ClockFaceServiceTests.FailingContexts(failure),
            Mock.Of<ISubjectRepository>(), TimeProvider.System, Mock.Of<ILogger<ClockFaceService>>());
        _clockFaceServiceMock
            .Setup(s => s.RecordHeartbeatAsync(It.IsAny<ClockFace>(), It.IsAny<Guid?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((ClockFace face, Guid? screen, bool visible, CancellationToken ct) => heartbeats.RecordHeartbeatAsync(face, screen, visible, ct));

        var result = await CreateController().GetGlucose(id, visible: true);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<ClockGlucoseDto[]>().Which.Should().BeEmpty();
    }

    [Theory]
    [InlineData(AuthType.PlatformAccess, null, true)]
    [InlineData(AuthType.OAuthAccessToken, "an-app", true)]
    [InlineData(AuthType.OAuthAccessToken, null, false)]
    [InlineData(AuthType.DirectGrant, null, false)]
    public async Task List_AnswersAVisitAndAnApprovedApp_AndNoTokenWithoutAnApp(AuthType authType, string? clientId, bool listed)
    {
        _clockFaceServiceMock
            .Setup(s => s.GetByUserAsync(_owner.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var caller = new AuthContext { IsAuthenticated = true, AuthType = authType, ClientId = clientId, SubjectId = _owner };

        var result = await CreateController(caller).List();

        result.Result.Should().BeOfType(listed ? typeof(OkObjectResult) : typeof(ForbidResult));
    }

    [Fact]
    public async Task List_ReturnsEachFacesScreenStatus()
    {
        var seenAt = new DateTime(2026, 11, 22, 9, 0, 0, DateTimeKind.Utc);
        var face = new ClockFaceListItem
        {
            Id = Guid.NewGuid(),
            Name = "Bedside",
            Screen = new ClockScreenStatus { State = ClockScreenState.Away, LastSeenAt = seenAt },
        };
        _clockFaceServiceMock
            .Setup(s => s.GetByUserAsync(_owner.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([face]);

        var result = await CreateController().List();

        var listed = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<ClockFaceListItem[]>().Which.Should().ContainSingle().Subject;
        listed.Screen.State.Should().Be(ClockScreenState.Away);
        listed.Screen.LastSeenAt.Should().Be(seenAt);
    }

    [Fact]
    public async Task GetGlucose_WhileThePrimaryCgmSends_ServesItsReading_NotTheNewest()
    {
        var id = Guid.NewGuid();
        _clockFaceServiceMock.Setup(s => s.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClockFace { Id = id, UserId = _owner.ToString(), Config = new ClockFaceConfig() });
        _canonicalGlucose.Setup(c => c.GetPrimaryAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorGlucose { Id = Guid.NewGuid(), Mgdl = 66, Timestamp = new DateTime(2026, 6, 11, 12, 0, 0, DateTimeKind.Utc) });

        var result = await CreateController().GetGlucose(id);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<ClockGlucoseDto[]>()
            .Which.Should().ContainSingle().Which.Mgdl.Should().Be(66);
        _sensorGlucoseRepositoryMock.VerifyNoOtherCalls();
    }
}
