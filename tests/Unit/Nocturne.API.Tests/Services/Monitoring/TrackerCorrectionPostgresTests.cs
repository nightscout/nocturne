using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Abstractions;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

/// <summary>
/// On PostgreSQL under the runtime role and Row Level Security: which run a person's correction
/// changes and what it refuses (<see cref="ITrackerService.CorrectInstanceAsync"/>), that it is
/// audited, and what a device event does to a run that has moved.
/// </summary>
[Trait("Category", "Integration")]
public class TrackerCorrectionPostgresTests(TrackerCorrectionPostgresTests.Database database)
    : IClassFixture<TrackerCorrectionPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("tracker_correction");

    private static readonly DateTime Now = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly List<(TrackerRealtimeAction Action, TrackerInstanceDto Run)> _broadcasts = [];

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"correction-{_tenant:N}", "tracker-correction-test");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context() =>
        TestContexts.Context(database.AppConnectionString, _tenant, [new MutationAuditInterceptor()], TestContexts.Retrying)
            .ActingAs(new TestAuditActor());

    private async Task<Guid> SeedDefinitionAsync(
        string name, TrackerCategory category = TrackerCategory.Sensor, TrackerMode mode = TrackerMode.Duration)
    {
        await using var db = Context();
        var row = new TrackerDefinitionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            Name = name,
            Category = category,
            Mode = mode,
        };
        db.TrackerDefinitions.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<Guid> SeedRunAsync(Guid definition, bool completed)
    {
        await using var db = Context();
        var row = new TrackerInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            DefinitionId = definition,
            StartedAt = Now.AddDays(-9),
            RecordedAt = Now.AddDays(-8),
            StartNotes = "right arm",
            StartTreatmentId = "started-by",
            CompletedAt = completed ? Now : null,
            CompletionReason = completed ? CompletionReason.Failed : null,
            CompletionNotes = completed ? "error on day 9" : null,
            CompleteTreatmentId = completed ? "completed-by" : null,
        };
        db.TrackerInstances.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task<TrackerInstanceEntity> StoredAsync(Guid run)
    {
        await using var db = Context();
        return await db.TrackerInstances.AsNoTracking().SingleAsync(i => i.Id == run);
    }

    private async Task<List<string?>> AuditedUpdatesAsync(Guid run)
    {
        await using var db = Context();
        return await db.MutationAuditLog.AsNoTracking()
            .Where(a => a.EntityId == run && a.EntityType == "TrackerInstance" && a.Action == "update")
            .Select(a => a.ChangesJson)
            .ToListAsync();
    }

    private async Task<TrackerCorrection> CorrectAsync(
        Guid run, Guid definition, string? startNotes = "right arm", string? completionNotes = null,
        bool readAsCompleted = true, Func<Task>? beforeTheLock = null)
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast.Setup(b => b.BroadcastTrackerUpdateAsync(It.IsAny<TrackerRealtimeAction>(), It.IsAny<TrackerInstanceDto>()))
            .Callback((TrackerRealtimeAction action, TrackerInstanceDto dto) => _broadcasts.Add((action, dto)))
            .Returns(Task.CompletedTask);
        await using var db = Context();
        var service = new TrackerService(
            new HeldBeforeLockRepository(db, beforeTheLock ?? (() => Task.CompletedTask)),
            Mock.Of<ITrackerConsumableLock>(),
            broadcast.Object,
            Mock.Of<ITrackerAlertRuleSyncService>(),
            Mock.Of<IAlertRepository>(),
            new SettableTenantAccessor(),
            Mock.Of<IAlertAcknowledgementService>(),
            new TrackerDeviceEventWriter(
                Mock.Of<IDeviceEventRepository>(),
                Mock.Of<IPatientDeviceStamper>(),
                NullLogger<TrackerDeviceEventWriter>.Instance),
            TimeProvider.System,
            NullLogger<TrackerService>.Instance);
        return await service.CorrectInstanceAsync(
            run, new TrackerRunEdit(definition, readAsCompleted ? Now : null, startNotes, completionNotes), default);
    }

    /// <summary>Runs <paramref name="act"/> once the correction has read the run and before it takes the lock.</summary>
    private sealed class HeldBeforeLockRepository(NocturneDbContext context, Func<Task> act)
        : TrackerRepository(context.AsFactory(), TimeProvider.System)
    {
        public override async Task<T> ExecuteUnderDefinitionLockAsync<T>(
            Guid definitionId, Func<ITrackerRepository, CancellationToken, Task<T>> work,
            Func<T, bool> standsWithoutCheck, CancellationToken cancellationToken = default)
        {
            await act();
            return await base.ExecuteUnderDefinitionLockAsync(definitionId, work, standsWithoutCheck, cancellationToken);
        }
    }

    [Fact]
    public async Task ACompletedRun_MovesWithItsNotes_AndKeepsTheRest()
    {
        var run = await SeedRunAsync(await SeedDefinitionAsync("Sensor"), completed: true);
        var leftArm = await SeedDefinitionAsync("Sensor, left arm");
        var before = await StoredAsync(run);

        var result = await CorrectAsync(run, leftArm, "left arm", "fell off in the pool");

        result.Outcome.Should().Be(TrackerCorrectionOutcome.Corrected);
        result.Corrected!.Definition.Name.Should().Be("Sensor, left arm");
        (await StoredAsync(run)).Should().BeEquivalentTo(before, o => o
            .Excluding(i => i.DefinitionId).Excluding(i => i.StartNotes).Excluding(i => i.CompletionNotes)
            .Excluding(i => i.AgeHours));
        var stored = await StoredAsync(run);
        stored.DefinitionId.Should().Be(leftArm);
        stored.StartNotes.Should().Be("left arm");
        stored.CompletionNotes.Should().Be("fell off in the pool");
    }

    [Fact]
    public async Task ACorrection_IsAuditedAndBroadcast()
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var run = await SeedRunAsync(sensor, completed: true);
        var leftArm = await SeedDefinitionAsync("Sensor, left arm");

        await CorrectAsync(run, leftArm, "left arm", "error on day 9");

        var changes = JsonSerializer.Deserialize<JsonElement>((await AuditedUpdatesAsync(run)).Should().ContainSingle().Subject!);
        changes.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("DefinitionId", "StartNotes");
        changes.GetProperty("DefinitionId").GetProperty("old").GetGuid().Should().Be(sensor);
        changes.GetProperty("StartNotes").GetProperty("new").GetString().Should().Be("[redacted]");
        changes.GetProperty("DefinitionId").GetProperty("new").GetGuid().Should().Be(leftArm);
        var (action, sent) = _broadcasts.Should().ContainSingle().Subject;
        action.Should().Be(TrackerRealtimeAction.Update);
        sent.DefinitionName.Should().Be("Sensor, left arm");
        sent.StartNotes.Should().Be("left arm");
    }

    [Fact]
    public async Task BlankNotes_ClearTheStoredOnes()
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var run = await SeedRunAsync(sensor, completed: true);

        await CorrectAsync(run, sensor, startNotes: " ", completionNotes: null);

        var stored = await StoredAsync(run);
        stored.StartNotes.Should().BeNull();
        stored.CompletionNotes.Should().BeNull();
    }

    [Fact]
    public async Task ARunningRun_TakesNewStartNotes()
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var run = await SeedRunAsync(sensor, completed: false);

        var result = await CorrectAsync(run, sensor, "left arm", readAsCompleted: false);

        result.Outcome.Should().Be(TrackerCorrectionOutcome.Corrected);
        (await StoredAsync(run)).StartNotes.Should().Be("left arm");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunCompletedSinceItWasRead_KeepsTheNotesOfItsCompletion(bool afterTheFirstRead)
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var run = await SeedRunAsync(sensor, completed: false);
        async Task CompleteAsync()
        {
            await using var db = Context();
            await new TrackerRepository(db.AsFactory(), TimeProvider.System)
                .CompleteInstanceAsync(run, CompletionReason.Failed, "error on day 9");
        }
        if (!afterTheFirstRead)
            await CompleteAsync();

        var result = await CorrectAsync(
            run, sensor, "left arm", readAsCompleted: false, beforeTheLock: afterTheFirstRead ? CompleteAsync : null);

        result.Outcome.Should().Be(TrackerCorrectionOutcome.ChangedElsewhere);
        var stored = await StoredAsync(run);
        stored.CompletionNotes.Should().Be("error on day 9");
        stored.StartNotes.Should().Be("right arm");
    }

    [Fact]
    public async Task ARunReopenedSinceItWasRead_DoesNotMove()
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var run = await SeedRunAsync(sensor, completed: true);
        var leftArm = await SeedDefinitionAsync("Sensor, left arm");

        var result = await CorrectAsync(run, leftArm, beforeTheLock: async () =>
        {
            await using var db = Context();
            await new TrackerRepository(db.AsFactory(), TimeProvider.System).ReopenCompletedByAsync(sensor, ["completed-by"]);
        });

        result.Outcome.Should().Be(TrackerCorrectionOutcome.ChangedElsewhere);
        (await StoredAsync(run)).DefinitionId.Should().Be(sensor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingTheEventThatEndedAMovedRun_ReopensItUnlessItsTrackerRuns(bool running)
    {
        var run = await SeedRunAsync(await SeedDefinitionAsync("Sensor"), completed: true);
        var leftArm = await SeedDefinitionAsync("Sensor, left arm");
        if (running)
            await SeedRunAsync(leftArm, completed: false);
        await CorrectAsync(run, leftArm);

        await using (var db = Context())
            await new TrackerRepository(db.AsFactory(), TimeProvider.System).ReopenCompletedByAsync(leftArm, ["completed-by"]);

        (await StoredAsync(run)).CompletedAt.Should().Be(running ? Now : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletingAnEvent_LeavesTheRunItEnded_WhenTheRunItStartedIsCompleted(bool moved)
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var ended = await SeedRunAsync(sensor, completed: true);
        Guid next;
        await using (var db = Context())
        {
            var repository = new TrackerRepository(db.AsFactory(), TimeProvider.System);
            next = (await repository.StartInstanceAsync(
                sensor, "member", startTreatmentId: "completed-by", startedAt: Now.AddHours(-1))).Id;
            await repository.CompleteInstanceAsync(next, CompletionReason.Completed, completedAt: Now);
        }
        if (moved)
            (await CorrectAsync(next, await SeedDefinitionAsync("Sensor, left arm")))
                .Outcome.Should().Be(TrackerCorrectionOutcome.Corrected);

        await using (var db = Context())
            await new TrackerRepository(db.AsFactory(), TimeProvider.System).ReopenCompletedByAsync(sensor, ["completed-by"]);

        (await StoredAsync(ended)).CompletedAt.Should().Be(Now);
    }

    [Fact]
    public async Task DeletingAnEvent_ReopensTheRunItEnded_WhenItAlsoStartedATrackerOfAnotherCategory()
    {
        var ended = await SeedRunAsync(await SeedDefinitionAsync("Sensor"), completed: true);
        var pod = await SeedDefinitionAsync("Pod", TrackerCategory.Pod);
        await using var db = Context();
        var repository = new TrackerRepository(db.AsFactory(), TimeProvider.System);
        var other = await repository.StartInstanceAsync(
            pod, "member", startTreatmentId: "completed-by", startedAt: Now.AddHours(-1));
        await repository.CompleteInstanceAsync(other.Id, CompletionReason.Completed, completedAt: Now);

        await repository.ReopenCompletedByAsync((await StoredAsync(ended)).DefinitionId, ["completed-by"]);

        (await StoredAsync(ended)).CompletedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("started-by", true)]
    [InlineData("another", false)]
    public async Task AStartOfferedAgain_CountsAsEnded_WhenTheRunItStartedEndedAndMoved(string startedBy, bool ended)
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var run = await SeedRunAsync(sensor, completed: true);
        await CorrectAsync(run, await SeedDefinitionAsync("Sensor, left arm"));

        await using var db = Context();
        (await new TrackerRepository(db.AsFactory(), TimeProvider.System)
            .HasRunEndedAfterAsync(sensor, Now.AddDays(-9), startedBy)).Should().Be(ended);
    }

    [Fact]
    public async Task ACompletedRun_MovesToATrackerThatIsRunning()
    {
        var run = await SeedRunAsync(await SeedDefinitionAsync("Sensor"), completed: true);
        var leftArm = await SeedDefinitionAsync("Sensor, left arm");
        await SeedRunAsync(leftArm, completed: false);

        (await CorrectAsync(run, leftArm)).Outcome.Should().Be(TrackerCorrectionOutcome.Corrected);
    }

    public static TheoryData<TrackerCorrectionOutcome> Refusals =>
    [
        TrackerCorrectionOutcome.NotFound,
        TrackerCorrectionOutcome.DefinitionNotFound,
        TrackerCorrectionOutcome.CannotMove,
        TrackerCorrectionOutcome.NotCompleted,
    ];

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedCorrection_ChangesNothing(TrackerCorrectionOutcome refusal)
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var completed = refusal != TrackerCorrectionOutcome.NotCompleted;
        var run = await SeedRunAsync(sensor, completed);
        var pod = await SeedDefinitionAsync("Pod", TrackerCategory.Pod);

        var result = refusal switch
        {
            TrackerCorrectionOutcome.NotFound => await CorrectAsync(Guid.CreateVersion7(), sensor, "changed"),
            TrackerCorrectionOutcome.DefinitionNotFound => await CorrectAsync(run, Guid.CreateVersion7(), "changed"),
            TrackerCorrectionOutcome.CannotMove => await CorrectAsync(run, pod, "changed"),
            _ => await CorrectAsync(run, sensor, "changed", "done", readAsCompleted: false),
        };

        result.Outcome.Should().Be(refusal);
        var stored = await StoredAsync(run);
        stored.DefinitionId.Should().Be(sensor);
        stored.StartNotes.Should().Be("right arm");
        (await AuditedUpdatesAsync(run)).Should().BeEmpty();
        _broadcasts.Should().BeEmpty();
    }

    [Fact]
    public async Task ARunOfAnotherMode_IsRefused()
    {
        var run = await SeedRunAsync(await SeedDefinitionAsync("Sensor"), completed: true);
        var booked = await SeedDefinitionAsync("Sensor visit", mode: TrackerMode.Event);

        (await CorrectAsync(run, booked)).Outcome.Should().Be(TrackerCorrectionOutcome.CannotMove);
    }

    [Fact]
    public async Task ARunningRun_StaysWithItsTracker()
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var run = await SeedRunAsync(sensor, completed: false);

        var result = await CorrectAsync(run, await SeedDefinitionAsync("Sensor, left arm"), readAsCompleted: false);

        result.Outcome.Should().Be(TrackerCorrectionOutcome.CannotMove);
        (await StoredAsync(run)).DefinitionId.Should().Be(sensor);
    }
}
