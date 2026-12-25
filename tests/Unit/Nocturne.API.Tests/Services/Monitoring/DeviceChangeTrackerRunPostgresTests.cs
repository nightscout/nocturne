using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Monitoring;

/// <summary>
/// One reservoir change that CareLink's readings infer and a person enters is one run of the insulin tracker,
/// started by the entry, whichever way the two records meet.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DeviceChangeTrackerRunPostgresTests(DeviceChangeTrackerRunPostgresTests.Database database)
    : IClassFixture<DeviceChangeTrackerRunPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("device_change_runs");

    /// <summary>Whole seconds, which the store keeps as they are.</summary>
    private static readonly DateTime ChangedAt = new(DateTime.UtcNow.AddHours(-6).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private static readonly DateTime PreviousStart = ChangedAt.AddDays(-3);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly List<(TrackerRealtimeAction Action, Guid Run)> _broadcasts = [];
    private NocturneDbContext _context = null!;
    private INocturneDbContextFactory _contexts = null!;
    private Guid _definition;

    public async Task InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(_tenant, $"change-{_tenant:N}", "device-change-run-test");
        }

        _context = TestContexts.Context(database.AppConnectionString, _tenant, npgsql: TestContexts.Retrying);
        _contexts = _context.AsFactory();
        _broadcast.Setup(b => b.BroadcastTrackerUpdateAsync(It.IsAny<TrackerRealtimeAction>(), It.IsAny<TrackerInstanceDto>()))
            .Callback((TrackerRealtimeAction action, TrackerInstanceDto run) => _broadcasts.Add((action, run.Id)))
            .Returns(Task.CompletedTask);

        var definition = new TrackerDefinitionEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            CreatedBy = "owner",
            Name = "Insulin",
            LifespanHours = 72,
            Mode = TrackerMode.Duration,
            TriggerEventTypes = """["Insulin Change","Reservoir Change"]""",
            StartEventType = "Insulin Change",
        };
        _definition = definition.Id;
        _context.TrackerDefinitions.Add(definition);
        _context.TrackerInstances.Add(new TrackerInstanceEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            CreatedBy = "owner",
            DefinitionId = _definition,
            StartedAt = PreviousStart,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    public async Task DisposeAsync() => await _context.DisposeAsync();

    private TrackerRepository Trackers() => new(_contexts, timeProvider: TimeProvider.System);

    private TrackerTriggerService Trigger(ITrackerRepository? trackers = null, IDuplicateGroupReader? groups = null) =>
        new(trackers ?? Trackers(), groups ?? new DuplicateGroupReader(_contexts), _broadcast.Object, TimeProvider.System,
            NullLogger<TrackerTriggerService>.Instance);

    /// <summary>Stores <paramref name="entry"/> in a group of its own, as linking that missed its copies leaves it.</summary>
    private async Task<DeviceEvent> ApartAsync(DeviceEvent entry, bool reacts = false)
    {
        var stored = await Events(linked: false, reacts).CreateAsync(entry, WriteOrigin.Live);
        await LinkApartAsync(stored);
        return stored;
    }

    private async Task LinkApartAsync(DeviceEvent stored)
    {
        await using var db = await _contexts.CreateAsync();
        db.LinkedRecords.Add(new LinkedRecordEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _tenant,
            CanonicalId = Guid.CreateVersion7(),
            RecordType = "deviceevent",
            RecordId = stored.Id,
            SourceTimestamp = stored.Mills,
            DataSource = stored.DataSource ?? DeduplicationInput.UnknownDataSource,
            IsPrimary = true,
        });
        await db.SaveChangesAsync();
    }

    private async Task MergeAsync() =>
        (await DeduplicationModules.Reconciler(_contexts, reactor: Trigger()).MergeAllAsync(RecordType.DeviceEvent, default))
            .Should().Be(1);

    /// <param name="linked">Whether a written event joins its duplicate group at once.</param>
    /// <param name="reacts">Whether the trackers hear of a write.</param>
    private DeviceEventRepository Events(bool linked = true, bool reacts = true) =>
        new(_contexts, linked ? DeduplicationModules.Linker(_contexts) : Mock.Of<IDuplicateLinker>(), new TestAuditActor(),
            NullLogger<DeviceEventRepository>.Instance, reactor: reacts ? Trigger() : null);

    private static DeviceEvent Inferred(DateTime? at = null) => new()
    {
        Timestamp = at ?? ChangedAt,
        EventType = DeviceEventType.ReservoirChange,
        DataSource = DataSources.CareLinkConnector,
        SyncIdentifier = $"carelink-{Guid.NewGuid()}",
        IsInferred = true,
        LatestPossibleMills = (at ?? ChangedAt).AddMinutes(40).ToMills(),
    };

    private static DeviceEvent Entry(int minutesAfter, string? source = null) => new()
    {
        Timestamp = ChangedAt.AddMinutes(minutesAfter),
        EventType = DeviceEventType.InsulinChange,
        DataSource = source,
    };

    private sealed record Run(DateTime StartedAt, DateTime? CompletedAt, string? StartedBy);

    private async Task<List<Run>> RunsAsync()
    {
        await using var db = await _contexts.CreateAsync();
        return await db.TrackerInstances.AsNoTracking().Where(i => i.DefinitionId == _definition)
            .OrderBy(i => i.StartedAt).Select(i => new Run(i.StartedAt, i.CompletedAt, i.StartTreatmentId)).ToListAsync();
    }

    /// <summary>The previous run up to the change, and the run <paramref name="startedBy"/> began at it.</summary>
    private async Task OneRunSinceAsync(DateTime at, Guid? startedBy) =>
        (await RunsAsync()).Should().Equal(
            new Run(PreviousStart, at, null),
            new Run(at, null, startedBy?.ToString()));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_merge_moves_the_run_an_inferred_copy_started_to_the_entry(bool fullRun)
    {
        var inferred = await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        await OneRunSinceAsync(inferred.Timestamp, inferred.Id);
        var entry = await ApartAsync(Entry(20));
        if (!fullRun)
        {
            await using var db = await _contexts.CreateAsync();
            await db.LinkedRecords.ExecuteUpdateAsync(s => s.SetProperty(l => l.SysCreatedAt, DateTime.UtcNow.AddMinutes(-10)));
        }

        var reconciler = DeduplicationModules.Reconciler(_contexts, reactor: Trigger());
        if (fullRun)
            (await reconciler.MergeAllAsync(RecordType.DeviceEvent, default)).Should().Be(1);
        else
            (await reconciler.ReconcileNewLinksAsync(100, 1, null)).GroupsMerged.Should().Be(1);

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_imported_entry_takes_the_run_of_the_inferred_copy_it_outranks(bool batch)
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);

        var entry = batch
            ? (await Events().BulkCreateAsync([Entry(20)], WriteOrigin.Backfill)).Single()
            : await Events().CreateAsync(Entry(20), WriteOrigin.Backfill);

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    [Fact]
    public async Task A_merge_or_an_import_of_a_change_no_run_follows_starts_none()
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Backfill);
        await Events().CreateAsync(Entry(20), WriteOrigin.Backfill);
        await Events().CreateAsync(Inferred(ChangedAt.AddDays(1)), WriteOrigin.Backfill);
        await ApartAsync(Entry(20 + 1440));

        (await DeduplicationModules.Reconciler(_contexts, reactor: Trigger()).MergeAllAsync(RecordType.DeviceEvent, default))
            .Should().Be(1);

        (await RunsAsync()).Should().Equal(new Run(PreviousStart, null, null));
    }

    [Fact]
    public async Task The_repick_of_a_group_a_relay_leads_moves_its_run_to_the_devices_own_record()
    {
        var own = await Events(reacts: false).CreateAsync(Entry(2, DataSources.MyLifeConnector), WriteOrigin.Live);
        var relayed = await Events(reacts: false).CreateAsync(
            Entry(0, DuplicateMatching.RelaysOf(RecordType.DeviceEvent).First()), WriteOrigin.Live);
        await using (var db = await _contexts.CreateAsync())
            await db.LinkedRecords.ExecuteUpdateAsync(s => s.SetProperty(l => l.IsPrimary, l => l.RecordId == relayed.Id));
        await Trigger().OnCreatedAsync([relayed]);
        await OneRunSinceAsync(relayed.Timestamp, relayed.Id);

        var slice = await DeduplicationModules.Reconciler(_contexts, reactor: Trigger()).RepickRelayPrimariesAsync(null);

        slice.Next.Should().BeNull();
        await OneRunSinceAsync(own.Timestamp, own.Id);
    }

    [Theory]
    [InlineData(20, true)]
    [InlineData(20, false)]
    [InlineData(-20, true)]
    [InlineData(-20, false)]
    public async Task A_merge_leaves_one_run_when_both_records_had_started_one(int minutesAfter, bool entryFirst)
    {
        DeviceEvent entry = null!;
        if (entryFirst)
            entry = await ApartAsync(Entry(minutesAfter), reacts: true);
        await ApartAsync(Inferred(), reacts: true);
        if (!entryFirst)
            entry = await ApartAsync(Entry(minutesAfter), reacts: true);

        await MergeAsync();

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
        await Trigger().OnDeletedAsync([entry]);
        (await RunsAsync()).Should().Equal(new Run(PreviousStart, null, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_start_notes_a_person_gave_a_copys_run_go_to_the_run_that_takes_its_place(bool merged)
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var copysRun = (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single().Id;
        await Trackers().CorrectInstanceAsync(copysRun, _definition, null, _definition, "left arm", null);

        if (merged)
        {
            await ApartAsync(Entry(20));
            await MergeAsync();
        }
        else
            await Events().CreateAsync(Entry(20), WriteOrigin.Live);

        var running = (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single();
        running.Id.Should().NotBe(copysRun);
        running.StartNotes.Should().Be("left arm");
    }

    [Fact]
    public async Task A_merge_leaves_an_ended_run_that_a_person_moved_to_another_tracker()
    {
        var inferred = await ApartAsync(Inferred(), reacts: true);
        var entry = await ApartAsync(Entry(20), reacts: true);
        var other = Guid.CreateVersion7();
        await using (var db = await _contexts.CreateAsync())
        {
            db.TrackerDefinitions.Add(new TrackerDefinitionEntity { Id = other, TenantId = _tenant, CreatedBy = "owner", Name = "Other" });
            await db.SaveChangesAsync();
        }
        var copysRun = (await Trackers().GetStartedByAsync([inferred.Id.ToString()])).Single();
        (await Trackers().CorrectInstanceAsync(copysRun.Id, _definition, copysRun.CompletedAt, other, "mine", null)).Should().NotBeNull();

        await MergeAsync();

        (await Trackers().GetInstanceByIdAsync(copysRun.Id))!.DefinitionId.Should().Be(other);
        (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Should().ContainSingle()
            .Which.StartTreatmentId.Should().Be(entry.Id.ToString());
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(-20, true)]
    public async Task A_merge_with_a_manual_start_leaves_the_run_the_person_started(int minutesAfter, bool manualFirst)
    {
        var at = ChangedAt.AddMinutes(minutesAfter);
        if (!manualFirst)
            await ApartAsync(Inferred(), reacts: true);
        var manual = (await Service(linked: false).StartInstanceAsync(_definition, "owner", null, null, at, null, null, default)).Started!;
        await using (var db = await _contexts.CreateAsync())
            await LinkApartAsync(DeviceEventMapper.ToDomainModel(
                await db.DeviceEvents.SingleAsync(e => e.SyncIdentifier == TrackerDeviceEventWriter.StartKey(manual.Id))));
        if (manualFirst)
            await ApartAsync(Inferred(), reacts: true);
        _broadcasts.Clear();

        await MergeAsync();

        await OneRunSinceAsync(at, startedBy: null);
        (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Should().ContainSingle().Which.Id.Should().Be(manual.Id);
        _broadcasts.Select(b => b.Action).Should().Equal(
            TrackerRealtimeAction.Delete, manualFirst ? TrackerRealtimeAction.Reopen : TrackerRealtimeAction.Complete);
    }

    [Fact]
    public async Task An_entry_that_now_stands_for_two_copies_takes_back_the_run_of_each()
    {
        var first = await ApartAsync(Inferred(), reacts: true);
        var second = await ApartAsync(Inferred(ChangedAt.AddMinutes(5)), reacts: true);
        var entry = await ApartAsync(Entry(20), reacts: true);
        await using (var db = await _contexts.CreateAsync())
        {
            var group = Guid.CreateVersion7();
            await db.LinkedRecords.ExecuteUpdateAsync(s => s
                .SetProperty(l => l.CanonicalId, group).SetProperty(l => l.IsPrimary, l => l.RecordId == entry.Id));
        }

        (await Trigger().GetReactedAsync([first.Id, second.Id])).Should().BeEquivalentTo([first.Id, second.Id]);
        await Trigger().OnRepickedAsync([entry]);

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    [Fact]
    public async Task A_merge_leaves_a_copys_run_that_a_later_change_ended()
    {
        var inferred = await ApartAsync(Inferred(), reacts: true);
        var next = await ApartAsync(Entry(3 * 1440), reacts: true);
        await ApartAsync(Entry(20));

        await MergeAsync();

        (await RunsAsync()).Should().Equal(
            new Run(PreviousStart, inferred.Timestamp, null),
            new Run(inferred.Timestamp, next.Timestamp, inferred.Id.ToString()),
            new Run(next.Timestamp, null, next.Id.ToString()));
    }

    private TrackerService Service(bool linked = true) =>
        new(Trackers(), _broadcast.Object, Mock.Of<ITrackerAlertRuleSyncService>(), Mock.Of<IAlertRepository>(),
            new SettableTenantAccessor(), Mock.Of<IAlertAcknowledgementService>(),
            new TrackerDeviceEventWriter(Events(linked), Mock.Of<IPatientDeviceStamper>(), NullLogger<TrackerDeviceEventWriter>.Instance),
            TimeProvider.System, NullLogger<TrackerService>.Instance);

    [Fact]
    public async Task A_manual_start_takes_back_the_run_an_inferred_copy_of_its_change_started()
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var copysRun = (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single().Id;
        _broadcasts.Clear();
        var at = ChangedAt.AddMinutes(20);

        var started = (await Service().StartInstanceAsync(_definition, "owner", null, null, at, null, null, default)).Started!;

        await OneRunSinceAsync(at, startedBy: null);
        var previous = (await Trackers().GetCompletedInstancesAsync()).Single();
        previous.CompletionReason.Should().Be(TrackerSchedule.ReasonForReplacement(72, PreviousStart, at));
        _broadcasts.Should().Equal(
            (TrackerRealtimeAction.Delete, copysRun),
            (TrackerRealtimeAction.Complete, previous.Id),
            (TrackerRealtimeAction.Create, started.Id));
    }

    [Fact]
    public async Task The_reason_a_person_gives_for_a_copys_run_goes_to_the_run_the_change_ended()
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var copysRun = (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single().Id;
        var at = ChangedAt.AddMinutes(20);

        await Service().StartInstanceAsync(
            _definition, "owner", null, null, at, null, new ReplacedRunReason(copysRun, CompletionReason.Failed), default);

        await OneRunSinceAsync(at, startedBy: null);
        (await Trackers().GetCompletedInstancesAsync()).Single().CompletionReason.Should().Be(CompletionReason.Failed);
    }

    [Fact]
    public async Task A_manual_start_of_another_change_leaves_the_run_of_the_inferred_one_in_the_history()
    {
        var inferred = await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var at = ChangedAt.AddHours(5);

        await Service().StartInstanceAsync(_definition, "owner", null, null, at, null, null, default);

        (await RunsAsync()).Should().Equal(
            new Run(PreviousStart, inferred.Timestamp, null),
            new Run(inferred.Timestamp, at, inferred.Id.ToString()),
            new Run(at, null, null));
    }

    /// <summary>Runs <paramref name="between"/> after the first read of a group, before its reader goes on.</summary>
    private sealed class ReadsThenWaits(IDuplicateGroupReader inner, Func<Task> between) : IDuplicateGroupReader
    {
        private Func<Task>? _between = between;

        public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> GetSurvivorsAsync(
            RecordType recordType, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
        {
            var read = await inner.GetSurvivorsAsync(recordType, ids, cancellationToken);
            if (Interlocked.Exchange(ref _between, null) is { } act)
                await act();
            return read;
        }
    }

    /// <summary>Runs <paramref name="between"/> after the copies' runs are looked for, before the start that follows.</summary>
    private sealed class LooksThenWaits(INocturneDbContextFactory contexts, Func<Task> between)
        : TrackerRepository(contexts, timeProvider: TimeProvider.System)
    {
        private Func<Task>? _between = between;

        public override async Task<IReadOnlyList<TrackerInstance>> GetRunningStartedByAsync(
            IReadOnlyCollection<string> startTreatmentIds, CancellationToken cancellationToken = default)
        {
            var found = await base.GetRunningStartedByAsync(startTreatmentIds, cancellationToken);
            if (Interlocked.Exchange(ref _between, null) is { } act)
                await act();
            return found;
        }
    }

    [Theory]
    [InlineData(20)]
    [InlineData(-20)]
    public async Task An_inferred_copy_that_read_itself_as_the_survivor_starts_nothing_once_the_entry_is_linked(int minutesAfter)
    {
        var inferred = await Events(reacts: false).CreateAsync(Inferred(), WriteOrigin.Live);
        DeviceEvent entry = null!;
        var groups = new ReadsThenWaits(new DuplicateGroupReader(_contexts), async () =>
            entry = await Events().CreateAsync(Entry(minutesAfter), WriteOrigin.Live));

        await Trigger(groups: groups).OnCreatedAsync([inferred]);

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(-20)]
    public async Task An_entry_takes_back_the_run_its_copy_starts_after_the_entry_looked_for_it(int minutesAfter)
    {
        var inferred = await Events(reacts: false).CreateAsync(Inferred(), WriteOrigin.Live);
        var entry = await Events(reacts: false).CreateAsync(Entry(minutesAfter), WriteOrigin.Live);
        var definition = (await Trackers().GetDefinitionByIdAsync(_definition))!;
        var trackers = new LooksThenWaits(_contexts, () => TrackerSuccession.StartAsync(
            Trackers(), _broadcast.Object, TimeProvider.System, NullLogger.Instance, definition, inferred.Timestamp,
            completionNotes: null, completeTreatmentId: inferred.Id.ToString(),
            (tx, ct) => tx.StartInstanceAsync(
                _definition, "owner", startTreatmentId: inferred.Id.ToString(), startedAt: inferred.Timestamp, cancellationToken: ct),
            CancellationToken.None));

        await Trigger(trackers).OnCreatedAsync([entry]);

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    [Fact]
    public async Task Two_records_of_one_change_written_at_once_start_one_run()
    {
        for (var day = 0; day < 5; day++)
        {
            var at = ChangedAt.AddDays(-2).AddHours(8 * day);
            var entry = Entry(0);
            entry.Timestamp = at.AddMinutes(day % 2 == 0 ? 20 : -20);

            await Task.WhenAll(
                Task.Run(() => Events().CreateAsync(Inferred(at), WriteOrigin.Live)),
                Task.Run(() => Events().CreateAsync(entry, WriteOrigin.Live)));

            var runs = await RunsAsync();
            runs.Should().HaveCount(day + 2);
            runs[^1].StartedAt.Should().Be(entry.Timestamp);
            runs[^1].CompletedAt.Should().BeNull();
        }
    }
}
