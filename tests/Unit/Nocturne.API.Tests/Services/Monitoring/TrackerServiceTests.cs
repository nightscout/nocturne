using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

/// <summary>
/// A definition write is stored, then its managed rules are synced, then it is committed and broadcast; create
/// and update run those steps alike, and a write that is refused or fails to store runs none. A start,
/// a preset applied and a completion each write their device event before they broadcast.
/// </summary>
[Trait("Category", "Unit")]
public class TrackerServiceTests
{
    private static readonly DateTime Now = new(2026, 11, 21, 8, 0, 0, DateTimeKind.Utc);

    private static readonly TrackerRuleChanges Synced = new(Guid.NewGuid(), [], 0);

    private readonly Mock<ITrackerRepository> _repository = new();
    private readonly Mock<ITrackerAlertRuleSyncService> _ruleSync = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly Mock<IDeviceEventRepository> _deviceEvents = new();
    private readonly List<string> _steps = [];
    private readonly TrackerService _service;

    public TrackerServiceTests()
    {
        _ruleSync.Setup(s => s.SyncRulesAsync(It.IsAny<DbUnitOfWork>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((DbUnitOfWork _, Guid id, bool _, CancellationToken _) => _steps.Add($"sync {id}"))
            .ReturnsAsync(Synced);
        _ruleSync.Setup(s => s.FinishAsync(Synced, CancellationToken.None))
            .Callback(() => _steps.Add("finish"))
            .Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastTrackerDefinitionUpdateAsync(It.IsAny<Guid>()))
            .Callback((Guid id) => _steps.Add($"broadcast {id}"))
            .Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastTrackerUpdateAsync(It.IsAny<TrackerRealtimeAction>(), It.IsAny<TrackerInstanceDto>()))
            .Callback((TrackerRealtimeAction action, TrackerInstanceDto _) => _steps.Add($"broadcast {action}"))
            .Returns(Task.CompletedTask);
        _deviceEvents.Setup(d => d.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((DeviceEvent e, WriteOrigin _, CancellationToken _) => _steps.Add($"device event {e.SyncIdentifier}"))
            .ReturnsAsync((DeviceEvent e, WriteOrigin _, CancellationToken _) => e);
        _repository.Setup(r => r.ExecuteUnderDefinitionLockAsync(
                It.IsAny<Guid>(), It.IsAny<Func<ITrackerRepository, CancellationToken, Task<TrackerSuccessionResult>>>(),
                It.IsAny<Func<TrackerSuccessionResult, bool>>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Func<ITrackerRepository, CancellationToken, Task<TrackerSuccessionResult>> work,
                Func<TrackerSuccessionResult, bool> _, CancellationToken ct) =>
                work(_repository.Object, ct));

        _service = new TrackerService(
            _repository.Object,
            new UnlockedTrackers(_repository.Object),
            _broadcast.Object,
            _ruleSync.Object,
            Mock.Of<IAlertRepository>(),
            new SettableTenantAccessor(),
            Mock.Of<IAlertAcknowledgementService>(),
            new TrackerDeviceEventWriter(
                _deviceEvents.Object,
                Mock.Of<IPatientDeviceStamper>(),
                NullLogger<TrackerDeviceEventWriter>.Instance),
            new FakeTimeProvider(Now),
            NullLogger<TrackerService>.Instance);
    }

    private TrackerDefinition GivenStored()
    {
        var stored = TrackerDefinition.Restore(Guid.NewGuid(), "Sensor", createdBy: "owner", lifespanHours: 240);
        _repository.Setup(r => r.GetDefinitionByIdAsync(stored.Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        return stored;
    }

    private static TrackerInstance RunOf(TrackerDefinition definition, DateTime? completedAt = null) => new()
    {
        Id = Guid.NewGuid(),
        CreatedBy = definition.CreatedBy,
        StartedAt = Now,
        CompletedAt = completedAt,
        Definition = definition,
    };

    private static TrackerDefinition WithEvents() =>
        TrackerDefinition.Restore(
            Guid.NewGuid(), "Sensor", createdBy: "owner", lifespanHours: 240,
            startEventType: TreatmentTypes.SensorStart, completionEventType: TreatmentTypes.SensorStop);

    private TrackerInstance GivenStartReturns(TrackerDefinition definition)
    {
        var started = RunOf(definition);
        _repository.Setup(r => r.GetDefinitionByIdAsync(definition.Id, It.IsAny<CancellationToken>())).ReturnsAsync(definition);
        _repository.Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _repository.Setup(r => r.StartInstanceAsync(
                definition.Id, It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(started);
        return started;
    }

    [Fact]
    public async Task Start_WritesTheDeviceEventThenBroadcasts()
    {
        var definition = WithEvents();
        var started = GivenStartReturns(definition);

        await _service.StartInstanceAsync(definition.Id, "owner", null, null, null, null, null, default);

        _steps.Should().Equal($"device event {started.Id}:start", $"broadcast {TrackerRealtimeAction.Create}");
    }

    [Fact]
    public async Task Start_ReplacingARun_WritesTheDeviceEventBeforeBothBroadcasts()
    {
        var definition = WithEvents();
        var started = GivenStartReturns(definition);
        var replaced = RunOf(definition) with { StartedAt = Now.AddDays(-3) };
        _repository.Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([replaced]);
        _repository.Setup(r => r.CompleteInstanceAsync(
                replaced.Id, It.IsAny<CompletionReason>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(replaced with { CompletedAt = Now });

        await _service.StartInstanceAsync(definition.Id, "owner", null, null, null, null, null, default);

        _steps.Should().Equal(
            $"device event {started.Id}:start",
            $"broadcast {TrackerRealtimeAction.Complete}",
            $"broadcast {TrackerRealtimeAction.Create}");
    }

    private TrackerInstance GivenReplaceable(TrackerDefinition definition, DateTime startedAt)
    {
        GivenStartReturns(definition);
        var running = RunOf(definition) with { StartedAt = startedAt };
        _repository.Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([running]);
        _repository.Setup(r => r.CompleteInstanceAsync(
                running.Id, It.IsAny<CompletionReason>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, CompletionReason reason, string? _, string? _, DateTime? at, CancellationToken _) =>
                running with { CompletedAt = at, CompletionReason = reason });
        return running;
    }

    private Task<TrackerStartResult?> StartByAsync(TrackerDefinition definition, bool preset, ReplacedRunReason? replaced)
    {
        if (!preset)
            return _service.StartInstanceAsync(definition.Id, "owner", null, null, null, null, replaced, default)!;

        var stored = new TrackerPreset { Id = Guid.NewGuid(), DefinitionId = definition.Id, Definition = definition };
        _repository.Setup(r => r.GetPresetByIdAsync(stored.Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        return _service.ApplyPresetAsync(stored.Id, "owner", null, replaced, default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplacement_StoresTheReasonGivenForTheRunItReplaces(bool preset)
    {
        var definition = WithEvents();
        var running = GivenReplaceable(definition, Now.AddDays(-3));

        var result = await StartByAsync(definition, preset, new ReplacedRunReason(running.Id, CompletionReason.Failed));

        result!.Succession!.Completed.Should().ContainSingle().Which.CompletionReason.Should().Be(CompletionReason.Failed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplacement_WithTheReasonOfAnotherRun_InfersTheReason(bool preset)
    {
        var definition = WithEvents();
        GivenReplaceable(definition, Now.AddDays(-3));

        var result = await StartByAsync(definition, preset, new ReplacedRunReason(Guid.NewGuid(), CompletionReason.Failed));

        result!.Succession!.Completed.Should().ContainSingle()
            .Which.CompletionReason.Should().Be(CompletionReason.ReplacedEarly);
    }

    [Theory]
    [InlineData(-3, CompletionReason.ReplacedEarly)]
    [InlineData(-10, CompletionReason.Expired)]
    [InlineData(-11, CompletionReason.Expired)]
    public async Task ThePreview_NamesTheRunAndTheReasonAStartWithNoneStores(int startedDaysAgo, CompletionReason reason)
    {
        var definition = WithEvents();
        var running = GivenReplaceable(definition, Now.AddDays(startedDaysAgo));

        var preview = await _service.PreviewReplacementAsync(definition.Id, null, default);
        var started = await StartByAsync(definition, preset: false, replaced: null);

        preview.Replaced!.Run.Id.Should().Be(running.Id);
        preview.Replaced.Reason.Should().Be(reason);
        started!.Succession!.Completed.Should().ContainSingle().Which.CompletionReason.Should().Be(reason);
    }

    [Fact]
    public async Task ThePreview_InfersTheReasonAtTheStartTimeAsked()
    {
        var definition = WithEvents();
        GivenReplaceable(definition, Now.AddDays(-11));

        var preview = await _service.PreviewReplacementAsync(definition.Id, Now.AddDays(-2), default);

        preview.Replaced!.Reason.Should().Be(CompletionReason.ReplacedEarly);
    }

    [Fact]
    public async Task ThePreview_OfAStartNoLaterThanTheRunningOne_NamesNoRun()
    {
        var definition = WithEvents();
        GivenReplaceable(definition, Now);

        (await _service.PreviewReplacementAsync(definition.Id, Now.AddTicks(7), default)).Replaced.Should().BeNull();
    }

    [Fact]
    public async Task ThePreview_WithNothingRunning_NamesNoRun()
    {
        var definition = WithEvents();
        GivenStartReturns(definition);

        var preview = await _service.PreviewReplacementAsync(definition.Id, null, default);

        preview.Definition.Should().Be(definition);
        preview.Replaced.Should().BeNull();
    }

    [Fact]
    public async Task ThePreview_OfAnEventTracker_NamesNoRun()
    {
        var (definition, _) = GivenEventRunning();

        (await _service.PreviewReplacementAsync(definition.Id, Now.AddDays(1), default)).Replaced.Should().BeNull();
    }

    private static readonly DateTime Booked = Now.AddDays(3);

    private (TrackerDefinition Definition, TrackerInstance Running) GivenEventRunning()
    {
        var definition = TrackerDefinition.Restore(
            Guid.NewGuid(), "Visit", mode: TrackerMode.Event, createdBy: "owner", lifespanHours: 24);
        GivenStartReturns(definition);
        var running = RunOf(definition) with { StartTreatmentId = "visit-1", ScheduledAt = Booked };
        _repository.Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([running]);
        return (definition, running);
    }

    [Fact]
    public async Task Start_OfAnEventTheSameStartAsARunningOne_StartsNothingAgain()
    {
        var (definition, running) = GivenEventRunning();

        var result = await _service.StartInstanceAsync(
            definition.Id, "owner", null, "visit-1", running.StartedAt, Booked, null, default);

        result.Succession!.Outcome.Should().Be(TrackerSuccessionOutcome.AlreadyStarted);
        _repository.Verify(r => r.StartInstanceAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Start_OfAnEventTheSameStartFinerThanTheStoreKeeps_StartsNothingAgain()
    {
        var (definition, running) = GivenEventRunning();

        var result = await _service.StartInstanceAsync(
            definition.Id, "owner", null, "visit-1", running.StartedAt.AddTicks(7), Booked.AddTicks(7), null, default);

        result.Succession!.Outcome.Should().Be(TrackerSuccessionOutcome.AlreadyStarted);
    }

    [Fact]
    public async Task Start_OfAnEventTheSameStartAsOneOfSeveralRunningOnes_StartsNothingAgain()
    {
        var (definition, running) = GivenEventRunning();
        var other = RunOf(definition) with { StartTreatmentId = "visit-0", ScheduledAt = Booked.AddDays(-1) };
        _repository.Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([other, running]);

        var result = await _service.StartInstanceAsync(
            definition.Id, "owner", null, "visit-1", running.StartedAt, Booked, null, default);

        result.Succession!.Outcome.Should().Be(TrackerSuccessionOutcome.AlreadyStarted);
    }

    [Theory]
    [InlineData("visit-2", 0, 0)]
    [InlineData("visit-1", 1, 0)]
    [InlineData("visit-1", 0, 1)]
    [InlineData(null, 0, 0)]
    public async Task Start_OfAnEventThatDiffersInTreatmentStartOrBooking_StartsAnotherRun(
        string? treatment, int startedMinutesLater, int bookedDaysLater)
    {
        var (definition, running) = GivenEventRunning();

        var result = await _service.StartInstanceAsync(
            definition.Id, "owner", null, treatment, running.StartedAt.AddMinutes(startedMinutesLater),
            Booked.AddDays(bookedDaysLater), null, default);

        result.Succession!.Outcome.Should().Be(TrackerSuccessionOutcome.Started);
    }

    [Fact]
    public async Task Start_OfADurationTheSameStartAsARunningOne_IsNotJudgedByTheEventRule()
    {
        var definition = WithEvents();
        GivenStartReturns(definition);
        var running = RunOf(definition) with { StartTreatmentId = "visit-1" };
        _repository.Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([running]);
        _repository.Setup(r => r.GetCopiesOfUnstoredAsync(It.IsAny<DeviceEvent>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var result = await _service.StartInstanceAsync(
            definition.Id, "owner", null, "visit-1", running.StartedAt, null, null, default);

        result.Succession!.Outcome.Should().Be(TrackerSuccessionOutcome.NewerRunning);
    }

    [Fact]
    public async Task ApplyPreset_WritesTheDeviceEventThenBroadcasts()
    {
        var definition = WithEvents();
        var started = GivenStartReturns(definition);
        var preset = new TrackerPreset { Id = Guid.NewGuid(), DefinitionId = definition.Id, Definition = definition };
        _repository.Setup(r => r.GetPresetByIdAsync(preset.Id, It.IsAny<CancellationToken>())).ReturnsAsync(preset);

        await _service.ApplyPresetAsync(preset.Id, "owner", null, null, default);

        _steps.Should().Equal($"device event {started.Id}:start", $"broadcast {TrackerRealtimeAction.Create}");
    }

    [Fact]
    public async Task Complete_WritesTheDeviceEventThenBroadcasts()
    {
        var definition = WithEvents();
        var running = RunOf(definition);
        var completed = RunOf(definition, completedAt: Now) with { Id = running.Id };
        _repository.Setup(r => r.GetInstanceByIdAsync(running.Id, It.IsAny<CancellationToken>())).ReturnsAsync(running);
        _repository.Setup(r => r.CompleteInstanceAsync(
                running.Id, It.IsAny<CompletionReason>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(completed);

        await _service.CompleteInstanceAsync(running.Id, CompletionReason.Completed, null, null, null, default);

        _steps.Should().Equal($"device event {running.Id}:completion", $"broadcast {TrackerRealtimeAction.Complete}");
    }

    private static readonly TrackerNotificationThreshold Warning = new(Guid.Empty, NotificationUrgency.Warn, -24, null, 0);

    [Fact]
    public async Task Create_StoresThenSyncsThenBroadcasts()
    {
        var id = Guid.NewGuid();
        _repository.Setup(r => r.CreateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()))
            .Callback(() => _steps.Add("store"))
            .ReturnsAsync((TrackerDefinition d, CancellationToken _) => d.Stored(id));

        var result = await _service.CreateDefinitionAsync(new TrackerDefinitionDraft { Name = "Sensor" }, "owner", default);

        result.Definition!.Id.Should().Be(id);
        _steps.Should().Equal("store", $"sync {id}", "finish", $"broadcast {id}");
    }

    [Fact]
    public async Task Update_StoresThenSyncsThenBroadcasts_AsCreateDoes()
    {
        var stored = GivenStored();
        _repository.Setup(r => r.UpdateNotificationThresholdsAsync(
                stored.Id, It.IsAny<IReadOnlyList<TrackerNotificationThreshold>>(), It.IsAny<CancellationToken>()))
            .Callback(() => _steps.Add("store thresholds"))
            .Returns(Task.CompletedTask);
        _repository.Setup(r => r.UpdateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()))
            .Callback(() => _steps.Add("store"))
            .ReturnsAsync((TrackerDefinition d, CancellationToken _) => d);

        var result = await _service.UpdateDefinitionAsync(
            stored.Id, new TrackerDefinitionEdit { Name = "Renamed", NotificationThresholds = [Warning] }, default);

        result!.Definition!.Name.Should().Be("Renamed");
        _steps.Should().Equal("store thresholds", "store", $"sync {stored.Id}", "finish", $"broadcast {stored.Id}");
    }

    [Fact]
    public async Task Update_WithNoThresholds_LeavesTheStoredOnes()
    {
        var stored = GivenStored();
        _repository.Setup(r => r.UpdateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TrackerDefinition d, CancellationToken _) => d);

        await _service.UpdateDefinitionAsync(stored.Id, new TrackerDefinitionEdit { Name = "Renamed" }, default);

        _repository.Verify(r => r.UpdateNotificationThresholdsAsync(
            It.IsAny<Guid>(), It.IsAny<IReadOnlyList<TrackerNotificationThreshold>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACreateThatFailsToStore_RunsNoStepAfterIt()
    {
        _repository.Setup(r => r.CreateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("store unavailable"));

        var act = () => _service.CreateDefinitionAsync(new TrackerDefinitionDraft { Name = "Sensor" }, "owner", default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _steps.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUpdateThatFailsToStore_RunsNoStepAfterIt()
    {
        var stored = GivenStored();
        _repository.Setup(r => r.UpdateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("store unavailable"));

        var act = () => _service.UpdateDefinitionAsync(stored.Id, new TrackerDefinitionEdit { Name = "Renamed" }, default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _steps.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUpdateWhoseThresholdsFailToStore_StoresNothingElseAndRunsNoStep()
    {
        var stored = GivenStored();
        _repository.Setup(r => r.UpdateNotificationThresholdsAsync(
                stored.Id, It.IsAny<IReadOnlyList<TrackerNotificationThreshold>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("store unavailable"));

        var act = () => _service.UpdateDefinitionAsync(
            stored.Id, new TrackerDefinitionEdit { NotificationThresholds = [Warning] }, default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _repository.Verify(r => r.UpdateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()), Times.Never);
        _steps.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusedCreate_StoresNothingAndRunsNoStep()
    {
        var result = await _service.CreateDefinitionAsync(
            new TrackerDefinitionDraft { Name = "Visit", Mode = TrackerMode.Event, LifespanHours = 24 }, "owner", default);

        result.Error!.Rule.Should().Be(TrackerDefinitionRule.Lifespan);
        _repository.Verify(r => r.CreateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()), Times.Never);
        _steps.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusedUpdate_StoresNothingAndRunsNoStep()
    {
        var stored = GivenStored();

        var result = await _service.UpdateDefinitionAsync(
            stored.Id, new TrackerDefinitionEdit { TriggerEventTypes = ["Pump Suspend"] }, default);

        result!.Error!.Rule.Should().Be(TrackerDefinitionRule.Triggers);
        _repository.Verify(r => r.UpdateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()), Times.Never);
        _steps.Should().BeEmpty();
    }

    [Fact]
    public async Task AnUpdateMovingADurationTrackerWithALifespanToEventMode_StoresItWithNoLifespan()
    {
        var stored = GivenStored();
        _repository.Setup(r => r.UpdateDefinitionAsync(It.IsAny<TrackerDefinition>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TrackerDefinition d, CancellationToken _) => d);

        var result = await _service.UpdateDefinitionAsync(
            stored.Id, new TrackerDefinitionEdit { Mode = TrackerMode.Event }, default);

        result!.Definition!.LifespanHours.Should().BeNull();
        _repository.Verify(r => r.UpdateDefinitionAsync(
            It.Is<TrackerDefinition>(d => d.Mode == TrackerMode.Event && d.LifespanHours == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdatingADefinitionThatIsNotStored_IsNotFound() =>
        (await _service.UpdateDefinitionAsync(Guid.NewGuid(), new TrackerDefinitionEdit { Name = "Renamed" }, default))
            .Should().BeNull();
}
