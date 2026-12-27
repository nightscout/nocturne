using System.Data.Common;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.SetupHub;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Monitoring;

/// <summary>
/// A tracker write whose commit reported failure, on PostgreSQL under the runtime role. The write is
/// judged by its transaction: one that landed is reported once and never runs again over a writer
/// that changed its rows since, and one that never landed runs again.
/// </summary>
[Trait("Category", "Integration")]
public class TrackerLostCommitPostgresTests(TrackerLostCommitPostgresTests.Database database)
    : IClassFixture<TrackerLostCommitPostgresTests.Database>
{
    private static readonly DateTime Now = new(2026, 9, 10, 8, 0, 0, DateTimeKind.Utc);
    private const string OwnerId = "owner";

    public sealed class Database() : MigratedDatabase("tracker_lost_commit");

    private sealed class BlindCommitCheck : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_xact_status", StringComparison.Ordinal))
            {
                command.CommandText = "SELECT false AS \"Value\"";
                command.Parameters.Clear();
            }

            return ValueTask.FromResult(result);
        }
    }

    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly Mock<IDeviceEventRepository> _deviceEvents = new();

    private Task WriteStartEventAsync(TrackerInstance started) =>
        new TrackerDeviceEventWriter(
                _deviceEvents.Object, Mock.Of<IPatientDeviceStamper>(), NullLogger<TrackerDeviceEventWriter>.Instance)
            .WriteAsync(TreatmentTypes.SensorStart, started.StartedAt, null, $"{started.Id}:start", CancellationToken.None);

    private void StartEventsWritten(Guid instance, Times times) =>
        _deviceEvents.Verify(
            d => d.CreateAsync(
                It.Is<DeviceEvent>(e => e.SyncIdentifier == $"{instance}:start"),
                It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            times);

    private NocturneDbContext Context(Guid tenant, params IInterceptor[] interceptors) =>
        TestContexts.Context(
            database.AppConnectionString, tenant, interceptors, o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)));

    private TrackerRepository Repository(Guid tenant, params IInterceptor[] interceptors) =>
        new(new SuppliedContextFactory(() => Context(tenant, interceptors)), timeProvider: TimeProvider.System);

    private async Task<Guid> SeedTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"lost-commit-{tenant:N}", "tracker-lost-commit-test");
        return tenant;
    }

    private async Task<TrackerDefinition> SeedDefinitionAsync(
        Guid tenant, string endEventTypes = "[]", Action<TrackerDefinitionEntity, NocturneDbContext>? withRows = null,
        TrackerMode mode = TrackerMode.Duration)
    {
        var definition = new TrackerDefinitionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            CreatedBy = OwnerId,
            Name = "Sensor",
            Mode = mode,
            LifespanHours = 240,
            EndEventTypes = endEventTypes,
            StartEventType = TreatmentTypes.SensorStart,
        };
        await using var seed = Context(tenant);
        seed.TrackerDefinitions.Add(definition);
        withRows?.Invoke(definition, seed);
        await seed.SaveChangesAsync();
        return TrackerMapper.ToDomain(definition);
    }

    private static TrackerInstanceEntity Run(Guid tenant, Guid definitionId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant,
        CreatedBy = OwnerId,
        DefinitionId = definitionId,
        StartedAt = Now.AddDays(-2),
    };

    private async Task<TrackerInstanceEntity> StoredRunAsync(Guid tenant, Guid id)
    {
        await using var db = Context(tenant);
        return await db.TrackerInstances.AsNoTracking().SingleAsync(i => i.Id == id);
    }

    private TrackerTriggerService Triggers(TrackerRepository repository)
    {
        var duplicates = new Mock<IDuplicateGroupReader>();
        duplicates
            .Setup(d => d.GetSurvivorsAsync(
                RecordType.DeviceEvent, It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RecordType _, IReadOnlyCollection<Guid> ids, CancellationToken _) =>
                ids.ToDictionary(id => id, _ => (IReadOnlyList<Guid>)[]));
        return new TrackerTriggerService(
            repository, duplicates.Object, _broadcast.Object, TimeProvider.System,
            NullLogger<TrackerTriggerService>.Instance);
    }

    private Task<TrackerSuccessionResult> StartAsync(
        TrackerRepository repository, TrackerDefinition definition, DateTime? at = null) =>
        TrackerSuccession.StartAsync(
            repository,
            _broadcast.Object,
            TimeProvider.System,
            NullLogger.Instance,
            definition,
            at ?? Now,
            completionNotes: null,
            completeTreatmentId: "change",
            (tx, _, ct) => tx.StartInstanceAsync(
                definition.Id, OwnerId, startTreatmentId: "change", startedAt: at ?? Now, cancellationToken: ct),
            CancellationToken.None,
            afterCommit: async result =>
            {
                await WriteStartEventAsync(result.Started!);
                return result;
            });

    private Task<TrackerSuccessionResult> StartEventAsync(
        TrackerRepository repository, TrackerDefinition definition, DateTime at, DateTime scheduledAt) =>
        TrackerSuccession.StartAsync(
            repository,
            _broadcast.Object,
            TimeProvider.System,
            NullLogger.Instance,
            definition,
            at,
            completionNotes: null,
            completeTreatmentId: null,
            (tx, _, ct) => tx.StartInstanceAsync(
                definition.Id, OwnerId, startedAt: at, scheduledAt: scheduledAt, cancellationToken: ct),
            CancellationToken.None,
            alreadyStarted: TrackerService.IsSameEventStart(startTreatmentId: null, scheduledAt),
            afterCommit: async result =>
            {
                await WriteStartEventAsync(result.Started!);
                return result;
            });

    private async Task<int> RunCountAsync(Guid tenant, Guid definitionId)
    {
        await using var db = Context(tenant);
        return await db.TrackerInstances.AsNoTracking().CountAsync(i => i.DefinitionId == definitionId);
    }

    private async Task<int> DefinitionCountAsync(Guid tenant)
    {
        await using var db = Context(tenant);
        return await db.TrackerDefinitions.AsNoTracking().CountAsync();
    }

    private DeviceSetupService DeviceSetup(Guid tenant, params IInterceptor[] interceptors)
    {
        var factory = new SuppliedContextFactory(() => Context(tenant, interceptors));
        var trackers = new TrackerRepository(factory, timeProvider: TimeProvider.System);
        var ruleSync = new Mock<ITrackerAlertRuleSyncService>();
        ruleSync.Setup(s => s.DeleteRulesAsync(It.IsAny<DbUnitOfWork>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedTrackerRules(tenant, [], 0));
        return new DeviceSetupService(
            factory,
            new ConnectorConfigurationRepository(factory, time: TimeProvider.System),
            new PatientDeviceRepository(factory, NullLogger<PatientDeviceRepository>.Instance, time: TimeProvider.System),
            new PatientInsulinRepository(factory, NullLogger<PatientInsulinRepository>.Instance, time: TimeProvider.System),
            new PatientRecordRepository(factory, NullLogger<PatientRecordRepository>.Instance),
            Mock.Of<IPatientDeviceHistory>(),
            DeviceDateClockDoubles.Utc(),
            trackers,
            trackers,
            ruleSync.Object,
            Mock.Of<ITherapySettingsResolver>(),
            new ConsumableTrackerWriter(
                Mock.Of<IDeviceEventRepository>(), Mock.Of<ITrackerAlertRuleSyncService>(), Rearms.Unannounced(),
                Mock.Of<IDeviceEventReactor>(), _broadcast.Object, TimeProvider.System,
                NullLogger<ConsumableTrackerWriter>.Instance),
            TimeProvider.System,
            NullLogger<DeviceSetupService>.Instance);
    }

    private async Task<Guid> SeedSensorOfferAsync()
    {
        var tenant = await SeedTenantAsync();
        await DeviceSetup(tenant).ConfirmDeviceAsync("dexcom-g7", algorithm: null, CancellationToken.None);
        return tenant;
    }

    private void BroadcastsOf(TrackerRealtimeAction action, Guid instance, Times times) =>
        _broadcast.Verify(
            b => b.BroadcastTrackerUpdateAsync(action, It.Is<TrackerInstanceDto>(dto => dto.Id == instance)), times);

    [Theory]
    [InlineData(TransactionFault.AfterCommit)]
    [InlineData(TransactionFault.BeforeCommit)]
    public async Task A_completion_outside_a_unit_is_answered_as_completed_once(TransactionFault when)
    {
        var tenant = await SeedTenantAsync();
        TrackerInstanceEntity run = null!;
        await SeedDefinitionAsync(tenant, withRows: (definition, db) => db.TrackerInstances.Add(run = Run(tenant, definition.Id)));
        var fault = new FirstTransactionFault(when);

        var completed = await Repository(tenant, fault).CompleteInstanceAsync(run.Id, CompletionReason.Failed, "fell off", null, Now);

        fault.Fired.Should().BeTrue();
        completed.Should().NotBeNull("the answer decides whether the completion's device event is written");
        (await StoredRunAsync(tenant, run.Id)).CompletedAt.Should().Be(Now);
    }

    [Fact]
    public async Task A_start_that_committed_is_not_started_again_after_a_revert_removed_its_run()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, () =>
            Repository(tenant).ExecuteUnderDefinitionLockAsync(
                definition.Id, (tx, ct) => tx.RevertStartAsync(definition.Id, "change", cancellationToken: ct), revert => revert is null));

        var result = await StartAsync(Repository(tenant, fault), definition);

        fault.Fired.Should().BeTrue();
        result.Outcome.Should().Be(TrackerSuccessionOutcome.Started);
        (await RunCountAsync(tenant, definition.Id)).Should().Be(0, "the revert stands");
    }

    [Fact]
    public async Task An_end_that_committed_is_not_ended_again_after_a_reopen_resumed_its_run()
    {
        var tenant = await SeedTenantAsync();
        var runId = Guid.Empty;
        var definition = await SeedDefinitionAsync(tenant, """["Sensor Stop"]""", (d, db) =>
        {
            var run = Run(tenant, d.Id);
            runId = run.Id;
            db.TrackerInstances.Add(run);
        });
        var stop = new DeviceEvent { Id = Guid.CreateVersion7(), Timestamp = Now, EventType = DeviceEventType.SensorStop };
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, () =>
            Repository(tenant).ExecuteUnderDefinitionLockAsync(
                definition.Id,
                (tx, ct) => tx.ReopenCompletedByAsync(definition.Id, [stop.Id.ToString()], ct),
                reopened => reopened.Count == 0));

        await Triggers(Repository(tenant, fault)).OnCreatedAsync([stop]);

        fault.Fired.Should().BeTrue();
        (await StoredRunAsync(tenant, runId)).CompletedAt.Should().BeNull("the reopen stands");
        BroadcastsOf(TrackerRealtimeAction.Complete, runId, Times.Once());
    }

    [Fact]
    public async Task A_reopen_that_committed_is_reported_although_a_later_end_landed_before_the_check()
    {
        var tenant = await SeedTenantAsync();
        var stop = new DeviceEvent { Id = Guid.CreateVersion7(), Timestamp = Now, EventType = DeviceEventType.SensorStop };
        var runId = Guid.Empty;
        await SeedDefinitionAsync(tenant, withRows: (d, db) =>
        {
            var run = Run(tenant, d.Id);
            run.CompletedAt = Now;
            run.CompletionReason = CompletionReason.Completed;
            run.CompleteTreatmentId = stop.Id.ToString();
            runId = run.Id;
            db.TrackerInstances.Add(run);
        });
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, () =>
            Repository(tenant).CompleteInstanceAsync(
                runId, CompletionReason.Completed, completeTreatmentId: "later-stop", completedAt: Now.AddHours(1)));

        await Triggers(Repository(tenant, fault)).OnDeletedAsync([stop]);

        fault.Fired.Should().BeTrue();
        BroadcastsOf(TrackerRealtimeAction.Reopen, runId, Times.Once());
        (await StoredRunAsync(tenant, runId)).CompleteTreatmentId.Should().Be("later-stop", "the later end stands");
    }

    [Fact]
    public async Task A_device_tracker_that_committed_is_not_created_again_after_its_definition_was_deleted()
    {
        var tenant = await SeedTenantAsync();
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit, async () =>
        {
            var deleting = Repository(tenant);
            foreach (var definition in await deleting.GetAllDefinitionsAsync())
                await deleting.DeleteDefinitionAsync(definition.Id);
        });
        var repository = Repository(tenant, fault);
        var provisioner = new DeviceTrackerProvisioner(
            repository,
            repository,
            new ConsumableTrackerWriter(
                Mock.Of<IDeviceEventRepository>(), Mock.Of<ITrackerAlertRuleSyncService>(), Rearms.Unannounced(),
                Mock.Of<IDeviceEventReactor>(), _broadcast.Object, TimeProvider.System,
                NullLogger<ConsumableTrackerWriter>.Instance),
            NullLogger<DeviceTrackerProvisioner>.Instance);

        var created = await provisioner.ProvisionAsync(
            new PatientDevice { CatalogId = "dexcom-g7", DeviceCategory = DeviceCategory.CGM }, OwnerId);

        fault.Fired.Should().BeTrue();
        created.Should().Be(1);
        (await DefinitionCountAsync(tenant)).Should().Be(0, "the delete stands");
    }

    [Fact]
    public async Task An_event_start_that_committed_is_reported_as_started_when_the_commit_check_cannot_see_it()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, mode: TrackerMode.Event);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);

        var result = await StartEventAsync(
            Repository(tenant, fault, new BlindCommitCheck()), definition, Now.AddTicks(7), Now.AddDays(3).AddTicks(7));

        fault.Fired.Should().BeTrue();
        result.Outcome.Should().Be(TrackerSuccessionOutcome.StartedEarlier);
        result.Started.Should().NotBeNull();
        var started = result.Started!;
        (await RunCountAsync(tenant, definition.Id)).Should().Be(1);
        (await StoredRunAsync(tenant, started.Id)).DefinitionId.Should().Be(definition.Id);
        StartEventsWritten(started.Id, Times.Once());
        BroadcastsOf(TrackerRealtimeAction.Create, started.Id, Times.Once());
    }

    [Fact]
    public async Task A_duration_start_that_committed_is_reported_as_started_when_the_commit_check_cannot_see_it()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant);
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);

        var result = await StartAsync(Repository(tenant, fault, new BlindCommitCheck()), definition);

        fault.Fired.Should().BeTrue();
        result.Outcome.Should().Be(TrackerSuccessionOutcome.StartedEarlier);
        result.Started.Should().NotBeNull();
        var started = result.Started!;
        (await RunCountAsync(tenant, definition.Id)).Should().Be(1);
        StartEventsWritten(started.Id, Times.Once());
        BroadcastsOf(TrackerRealtimeAction.Create, started.Id, Times.Once());
    }

    [Fact]
    public async Task A_duration_start_that_replaced_a_run_and_committed_reports_the_run_it_completed()
    {
        var tenant = await SeedTenantAsync();
        var replacedId = Guid.Empty;
        var definition = await SeedDefinitionAsync(tenant, withRows: (d, db) =>
        {
            var run = Run(tenant, d.Id);
            replacedId = run.Id;
            db.TrackerInstances.Add(run);
        });
        var fault = new FirstTransactionFault(TransactionFault.AfterCommit);

        var result = await StartAsync(Repository(tenant, fault, new BlindCommitCheck()), definition);

        result.Outcome.Should().Be(TrackerSuccessionOutcome.StartedEarlier);
        result.Completed.Should().ContainSingle().Which.Id.Should().Be(replacedId);
        BroadcastsOf(TrackerRealtimeAction.Complete, replacedId, Times.Once());
        BroadcastsOf(TrackerRealtimeAction.Create, result.Started!.Id, Times.Once());
    }

    [Fact]
    public async Task A_start_a_newer_run_blocks_reports_no_started_run()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, withRows: (d, db) =>
        {
            var newer = Run(tenant, d.Id);
            newer.StartedAt = Now.AddHours(1);
            db.TrackerInstances.Add(newer);
        });

        var result = await StartAsync(Repository(tenant), definition);

        result.Outcome.Should().Be(TrackerSuccessionOutcome.NewerRunning);
        result.Started.Should().BeNull();
        (await RunCountAsync(tenant, definition.Id)).Should().Be(1);
        _deviceEvents.Verify(
            d => d.CreateAsync(It.IsAny<DeviceEvent>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _broadcast.Verify(
            b => b.BroadcastTrackerUpdateAsync(TrackerRealtimeAction.Create, It.IsAny<TrackerInstanceDto>()), Times.Never);
    }

    [Fact]
    public async Task Two_distinct_event_starts_of_one_definition_both_start()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant, mode: TrackerMode.Event);
        var repository = Repository(tenant);

        var first = await StartEventAsync(repository, definition, Now, Now.AddDays(3));
        var sameTimeOtherBooking = await StartEventAsync(repository, definition, Now, Now.AddDays(4));
        var laterStart = await StartEventAsync(repository, definition, Now.AddMinutes(1), Now.AddDays(3));

        new[] { first, sameTimeOtherBooking, laterStart }
            .Should().OnlyContain(r => r.Outcome == TrackerSuccessionOutcome.Started);
        (await RunCountAsync(tenant, definition.Id)).Should().Be(3);
    }

    [Fact]
    public async Task A_start_whose_commit_never_landed_starts_its_run()
    {
        var tenant = await SeedTenantAsync();
        var definition = await SeedDefinitionAsync(tenant);
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        var result = await StartAsync(Repository(tenant, fault), definition);

        fault.Fired.Should().BeTrue();
        result.Outcome.Should().Be(TrackerSuccessionOutcome.Started);
        (await RunCountAsync(tenant, definition.Id)).Should().Be(1);
    }

    [Fact]
    public async Task A_start_that_lost_a_completion_and_never_landed_runs_again()
    {
        var tenant = await SeedTenantAsync();
        var (newer, older) = (Guid.Empty, Guid.Empty);
        var definition = await SeedDefinitionAsync(tenant, withRows: (d, db) =>
        {
            var newerRun = Run(tenant, d.Id);
            newerRun.StartedAt = Now.AddDays(-1);
            var olderRun = Run(tenant, d.Id);
            (newer, older) = (newerRun.Id, olderRun.Id);
            db.TrackerInstances.AddRange(newerRun, olderRun);
        });
        var completesOlder = new BeforeStatement(BeforeStatement.UpdateOf("tracker_instances"), 1, () =>
            Repository(tenant).CompleteInstanceAsync(
                older, CompletionReason.Completed, completeTreatmentId: "manual", completedAt: Now.AddHours(-1)));
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        var result = await StartAsync(Repository(tenant, completesOlder, fault), definition);

        completesOlder.Fired.Should().Be(1);
        fault.Fired.Should().BeTrue();
        result.Outcome.Should().Be(TrackerSuccessionOutcome.Started);
        (await StoredRunAsync(tenant, newer)).CompletedAt.Should().Be(Now, "the replay completed it");
        BroadcastsOf(TrackerRealtimeAction.Complete, newer, Times.Once());
    }

    [Fact]
    public async Task A_start_finer_than_the_store_keeps_finds_the_run_it_started()
    {
        var tenant = await SeedTenantAsync();
        var runId = Guid.Empty;
        var definition = await SeedDefinitionAsync(tenant, withRows: (d, db) =>
        {
            var run = Run(tenant, d.Id);
            run.StartedAt = Now;
            runId = run.Id;
            db.TrackerInstances.Add(run);
        });

        var result = await StartAsync(Repository(tenant), definition, at: Now.AddTicks(5));

        result.Outcome.Should().Be(TrackerSuccessionOutcome.NewerRunning);
        (await StoredRunAsync(tenant, runId)).CompletedAt.Should().BeNull();
        (await RunCountAsync(tenant, definition.Id)).Should().Be(1);
    }

    [Fact]
    public async Task An_end_whose_commit_never_landed_ends_its_run()
    {
        var tenant = await SeedTenantAsync();
        var runId = Guid.Empty;
        await SeedDefinitionAsync(tenant, """["Sensor Stop"]""", (d, db) =>
        {
            var run = Run(tenant, d.Id);
            runId = run.Id;
            db.TrackerInstances.Add(run);
        });
        var stop = new DeviceEvent { Id = Guid.CreateVersion7(), Timestamp = Now, EventType = DeviceEventType.SensorStop };
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        await Triggers(Repository(tenant, fault)).OnCreatedAsync([stop]);

        fault.Fired.Should().BeTrue();
        (await StoredRunAsync(tenant, runId)).CompletedAt.Should().Be(Now);
    }

    [Fact]
    public async Task A_revert_whose_commit_never_landed_removes_the_run()
    {
        var tenant = await SeedTenantAsync();
        var change = new DeviceEvent { Id = Guid.CreateVersion7(), Timestamp = Now, EventType = DeviceEventType.SensorStart };
        var definition = await SeedDefinitionAsync(tenant, withRows: (d, db) =>
        {
            var run = Run(tenant, d.Id);
            run.StartTreatmentId = change.Id.ToString();
            db.TrackerInstances.Add(run);
        });
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        await Triggers(Repository(tenant, fault)).OnDeletedAsync([change]);

        fault.Fired.Should().BeTrue();
        (await RunCountAsync(tenant, definition.Id)).Should().Be(0);
    }

    [Fact]
    public async Task A_reopen_whose_commit_never_landed_resumes_the_run()
    {
        var tenant = await SeedTenantAsync();
        var stop = new DeviceEvent { Id = Guid.CreateVersion7(), Timestamp = Now, EventType = DeviceEventType.SensorStop };
        var runId = Guid.Empty;
        await SeedDefinitionAsync(tenant, withRows: (d, db) =>
        {
            var run = Run(tenant, d.Id);
            run.CompletedAt = Now;
            run.CompletionReason = CompletionReason.Completed;
            run.CompleteTreatmentId = stop.Id.ToString();
            runId = run.Id;
            db.TrackerInstances.Add(run);
        });
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        await Triggers(Repository(tenant, fault)).OnDeletedAsync([stop]);

        fault.Fired.Should().BeTrue();
        (await StoredRunAsync(tenant, runId)).CompletedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_setup_tracker_whose_commit_never_landed_is_added()
    {
        var tenant = await SeedSensorOfferAsync();
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        await DeviceSetup(tenant, fault).AddTrackerAsync(
            TrackerOfferKind.Sensor, "Dexcom G7 sensor", OwnerId, CancellationToken.None);

        fault.Fired.Should().BeTrue();
        (await DefinitionCountAsync(tenant)).Should().Be(1);
    }

    [Fact]
    public async Task A_setup_tracker_removal_whose_commit_never_landed_removes_it()
    {
        var tenant = await SeedSensorOfferAsync();
        await DeviceSetup(tenant).AddTrackerAsync(
            TrackerOfferKind.Sensor, "Dexcom G7 sensor", OwnerId, CancellationToken.None);
        var fault = new FirstTransactionFault(TransactionFault.BeforeCommit);

        await DeviceSetup(tenant, fault).RemoveTrackerAsync(TrackerOfferKind.Sensor, CancellationToken.None);

        fault.Fired.Should().BeTrue();
        (await DefinitionCountAsync(tenant)).Should().Be(0);
    }
}
