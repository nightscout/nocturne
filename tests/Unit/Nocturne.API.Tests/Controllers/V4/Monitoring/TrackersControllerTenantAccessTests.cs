using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Infrastructure.Data;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Abstractions;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// Pins that trackers are the tenant's: every member reads every tracker whoever created it,
/// provided they hold <c>alerts.read</c>; any member holding the write
/// scope changes any of them; and a viewer without an account (a guest link, a public share, no
/// credential) reads none even when it holds <c>alerts.read</c>.
/// </summary>
[Trait("Category", "Unit")]
public class TrackersControllerTenantAccessTests
{
    private const string CreatorId = "11111111-1111-1111-1111-111111111111";
    private const string MemberId = "22222222-2222-2222-2222-222222222222";

    public enum Viewer { Guest, Share, NoCredential }

    private readonly Mock<ITrackerRepository> _repository = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly Mock<IAlertRepository> _alerts = new();
    private readonly Mock<ITrackerAlertRuleSyncService> _ruleSync = new();
    private readonly Mock<IPatientDeviceRepository> _patientDevices = new();

    public TrackersControllerTenantAccessTests()
    {
        _ruleSync
            .Setup(s => s.DeleteRulesAsync(It.IsAny<DbUnitOfWork>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TrackerRuleChanges(Guid.NewGuid(), [], 0));
        _ruleSync
            .Setup(s => s.SyncRulesAsync(It.IsAny<DbUnitOfWork>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TrackerRuleChanges(Guid.NewGuid(), [], 0));
        _alerts.Setup(a => a.GetRulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _alerts
            .Setup(a => a.GetOpenExcursionIdsAsync(
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _repository
            .Setup(r => r.ExecuteUnderDefinitionLockAsync(
                It.IsAny<Guid>(), It.IsAny<Func<ITrackerRepository, CancellationToken, Task<TrackerSuccessionResult>>>(),
                It.IsAny<Func<TrackerSuccessionResult, bool>>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Func<ITrackerRepository, CancellationToken, Task<TrackerSuccessionResult>> work,
                Func<TrackerSuccessionResult, bool> _, CancellationToken ct) => work(_repository.Object, ct));
    }

    private TrackersController Controller(HttpContext httpContext)
    {
        var controller = new TrackersController(new TrackerService(
            _repository.Object,
            new UnlockedTrackers(_repository.Object),
            _broadcast.Object,
            _ruleSync.Object,
            _alerts.Object,
            new SettableTenantAccessor(),
            Mock.Of<IAlertAcknowledgementService>(),
            new TrackerDeviceEventWriter(
                Mock.Of<IDeviceEventRepository>(),
                Mock.Of<IPatientDeviceStamper>(),
                NullLogger<TrackerDeviceEventWriter>.Instance),
            TimeProvider.System,
            NullLogger<TrackerService>.Instance), timeProvider: TimeProvider.System);
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
        return controller;
    }

    private TrackersController AsMember(
        string subjectId = MemberId, string scope = Scope.AlertsRead, params string[] alsoHolding)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = new HashSet<string>([scope, .. alsoHolding]);
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = Guid.Parse(subjectId),
        };
        return Controller(httpContext);
    }

    /// <summary>
    /// Every viewer holds <c>alerts.read</c>, so what refuses it is the account check, not the scope.
    /// </summary>
    private TrackersController As(Viewer viewer)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = new HashSet<string> { Scope.AlertsRead };
        switch (viewer)
        {
            case Viewer.Guest:
                httpContext.Items["AuthContext"] = new AuthContext
                {
                    IsAuthenticated = true,
                    AuthType = AuthType.Guest,
                    ActingAsSubjectId = Guid.Parse(CreatorId),
                };
                break;
            case Viewer.Share:
                httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = false };
                httpContext.SetShareAccess();
                break;
        }

        return Controller(httpContext);
    }

    private TrackerDefinition Definition(string createdBy = CreatorId)
    {
        var definition = TrackerDefinition.Restore(Guid.NewGuid(), "Sensor", createdBy: createdBy, lifespanHours: 240);
        _repository
            .Setup(r => r.GetDefinitionByIdAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(definition);
        return definition;
    }

    private TrackerInstance Instance(TrackerDefinition definition)
    {
        var instance = new TrackerInstance
        {
            Id = Guid.NewGuid(),
            CreatedBy = CreatorId,
            Definition = definition,
            StartedAt = DateTime.UtcNow.AddDays(-1),
        };
        _repository
            .Setup(r => r.GetInstanceByIdAsync(instance.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        return instance;
    }

    private TrackerPreset Preset(TrackerDefinition definition)
    {
        var preset = new TrackerPreset
        {
            Id = Guid.NewGuid(),
            CreatedBy = CreatorId,
            Name = "Preset",
            DefinitionId = definition.Id,
            Definition = definition,
        };
        _repository
            .Setup(r => r.GetPresetByIdAsync(preset.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(preset);
        return preset;
    }

    // ── Reads ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetDefinitions_MemberSeesEveryTracker_WhoeverCreatedIt()
    {
        var definitions = new List<TrackerDefinition>
        {
            Definition(createdBy: CreatorId),
            Definition(createdBy: MemberId),
            Definition(createdBy: "33333333-3333-3333-3333-333333333333"),
        };
        _repository.Setup(r => r.GetAllDefinitionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(definitions);

        var result = await AsMember().GetDefinitions();

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerDefinitionDto[]>()
            .Which.Select(d => (d.Id, d.LowReservoirAlertIsOff)).Should()
            .BeEquivalentTo(definitions.Select(d => (d.Id, (bool?)false)));
    }

    [Fact]
    public async Task GetTemplates_MemberReadsTheTemplatesOfTheTenantsDevices()
    {
        _patientDevices
            .Setup(d => d.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PatientDevice { CatalogId = "omnipod-5", Rank = 0 }]);

        var result = await AsMember(alsoHolding: Scope.DevicesRead).GetTemplates(_patientDevices.Object);

        var templates = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerTemplateDto[]>().Subject;
        templates.Select(t => t.Id).Should().Contain(TrackerTemplates.Pod).And.NotContain(TrackerTemplates.Site);
        templates.Single(t => t.Id == TrackerTemplates.Pod).Definition.Name.Should().Be("Omnipod 5 pod");
    }

    [Fact]
    public async Task GetTemplates_WithoutDevicesRead_NamesNoDevice()
    {
        _patientDevices
            .Setup(d => d.GetCurrentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PatientDevice { CatalogId = "omnipod-5", Rank = 0 }]);

        var result = await AsMember().GetTemplates(_patientDevices.Object);

        var templates = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerTemplateDto[]>().Subject;
        templates.Select(t => t.Id).Should().Contain(TrackerTemplates.Site);
        templates.Should().OnlyContain(t => t.Definition.DeviceComponent == null);
        _patientDevices.Verify(d => d.GetCurrentAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetDefinitions_ByCategory_ReadsTheTenantsDefinitionsInIt()
    {
        var definition = Definition();
        _repository
            .Setup(r => r.GetDefinitionsByCategoryAsync(TrackerCategory.Sensor, It.IsAny<CancellationToken>()))
            .ReturnsAsync([definition]);

        var result = await AsMember().GetDefinitions(TrackerCategory.Sensor);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerDefinitionDto[]>().Which.Should().ContainSingle();
    }

    [Fact]
    public async Task GetDefinition_MemberReadsATrackerTheyDidNotCreate()
    {
        var definition = Definition();

        var result = await AsMember().GetDefinition(definition.Id);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerDefinitionDto>()
            .Which.LowReservoirAlertIsOff.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateDefinition_PairsNoAlertByTimeWhenThePostNamesItsThresholds(bool named)
    {
        var rule = Guid.NewGuid();
        var stored = new TrackerNotificationThreshold(Guid.NewGuid(), NotificationUrgency.Warn, 48, null, 0, rule);
        var definition = TrackerDefinition.Restore(
            Guid.NewGuid(), "Sensor", createdBy: CreatorId, notificationThresholds: [stored]);
        _repository.Setup(r => r.GetDefinitionByIdAsync(definition.Id, It.IsAny<CancellationToken>())).ReturnsAsync(definition);
        _repository.Setup(r => r.UpdateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TrackerDefinition d, CancellationToken _) => d);

        await AsMember(scope: Scope.AlertsReadWrite).UpdateDefinition(definition.Id, new UpdateTrackerDefinitionRequest
        {
            NotificationThresholds =
            [
                new() { Id = named ? stored.Id : null, Hours = 60 },
                new() { Id = named ? Guid.Empty : null, Hours = 12 },
            ],
        });

        _repository.Verify(r => r.UpdateNotificationThresholdsAsync(
            definition.Id,
            It.Is<IReadOnlyList<TrackerNotificationThreshold>>(t =>
                t[0].AlertRuleId == (named ? rule : null) && t[1].AlertRuleId == null),
            It.IsAny<CancellationToken>()));
        _ruleSync.Verify(s => s.SyncRulesAsync(It.IsAny<DbUnitOfWork>(), definition.Id, !named, It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData(Viewer.Guest)]
    [InlineData(Viewer.Share)]
    [InlineData(Viewer.NoCredential)]
    public Task ViewerWithoutAnAccount_ReadsNoTracker(Viewer viewer) => ReadsNothing(As(viewer));

    [Theory]
    [InlineData(Scope.GlucoseRead)]
    [InlineData(Scope.ReportsRead)]
    public Task MemberWithoutAlertsRead_ReadsNoTracker(string scope) =>
        ReadsNothing(AsMember(scope: scope));

    [Theory]
    [InlineData(Scope.AlertsReadWrite)]
    [InlineData(Scope.FullAccess)]
    public async Task MemberWithAScopeSatisfyingAlertsRead_ReadsTrackers(string scope)
    {
        var definition = Definition();

        var result = await AsMember(scope: scope).GetDefinition(definition.Id);

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    private async Task ReadsNothing(TrackersController controller)
    {
        var definition = Definition();

        (await controller.GetDefinitions()).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerDefinitionDto[]>().Which.Should().BeEmpty();
        (await controller.GetDefinition(definition.Id)).Result.Should().BeOfType<NotFoundResult>();
        (await controller.GetTemplates(_patientDevices.Object)).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerTemplateDto[]>().Which.Should().BeEmpty();
        (await controller.GetReplacement(definition.Id)).Result.Should().BeOfType<NotFoundResult>();
        (await controller.GetActiveInstances()).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerInstanceDto[]>().Which.Should().BeEmpty();
        (await controller.GetInstanceHistory()).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerInstanceDto[]>().Which.Should().BeEmpty();
        (await controller.GetUpcomingInstances()).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerInstanceDto[]>().Which.Should().BeEmpty();
        (await controller.GetPresets()).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<TrackerPresetDto[]>().Which.Should().BeEmpty();

        _repository.VerifyNoOtherCalls();
    }

    // ── Writes by a member who did not create the tracker ───────────────────────────────────

    [Fact]
    public async Task UpdateDefinition_ByAMemberWhoDidNotCreateIt_Updates()
    {
        var definition = Definition();
        _repository
            .Setup(r => r.UpdateDefinitionAsync(It.Is<TrackerDefinition>(d => d.Id == definition.Id), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TrackerDefinition e, CancellationToken _) => e);

        var result = await AsMember().UpdateDefinition(
            definition.Id, new UpdateTrackerDefinitionRequest { Name = "Renamed" });

        result.Result.Should().BeOfType<OkObjectResult>();
        _repository.Verify(r => r.UpdateDefinitionAsync(
            It.Is<TrackerDefinition>(e => e.Id == definition.Id && e.Name == "Renamed" && e.CreatedBy == CreatorId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteDefinition_ByAMemberWhoDidNotCreateIt_Deletes()
    {
        var definition = Definition();

        var result = await AsMember().DeleteDefinition(definition.Id);

        result.Should().BeOfType<NoContentResult>();
        _repository.Verify(r => r.DeleteDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AckInstance_ByAMemberWhoDidNotStartIt_Acknowledges()
    {
        var instance = Instance(Definition());

        var result = await AsMember().AckInstance(instance.Id, new AckTrackerRequest { SnoozeMins = 30 });

        result.Should().BeOfType<NoContentResult>();
        _repository.Verify(r => r.AckInstanceAsync(instance.Id, 30, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AckInstance_BroadcastsTheAck()
    {
        var instance = Instance(Definition());

        await AsMember().AckInstance(instance.Id, new AckTrackerRequest { SnoozeMins = 30 });

        _broadcast.Verify(b => b.BroadcastTrackerUpdateAsync(
            TrackerRealtimeAction.Ack, It.Is<TrackerInstanceDto>(d => d.Id == instance.Id)), Times.Once);
    }

    [Fact]
    public async Task CompleteInstance_ByAMemberWhoDidNotStartIt_Completes()
    {
        var instance = Instance(Definition());
        _repository
            .Setup(r => r.CompleteInstanceAsync(
                instance.Id, CompletionReason.Completed, It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);

        var result = await AsMember().CompleteInstance(
            instance.Id, new CompleteTrackerInstanceRequest { Reason = CompletionReason.Completed });

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Presets_OfAnotherMember_CanBeCreatedAppliedAndDeleted()
    {
        var definition = Definition();
        var preset = Preset(definition);
        _repository
            .Setup(r => r.CreatePresetAsync(It.IsAny<TrackerPreset>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TrackerPreset p, CancellationToken _) => p);
        _repository
            .Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _repository
            .Setup(r => r.StartInstanceAsync(
                definition.Id, MemberId, It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TrackerInstance { Id = Guid.NewGuid(), Definition = definition });

        var controller = AsMember();

        (await controller.CreatePreset(new CreateTrackerPresetRequest { Name = "Mine", DefinitionId = definition.Id }))
            .Result.Should().BeOfType<CreatedResult>();
        (await controller.ApplyPreset(preset.Id)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.DeletePreset(preset.Id)).Should().BeOfType<NoContentResult>();
        _repository.Verify(r => r.DeletePresetAsync(preset.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(nameof(TrackersController.CreateDefinition))]
    [InlineData(nameof(TrackersController.UpdateDefinition))]
    [InlineData(nameof(TrackersController.DeleteDefinition))]
    [InlineData(nameof(TrackersController.StartInstance))]
    [InlineData(nameof(TrackersController.CompleteInstance))]
    [InlineData(nameof(TrackersController.CorrectInstance))]
    [InlineData(nameof(TrackersController.AckInstance))]
    [InlineData(nameof(TrackersController.DeleteInstance))]
    [InlineData(nameof(TrackersController.CreatePreset))]
    [InlineData(nameof(TrackersController.ApplyPreset))]
    [InlineData(nameof(TrackersController.DeletePreset))]
    public void Write_ByAMemberWithoutAlertsReadWrite_IsForbidden(string action)
    {
        var member = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = AuthType.SessionCookie,
            SubjectId = Guid.Parse(MemberId),
        };

        ActionGate.Evaluate(typeof(TrackersController), action, new HashSet<string> { Scope.AlertsRead }, member)
            .Should().BeOfType<ScopeForbiddenResult>();
        ActionGate.Evaluate(typeof(TrackersController), action, new HashSet<string> { Scope.AlertsReadWrite }, member)
            .Should().BeNull();
    }

    // ── Definition broadcasts ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task CreateDefinition_BroadcastsTheDefinitionChange()
    {
        var createdId = Guid.NewGuid();
        _repository
            .Setup(r => r.CreateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TrackerDefinition e, CancellationToken _) => TrackerDefinition.Restore(createdId, e.Name));

        await AsMember().CreateDefinition(new CreateTrackerDefinitionRequest { Name = "Sensor" });

        _broadcast.Verify(b => b.BroadcastTrackerDefinitionUpdateAsync(createdId), Times.Once);
    }

    [Fact]
    public async Task UpdateDefinition_BroadcastsTheDefinitionChange()
    {
        var definition = Definition();
        _repository
            .Setup(r => r.UpdateDefinitionAsync(It.Is<TrackerDefinition>(d => d.Id == definition.Id), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TrackerDefinition e, CancellationToken _) => e);

        await AsMember().UpdateDefinition(definition.Id, new UpdateTrackerDefinitionRequest { Name = "Renamed" });

        _broadcast.Verify(b => b.BroadcastTrackerDefinitionUpdateAsync(definition.Id), Times.Once);
    }

    [Fact]
    public async Task DeleteDefinition_BroadcastsTheDefinitionChange()
    {
        var definition = Definition();

        await AsMember().DeleteDefinition(definition.Id);

        _broadcast.Verify(b => b.BroadcastTrackerDefinitionUpdateAsync(definition.Id), Times.Once);
    }

    [Fact]
    public async Task DeleteDefinition_WhenMissing_BroadcastsNothing()
    {
        await AsMember().DeleteDefinition(Guid.NewGuid());

        _broadcast.Verify(b => b.BroadcastTrackerDefinitionUpdateAsync(It.IsAny<Guid>()), Times.Never);
    }
}
