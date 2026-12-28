using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Abstractions;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

/// <summary>
/// On PostgreSQL under the runtime role and Row Level Security, two writers starting a run of one
/// Duration tracker at once leave exactly one run going (<see cref="TrackerSuccession"/>), and a
/// completion that loses to another changes nothing. A run's start is announced once its unit has
/// committed, and not at all when the unit rolls back.
/// </summary>
[Trait("Category", "Integration")]
public class TrackerSuccessionPostgresTests(TrackerSuccessionPostgresTests.Database database)
    : IClassFixture<TrackerSuccessionPostgresTests.Database>
{
    // A writer the definition lock serialises waits this long for a partner that cannot arrive; it is part of the assertion, not a hang guard.
    private static readonly TimeSpan SerialisedWriterWaits = TimeSpan.FromMilliseconds(500);

    private static readonly DateTime Now = new(2026, 9, 10, 8, 0, 0, DateTimeKind.Utc);
    private const string OwnerId = "owner";

    public sealed class Database() : MigratedDatabase("tracker_succession");

    /// <summary>
    /// Holds each writer after it reads the running instances until the other has read them too, or
    /// a timeout passes. Unserialised writers therefore always both read before either writes; a
    /// writer holding the definition's lock waits out the timeout alone.
    /// </summary>
    private sealed class Rendezvous
    {
        private int _arrived;
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) == 2)
                _all.TrySetResult();
            return Task.WhenAny(_all.Task, Task.Delay(SerialisedWriterWaits));
        }
    }

    private sealed class MeetAfterReadRepository(NocturneDbContext context, Rendezvous rendezvous)
        : TrackerRepository(context.AsFactory(), timeProvider: TimeProvider.System)
    {
        public override async Task<IReadOnlyList<TrackerInstance>> GetActiveInstancesForDefinitionAsync(
            Guid definitionId, CancellationToken cancellationToken = default)
        {
            var running = await base.GetActiveInstancesForDefinitionAsync(definitionId, cancellationToken);
            await rendezvous.ArriveAsync();
            return running;
        }
    }

    private NocturneDbContext Context(Guid tenant) =>
        TestContexts.Context(database.AppConnectionString, tenant, npgsql: TestContexts.Retrying);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"succession-{tenant:N}", "tracker-succession-test");
        return tenant;
    }

    private async Task<TrackerDefinition> SeedDefinitionAsync(Guid tenant, TrackerMode mode, DateTime? runningSince)
    {
        var definition = new TrackerDefinitionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            CreatedBy = OwnerId,
            Name = "Infusion Site",
            Mode = mode,
            LifespanHours = mode == TrackerMode.Duration ? 72 : null,
        };
        await using var seed = Context(tenant);
        seed.TrackerDefinitions.Add(definition);
        if (runningSince is { } startedAt)
        {
            seed.TrackerInstances.Add(new TrackerInstanceEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                CreatedBy = OwnerId,
                DefinitionId = definition.Id,
                StartedAt = startedAt,
            });
        }
        await seed.SaveChangesAsync();
        return TrackerMapper.ToDomain(definition);
    }

    private static Task<TrackerSuccessionResult> StartAsync(
        TrackerRepository repository, TrackerDefinition definition, DateTime startedAt, DateTime? scheduledAt = null) =>
        TrackerSuccession.StartAsync(
            repository,
            Mock.Of<ISignalRBroadcastService>(),
            TimeProvider.System,
            NullLogger.Instance,
            definition,
            startedAt,
            completionNotes: null,
            completeTreatmentId: null,
            (tx, _, ct) => tx.StartInstanceAsync(
                definition.Id, OwnerId, startedAt: startedAt, scheduledAt: scheduledAt, cancellationToken: ct),
            CancellationToken.None);

    private async Task<List<TrackerInstanceEntity>> RunningAsync(Guid tenant, Guid definitionId)
    {
        await using var db = Context(tenant);
        return await db.TrackerInstances.AsNoTracking()
            .Where(i => i.DefinitionId == definitionId && i.CompletedAt == null)
            .ToListAsync();
    }

    [Fact]
    public async Task CompletingAnAlreadyCompletedInstance_ChangesNothingAndReportsTheLoss()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, Now.AddDays(-2));
        var instanceId = (await RunningAsync(tenant, definition.Id)).Single().Id;

        var wonChanges = new RecordingRecordChanges();
        var lostChanges = new RecordingRecordChanges();
        await using (var first = Context(tenant))
        {
            var won = await new TrackerRepository(first.AsFactory(), changes: wonChanges, timeProvider: TimeProvider.System).CompleteInstanceAsync(
                instanceId, CompletionReason.ReplacedEarly, "first", completedAt: Now.AddHours(-1));
            won.Should().NotBeNull();
            won!.CompletionReason.Should().Be(CompletionReason.ReplacedEarly);
        }

        await using (var second = Context(tenant))
        {
            var lost = await new TrackerRepository(second.AsFactory(), changes: lostChanges, timeProvider: TimeProvider.System).CompleteInstanceAsync(
                instanceId, CompletionReason.Failed, "second", "treatment", Now);
            lost.Should().BeNull();
        }

        await using var db = Context(tenant);
        var stored = await db.TrackerInstances.AsNoTracking().SingleAsync(i => i.Id == instanceId);
        stored.CompletionReason.Should().Be(CompletionReason.ReplacedEarly);
        stored.CompletionNotes.Should().Be("first");
        stored.CompleteTreatmentId.Should().BeNull();
        stored.CompletedAt.Should().Be(Now.AddHours(-1));
        wonChanges.Changes.Select(c => c.RecordType).Should().Equal(typeof(TrackerInstance));
        lostChanges.Batches.Should().BeEmpty();
    }

    [Fact]
    public async Task AStartIsAnnouncedOnceItsUnitHasCommitted()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, runningSince: null);
        var changes = new ReadAtPublishRecordChanges<int>(async () => (await RunningAsync(tenant, definition.Id)).Count);
        await using var db = Context(tenant);

        await StartAsync(new TrackerRepository(db.AsFactory(), changes: changes, timeProvider: TimeProvider.System), definition, Now);

        var published = changes.Published.Should().ContainSingle().Subject;
        published.Types.Should().Equal(typeof(TrackerInstance));
        published.Read.Should().Be(1, "the run is committed before it is announced");
    }

    [Fact]
    public async Task AStartWhoseUnitRollsBackIsNotAnnounced()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, runningSince: null);
        var changes = new RecordingRecordChanges();
        await using var db = Context(tenant);

        var start = () => new TrackerRepository(db.AsFactory(), changes: changes, timeProvider: TimeProvider.System).ExecuteUnderDefinitionLockAsync<bool>(
            definition.Id,
            async (tx, ct) =>
            {
                await tx.StartInstanceAsync(definition.Id, OwnerId, startedAt: Now, cancellationToken: ct);
                throw new InvalidOperationException("refused");
            },
            standsWithoutCheck: _ => false);

        await start.Should().ThrowAsync<InvalidOperationException>();
        changes.Batches.Should().BeEmpty();
        (await RunningAsync(tenant, definition.Id)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentStartsOfADurationTracker_LeaveExactlyOneRunningInstance(bool alreadyRunning)
    {
        var tenant = await SeedTenantAsync();
        for (var iteration = 0; iteration < 5; iteration++)
        {
            var definition = await SeedDefinitionAsync(
                tenant, TrackerMode.Duration, alreadyRunning ? Now.AddDays(-2) : null);
            var rendezvous = new Rendezvous();
            await using var first = Context(tenant);
            await using var second = Context(tenant);

            var results = await Task.WhenAll(
                Task.Run(() => StartAsync(new MeetAfterReadRepository(first, rendezvous), definition, Now)),
                Task.Run(() => StartAsync(new MeetAfterReadRepository(second, rendezvous), definition, Now)));

            results.Count(r => r.Outcome == TrackerSuccessionOutcome.Started).Should().Be(1);
            var running = await RunningAsync(tenant, definition.Id);
            running.Should().ContainSingle().Which.StartedAt.Should().Be(Now);
        }
    }

    [Fact]
    public async Task ConcurrentStartsOfAnEventTracker_BothStayRunning()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Event, runningSince: null);
        await using var first = Context(tenant);
        await using var second = Context(tenant);

        var results = await Task.WhenAll(
            Task.Run(() => StartAsync(new TrackerRepository(first.AsFactory(), timeProvider: TimeProvider.System), definition, Now, Now.AddDays(7))),
            Task.Run(() => StartAsync(new TrackerRepository(second.AsFactory(), timeProvider: TimeProvider.System), definition, Now, Now.AddDays(14))));

        results.Should().OnlyContain(r => r.Outcome == TrackerSuccessionOutcome.Started);
        (await RunningAsync(tenant, definition.Id)).Should().HaveCount(2);
    }

    private static Task<TrackerSuccessionResult> StartFromEventAsync(
        TrackerRepository repository, TrackerDefinition definition, DateTime startedAt, string eventId) =>
        TrackerSuccession.StartAsync(
            repository,
            Mock.Of<ISignalRBroadcastService>(),
            TimeProvider.System,
            NullLogger.Instance,
            definition,
            startedAt,
            completionNotes: "Auto-completed",
            completeTreatmentId: eventId,
            (tx, _, ct) => tx.StartInstanceAsync(
                definition.Id, OwnerId, startTreatmentId: eventId, startedAt: startedAt, cancellationToken: ct),
            CancellationToken.None);

    private static Task<TrackerStartRevert?> RevertAsync(
        TrackerRepository repository, TrackerDefinition definition, string eventId) =>
        repository.ExecuteUnderDefinitionLockAsync(
            definition.Id, (tx, ct) => tx.RevertStartAsync(definition.Id, eventId, cancellationToken: ct), revert => revert is null);

    [Fact]
    public async Task RevertingTheRunningRunsStart_DeletesItAndResumesTheRunItReplaced()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, Now.AddDays(-2));
        var replacedId = (await RunningAsync(tenant, definition.Id)).Single().Id;
        await using (var db = Context(tenant))
            await StartFromEventAsync(new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System), definition, Now, "change");

        TrackerStartRevert? revert;
        await using (var db = Context(tenant))
            revert = await RevertAsync(new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System), definition, "change");

        revert.Should().NotBeNull();
        revert!.Reopened.Should().ContainSingle().Which.Id.Should().Be(replacedId);
        var running = await RunningAsync(tenant, definition.Id);
        running.Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Id = replacedId,
            CompletedAt = (DateTime?)null,
            CompletionReason = (CompletionReason?)null,
            CompletionNotes = (string?)null,
            CompleteTreatmentId = (string?)null,
        });
        await using var check = Context(tenant);
        (await check.TrackerInstances.CountAsync(i => i.DefinitionId == definition.Id)).Should().Be(1);
    }

    [Fact]
    public async Task RevertingAStartALaterChangeReplaced_ChangesNothing()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, Now.AddDays(-2));
        await using (var db = Context(tenant))
        {
            var repository = new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System);
            await StartFromEventAsync(repository, definition, Now.AddDays(-1), "first");
            await StartFromEventAsync(repository, definition, Now, "second");
        }

        TrackerStartRevert? revert;
        await using (var db = Context(tenant))
            revert = await RevertAsync(new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System), definition, "first");

        revert.Should().BeNull();
        (await RunningAsync(tenant, definition.Id)).Should().ContainSingle().Which.StartTreatmentId.Should().Be("second");
        await using var check = Context(tenant);
        (await check.TrackerInstances.CountAsync(i => i.DefinitionId == definition.Id)).Should().Be(3);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(-5)]
    public async Task UndoingAnInferredStart_ThenStartingFromABetterRecord_MovesTheStartAndThePreviousEndTogether(int minutesLater)
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, Now.AddDays(-2));
        var replacedId = (await RunningAsync(tenant, definition.Id)).Single().Id;
        await using (var db = Context(tenant))
            await StartFromEventAsync(new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System), definition, Now, "inferred");
        var recordedAt = Now.AddMinutes(minutesLater);

        await using (var db = Context(tenant))
        {
            var repository = new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System);
            await RevertAsync(repository, definition, "inferred");
            (await StartFromEventAsync(repository, definition, recordedAt, "entry"))
                .Outcome.Should().Be(TrackerSuccessionOutcome.Started);
        }

        (await RunningAsync(tenant, definition.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            StartedAt = recordedAt,
            StartTreatmentId = "entry",
        });
        await using var check = Context(tenant);
        var replaced = await check.TrackerInstances.AsNoTracking().SingleAsync(i => i.Id == replacedId);
        replaced.CompletedAt.Should().Be(recordedAt);
        replaced.CompleteTreatmentId.Should().Be("entry");
        (await check.TrackerInstances.CountAsync(i => i.DefinitionId == definition.Id)).Should().Be(2);
    }

    [Fact]
    public async Task RunningStartedBy_FindsOnlyTheRunningRunsTheIdsStarted()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, Now.AddDays(-2));
        await using (var db = Context(tenant))
        {
            var repository = new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System);
            await StartFromEventAsync(repository, definition, Now.AddDays(-1), "replaced");
            await StartFromEventAsync(repository, definition, Now, "running");
        }

        await using var read = Context(tenant);
        var found = await new TrackerRepository(read.AsFactory(), timeProvider: TimeProvider.System).GetRunningStartedByAsync(["replaced", "running", "unknown"]);

        found.Should().ContainSingle().Which.Should().Match<TrackerInstance>(
            i => i.StartTreatmentId == "running" && i.Definition.Id == definition.Id);
    }

    /// <summary>
    /// The undone run was the tracker's first: nothing reopens, and a replayed change dated before
    /// it starts the tracker again, unless someone has since ended a run.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayAfterUndoingTheFirstRun_StartsTheTrackerUnlessARunEndedSince(bool endedSince)
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, runningSince: null);
        await using (var db = Context(tenant))
        {
            var repository = new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System);
            await StartFromEventAsync(repository, definition, Now, "inferred");
            await RevertAsync(repository, definition, "inferred");
            if (endedSince)
            {
                var ended = await repository.StartInstanceAsync(definition.Id, OwnerId, startedAt: Now.AddHours(1));
                await repository.CompleteInstanceAsync(ended.Id, CompletionReason.Completed, completedAt: Now.AddHours(2));
            }
        }

        TrackerSuccessionResult result;
        await using (var db = Context(tenant))
        {
            var repository = new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System);
            result = await TrackerSuccession.StartAsync(
                repository, Mock.Of<ISignalRBroadcastService>(), TimeProvider.System, NullLogger.Instance, definition, Now.AddMinutes(-10),
                completionNotes: null, completeTreatmentId: "recorded",
                (tx, _, ct) => tx.StartInstanceAsync(
                    definition.Id, OwnerId, startTreatmentId: "recorded", startedAt: Now.AddMinutes(-10), cancellationToken: ct),
                CancellationToken.None, replay: true);
        }

        result.Outcome.Should().Be(endedSince ? TrackerSuccessionOutcome.EndedSince : TrackerSuccessionOutcome.Started);
    }

    [Fact]
    public async Task ABackdatedRun_FeedsTheAlertEngineItsStartAndTheTimeItWasRecorded()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, runningSince: null);
        var clock = new FakeTimeProvider(Now);
        await using var db = Context(tenant);
        var repository = new TrackerRepository(db.AsFactory(), clock);

        await repository.StartInstanceAsync(definition.Id, OwnerId, startedAt: Now.AddDays(-3));
        var references = await repository.GetActiveTrackerReferencesAsync(new HashSet<Guid> { definition.Id }, Now);

        references[definition.Id].Should().Be(new ActiveTrackerReference(Now.AddDays(-3), Now, IsScheduled: false));
    }

    [Fact]
    public async Task ARunStartedNow_IsRecordedAtTheSameReadingAsItsStart()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, runningSince: null);
        await using var db = Context(tenant);
        var repository = new TrackerRepository(db.AsFactory(), new FakeTimeProvider(Now));

        var run = await repository.StartInstanceAsync(definition.Id, OwnerId);

        run.StartedAt.Should().Be(Now);
        run.RecordedAt.Should().Be(Now);
    }

    [Fact]
    public async Task AnEventRun_ReachesTheAlertEngineAsScheduled()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Event, runningSince: null);
        await using var db = Context(tenant);
        var repository = new TrackerRepository(db.AsFactory(), new FakeTimeProvider(Now));

        await repository.StartInstanceAsync(definition.Id, OwnerId, startedAt: Now, scheduledAt: Now.AddHours(2));
        var references = await repository.GetActiveTrackerReferencesAsync(new HashSet<Guid> { definition.Id }, Now);

        references[definition.Id].Should().Be(new ActiveTrackerReference(Now.AddHours(2), Now, IsScheduled: true));
    }

    [Fact]
    public async Task UpdatingADefinition_StoresItsModeAndReservoirRuleAndTheClocksTime()
    {
        var tenant = await SeedTenantAsync();
        await using var db = Context(tenant);
        var repository = new TrackerRepository(db.AsFactory(), new FakeTimeProvider(Now));
        var definition = await repository.CreateDefinitionAsync(TrackerDefinition.Restore(
            Guid.Empty, "Reservoir", TrackerCategory.Reservoir, TrackerMode.Duration, OwnerId, lifespanHours: 72));

        await repository.UpdateDefinitionAsync(TrackerDefinition.Restore(
            definition.Id, "Reservoir", TrackerCategory.Reservoir, TrackerMode.Event, OwnerId,
            lowReservoirUnits: 20, lowReservoirUrgency: NotificationUrgency.Hazard));

        var stored = await repository.GetDefinitionByIdAsync(definition.Id);
        stored!.Mode.Should().Be(TrackerMode.Event);
        stored.LowReservoirUnits.Should().Be(20);
        stored.LowReservoirUrgency.Should().Be(NotificationUrgency.Hazard);
        stored.CreatedAt.Should().Be(Now);
        stored.UpdatedAt.Should().Be(Now);
    }

    private static Task<IReadOnlyList<TrackerInstance>> ReopenAsync(
        TrackerRepository repository, TrackerDefinition definition, string eventId) =>
        repository.ExecuteUnderDefinitionLockAsync(
            definition.Id, (tx, ct) => tx.ReopenCompletedByAsync(definition.Id, [eventId], ct), reopened => reopened.Count == 0);

    [Fact]
    public async Task ReopeningAnEnd_ResumesTheRunItCompleted()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, Now.AddDays(-2));
        var endedId = (await RunningAsync(tenant, definition.Id)).Single().Id;
        await using (var db = Context(tenant))
            await new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System).CompleteInstanceAsync(
                endedId, CompletionReason.ReplacedEarly, "ended", "deactivated", Now);

        await using (var db = Context(tenant))
        {
            var repository = new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System);
            (await repository.GetDefinitionsCompletedByAsync(["deactivated", "unknown"]))
                .Should().Equal(definition.Id);
            (await ReopenAsync(repository, definition, "deactivated"))
                .Should().ContainSingle().Which.Id.Should().Be(endedId);
        }

        (await RunningAsync(tenant, definition.Id)).Should().ContainSingle().Which.Should().BeEquivalentTo(new
        {
            Id = endedId,
            CompletionReason = (CompletionReason?)null,
            CompletionNotes = (string?)null,
            CompleteTreatmentId = (string?)null,
        });
    }

    /// <summary>
    /// Once the next pod has started, the deactivation before it is history: undoing it would leave
    /// two runs going.
    /// </summary>
    [Fact]
    public async Task ReopeningAnEndALaterRunFollowed_ChangesNothing()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, TrackerMode.Duration, Now.AddDays(-2));
        var endedId = (await RunningAsync(tenant, definition.Id)).Single().Id;
        await using (var db = Context(tenant))
        {
            var repository = new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System);
            await repository.CompleteInstanceAsync(endedId, CompletionReason.ReplacedEarly, "ended", "deactivated", Now);
            await StartFromEventAsync(repository, definition, Now.AddMinutes(10), "activated");
            await repository.CompleteInstanceAsync(
                (await repository.GetActiveInstancesForDefinitionAsync(definition.Id)).Single().Id,
                CompletionReason.Completed, "ended", "next-deactivated", Now.AddHours(1));
        }

        await using (var db = Context(tenant))
            (await ReopenAsync(new TrackerRepository(db.AsFactory(), timeProvider: TimeProvider.System), definition, "deactivated")).Should().BeEmpty();

        (await RunningAsync(tenant, definition.Id)).Should().BeEmpty();
    }
}
