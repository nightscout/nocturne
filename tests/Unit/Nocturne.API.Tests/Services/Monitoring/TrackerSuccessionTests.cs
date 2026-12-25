using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Abstractions;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

[Trait("Category", "Unit")]
public class TrackerSuccessionTests
{
    private static readonly DateTime T0 = new(2026, 9, 11, 10, 43, 30, DateTimeKind.Utc);

    private readonly Mock<ITrackerRepository> _repository = new();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly List<(TrackerRealtimeAction Action, Guid InstanceId)> _broadcasts = [];

    public TrackerSuccessionTests()
    {
        _repository
            .Setup(r => r.ExecuteUnderDefinitionLockAsync(
                It.IsAny<Guid>(), It.IsAny<Func<ITrackerRepository, CancellationToken, Task<TrackerSuccessionResult>>>(),
                It.IsAny<Func<TrackerSuccessionResult, bool>>(), It.IsAny<CancellationToken>()))
            .Returns((Guid _, Func<ITrackerRepository, CancellationToken, Task<TrackerSuccessionResult>> work,
                Func<TrackerSuccessionResult, bool> _, CancellationToken ct) => work(_repository.Object, ct));

        _broadcast
            .Setup(b => b.BroadcastTrackerUpdateAsync(
                It.IsAny<TrackerRealtimeAction>(), It.IsAny<TrackerInstanceDto>()))
            .Callback((TrackerRealtimeAction action, TrackerInstanceDto instance) =>
                _broadcasts.Add((action, instance.Id)))
            .Returns(Task.CompletedTask);
    }

    private static TrackerDefinition Definition(TrackerMode mode = TrackerMode.Duration) =>
        TrackerDefinition.Restore(Guid.NewGuid(), "Infusion Site", mode: mode, createdBy: "owner", lifespanHours: 72);

    private TrackerInstance GivenRunning(TrackerDefinition definition, DateTime startedAt)
    {
        var instance = new TrackerInstance
        {
            Id = Guid.NewGuid(),
            CreatedBy = definition.CreatedBy,
            StartedAt = startedAt,
            Definition = definition,
        };
        _repository
            .Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([instance]);
        _repository
            .Setup(r => r.CompleteInstanceAsync(
                instance.Id, It.IsAny<CompletionReason>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        return instance;
    }

    private static TrackerInstance NewRun(TrackerDefinition definition) => new()
    {
        Id = Guid.NewGuid(),
        CreatedBy = definition.CreatedBy,
        StartedAt = T0,
        Definition = definition,
    };

    private Task<TrackerSuccessionResult> StartAsync(TrackerDefinition definition, TrackerInstance started) =>
        TrackerSuccession.StartAsync(
            _repository.Object,
            _broadcast.Object,
            TimeProvider.System,
            NullLogger.Instance,
            definition,
            T0,
            completionNotes: null,
            completeTreatmentId: null,
            (_, _, _) => Task.FromResult(started),
            CancellationToken.None);

    [Fact]
    public async Task ReplacingTheRunningInstance_BroadcastsCompleteThenCreate()
    {
        var definition = Definition();
        var running = GivenRunning(definition, T0.AddDays(-3));
        var started = NewRun(definition);

        var result = await StartAsync(definition, started);

        result.Outcome.Should().Be(TrackerSuccessionOutcome.Started);
        _broadcasts.Should().Equal(
            (TrackerRealtimeAction.Complete, running.Id),
            (TrackerRealtimeAction.Create, started.Id));
    }

    [Fact]
    public async Task StartingWithNothingRunning_BroadcastsOnlyCreate()
    {
        var definition = Definition();
        _repository
            .Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var started = NewRun(definition);

        await StartAsync(definition, started);

        _broadcasts.Should().Equal((TrackerRealtimeAction.Create, started.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ThePreview_NamesTheRunACopyReplaced_OnlyToAReaderWhoMaySeeIt(bool visible)
    {
        var definition = Definition();
        var copy = Guid.NewGuid();
        var copysRun = GivenRunning(definition, T0.AddMinutes(10)) with { StartTreatmentId = copy.ToString() };
        var replaced = NewRun(definition) with { StartedAt = T0.AddDays(-3), CompletedAt = T0.AddMinutes(10) };
        _repository.Setup(r => r.GetActiveInstancesForDefinitionAsync(definition.Id, It.IsAny<CancellationToken>())).ReturnsAsync([copysRun]);
        _repository.Setup(r => r.GetCopiesOfUnstoredAsync(It.IsAny<DeviceEvent>(), It.IsAny<CancellationToken>())).ReturnsAsync([copy]);
        _repository.Setup(r => r.GetCompletedByAsync(definition.Id, copy.ToString(), It.IsAny<CancellationToken>())).ReturnsAsync([replaced]);
        _repository.Setup(r => r.GetInstanceByIdAsync(replaced.Id, It.IsAny<CancellationToken>())).ReturnsAsync(visible ? replaced : null);

        var preview = await TrackerSuccession.ReplacesAsync(_repository.Object, definition, T0, new DeviceEvent(), default);

        preview?.Run.Id.Should().Be(replaced.Id);
        (preview is not null).Should().Be(visible);
    }

    [Fact]
    public async Task ARunningInstanceStartedLater_BroadcastsNothing()
    {
        var definition = Definition();
        GivenRunning(definition, T0.AddHours(1));

        var result = await StartAsync(definition, NewRun(definition));

        result.Outcome.Should().Be(TrackerSuccessionOutcome.NewerRunning);
        _broadcasts.Should().BeEmpty();
    }
}
