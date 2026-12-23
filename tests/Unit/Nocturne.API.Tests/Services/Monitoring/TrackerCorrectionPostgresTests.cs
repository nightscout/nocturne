using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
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
/// audited, and that it waits for the locks of both definitions.
/// </summary>
[Trait("Category", "Integration")]
public class TrackerCorrectionPostgresTests(TrackerCorrectionPostgresTests.Database database)
    : IClassFixture<TrackerCorrectionPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("tracker_correction");

    // How long a correction that must wait for a lock is given to prove that it does not finish.
    private static readonly TimeSpan BlockedFor = TimeSpan.FromMilliseconds(500);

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
            Id = Guid.CreateVersion7(), TenantId = _tenant, Name = name, Category = category, Mode = mode,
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
        Guid run, Guid definition, string? startNotes = "right arm", string? completionNotes = null)
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast.Setup(b => b.BroadcastTrackerUpdateAsync(It.IsAny<TrackerRealtimeAction>(), It.IsAny<TrackerInstanceDto>()))
            .Callback((TrackerRealtimeAction action, TrackerInstanceDto dto) => _broadcasts.Add((action, dto)))
            .Returns(Task.CompletedTask);
        await using var db = Context();
        var service = new TrackerService(
            new TrackerRepository(db.AsFactory(), TimeProvider.System),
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
        return await service.CorrectInstanceAsync(run, definition, startNotes, completionNotes, default);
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
    public async Task ARunningRun_MovesToATrackerThatIsNotRunning_AndKeepsWhenItWasRecorded()
    {
        var run = await SeedRunAsync(await SeedDefinitionAsync("Sensor"), completed: false);
        var leftArm = await SeedDefinitionAsync("Sensor, left arm");
        await SeedRunAsync(leftArm, completed: true);

        (await CorrectAsync(run, leftArm)).Outcome.Should().Be(TrackerCorrectionOutcome.Corrected);

        var stored = await StoredAsync(run);
        stored.DefinitionId.Should().Be(leftArm);
        stored.RecordedAt.Should().Be(Now.AddDays(-8));
    }

    [Fact]
    public async Task ARunningRun_KeepsItsOwnTracker_WhenOnlyItsNotesChange()
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var run = await SeedRunAsync(sensor, completed: false);

        (await CorrectAsync(run, sensor, "left arm")).Outcome.Should().Be(TrackerCorrectionOutcome.Corrected);

        (await StoredAsync(run)).StartNotes.Should().Be("left arm");
    }

    [Fact]
    public async Task ACompletedRun_MovesToATrackerThatIsRunning()
    {
        var run = await SeedRunAsync(await SeedDefinitionAsync("Sensor"), completed: true);
        var leftArm = await SeedDefinitionAsync("Sensor, left arm");
        await SeedRunAsync(leftArm, completed: false);

        (await CorrectAsync(run, leftArm)).Outcome.Should().Be(TrackerCorrectionOutcome.Corrected);
    }

    [Fact]
    public async Task ARunningEventRun_MovesToATrackerThatIsRunning()
    {
        var run = await SeedRunAsync(await SeedDefinitionAsync("Clinic", TrackerCategory.Appointment, TrackerMode.Event), completed: false);
        var eye = await SeedDefinitionAsync("Eye clinic", TrackerCategory.Appointment, TrackerMode.Event);
        await SeedRunAsync(eye, completed: false);

        (await CorrectAsync(run, eye)).Outcome.Should().Be(TrackerCorrectionOutcome.Corrected);
    }

    public static TheoryData<TrackerCorrectionOutcome> Refusals =>
    [
        TrackerCorrectionOutcome.NotFound,
        TrackerCorrectionOutcome.DefinitionNotFound,
        TrackerCorrectionOutcome.CannotMove,
        TrackerCorrectionOutcome.NotCompleted,
        TrackerCorrectionOutcome.AlreadyRunning,
    ];

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusedCorrection_ChangesNothing(TrackerCorrectionOutcome refusal)
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var run = await SeedRunAsync(sensor, completed: refusal == TrackerCorrectionOutcome.CannotMove);
        var running = await SeedDefinitionAsync("Sensor, left arm");
        await SeedRunAsync(running, completed: false);
        var pod = await SeedDefinitionAsync("Pod", TrackerCategory.Pod);

        var result = refusal switch
        {
            TrackerCorrectionOutcome.NotFound => await CorrectAsync(Guid.CreateVersion7(), sensor, "changed"),
            TrackerCorrectionOutcome.DefinitionNotFound => await CorrectAsync(run, Guid.CreateVersion7(), "changed"),
            TrackerCorrectionOutcome.CannotMove => await CorrectAsync(run, pod, "changed"),
            TrackerCorrectionOutcome.NotCompleted => await CorrectAsync(run, sensor, "changed", "done"),
            _ => await CorrectAsync(run, running, "changed"),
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACorrection_WaitsForAWriterOfEitherTracker(bool writerOfTheOneItLeaves)
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var leftArm = await SeedDefinitionAsync("Sensor, left arm");
        var run = await SeedRunAsync(sensor, completed: false);
        await using var db = Context();
        Task<TrackerCorrection>? correction = null;

        await new TrackerRepository(db.AsFactory(), TimeProvider.System).ExecuteUnderDefinitionLockAsync(
            writerOfTheOneItLeaves ? sensor : leftArm,
            async (tx, ct) =>
            {
                correction = Task.Run(() => CorrectAsync(run, leftArm), ct);
                await Task.WhenAny(correction, Task.Delay(BlockedFor, ct));
                correction.IsCompleted.Should().BeFalse("the writer holds the lock");
                if (!writerOfTheOneItLeaves)
                    await tx.StartInstanceAsync(leftArm, "member", cancellationToken: ct);
                return true;
            },
            standsWithoutCheck: _ => false);

        (await correction!).Outcome.Should().Be(writerOfTheOneItLeaves
            ? TrackerCorrectionOutcome.Corrected
            : TrackerCorrectionOutcome.AlreadyRunning);
    }

    [Fact]
    public async Task MovesThatCross_BothFinish()
    {
        var sensor = await SeedDefinitionAsync("Sensor");
        var leftArm = await SeedDefinitionAsync("Sensor, left arm");
        for (var i = 0; i < 10; i++)
        {
            var there = await SeedRunAsync(sensor, completed: true);
            var back = await SeedRunAsync(leftArm, completed: true);

            var results = await Task.WhenAll(
                Task.Run(() => CorrectAsync(there, leftArm)), Task.Run(() => CorrectAsync(back, sensor)));

            results.Should().OnlyContain(r => r.Outcome == TrackerCorrectionOutcome.Corrected);
        }
    }
}
