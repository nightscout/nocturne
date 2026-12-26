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
using Nocturne.Core.Contracts.V4.Repositories;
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
        new(Trackers(), Trackers(), _broadcast.Object, Mock.Of<ITrackerAlertRuleSyncService>(), Mock.Of<IAlertRepository>(),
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
            (tx, _, ct) => tx.StartInstanceAsync(
                _definition, "owner", startTreatmentId: inferred.Id.ToString(), startedAt: inferred.Timestamp, cancellationToken: ct),
            CancellationToken.None));

        await Trigger(trackers).OnCreatedAsync([entry]);

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    private Task<TrackerStartResult> StartManuallyAsync(
        DateTime at, string? notes = null, ReplacedRunReason? replaced = null) =>
        Service().StartInstanceAsync(_definition, "owner", notes, null, at, null, replaced, default);

    private async Task<DeviceEvent> StoredAsync(string source)
    {
        await using var db = await _contexts.CreateAsync();
        return DeviceEventMapper.ToDomainModel(await db.DeviceEvents.SingleAsync(e => e.DataSource == source));
    }

    private async Task SetDefinitionAsync(Action<TrackerDefinitionEntity> set)
    {
        await using var db = await _contexts.CreateAsync();
        set(await db.TrackerDefinitions.SingleAsync(d => d.Id == _definition));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-10, true)]
    [InlineData(-20, true)]
    [InlineData(0, false)]
    [InlineData(-10, false)]
    [InlineData(-20, false)]
    public async Task A_manual_start_no_later_than_the_inferred_copy_of_its_change_is_the_one_run(int minutesAfter, bool inferredFirst)
    {
        var at = ChangedAt.AddMinutes(minutesAfter);
        if (inferredFirst)
            await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var copysRun = (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single().Id;
        _broadcasts.Clear();

        var start = await StartManuallyAsync(at);
        if (!inferredFirst)
            await Events().CreateAsync(Inferred(), WriteOrigin.Live);

        start.Succession!.Outcome.Should().Be(TrackerSuccessionOutcome.Started);
        await OneRunSinceAsync(at, startedBy: null);
        var previous = (await Trackers().GetCompletedInstancesAsync()).Single();
        previous.CompletionReason.Should().Be(TrackerSchedule.ReasonForReplacement(72, PreviousStart, at));
        previous.CompleteTreatmentId.Should().BeNull();
        if (inferredFirst)
            _broadcasts.Should().Equal(
                (TrackerRealtimeAction.Delete, copysRun),
                (TrackerRealtimeAction.Complete, previous.Id),
                (TrackerRealtimeAction.Create, start.Started!.Id));
        await using var db = await _contexts.CreateAsync();
        (await db.DeviceEvents.SingleAsync(e => e.DataSource == DataSources.Tracker)).IsDuplicate.Should().BeFalse();
        (await db.DeviceEvents.SingleAsync(e => e.IsInferred)).IsDuplicate.Should().BeTrue();
    }

    [Fact]
    public async Task The_start_dialog_names_the_run_a_start_before_a_copys_run_ends_and_its_reason_is_stored_there()
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var at = ChangedAt.AddMinutes(-10);

        var preview = await Service().PreviewReplacementAsync(_definition, at, default);

        preview.Replaced!.Run.StartedAt.Should().Be(PreviousStart);
        preview.Replaced.Reason.Should().Be(TrackerSchedule.ReasonForReplacement(72, PreviousStart, at));
        await StartManuallyAsync(at, replaced: new ReplacedRunReason(preview.Replaced.Run.Id, CompletionReason.Failed));
        var ended = (await Trackers().GetCompletedInstancesAsync()).Single();
        ended.Id.Should().Be(preview.Replaced.Run.Id);
        ended.CompletionReason.Should().Be(CompletionReason.Failed);
    }

    [Theory]
    [InlineData("another change")]
    [InlineData("no start event")]
    [InlineData("a run before it that started later")]
    public async Task A_manual_start_before_a_run_is_refused_and_changes_nothing_when_the_run_is_not_its_own_change(string because)
    {
        var at = ChangedAt.AddMinutes(-10);
        switch (because)
        {
            case "another change":
                at = ChangedAt.AddHours(-5);
                break;
            case "no start event":
                await SetDefinitionAsync(d => d.StartEventType = null);
                break;
            default:
                await using (var db = await _contexts.CreateAsync())
                    await db.TrackerInstances.ExecuteUpdateAsync(s => s.SetProperty(i => i.StartedAt, ChangedAt.AddMinutes(-5)));
                break;
        }
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var before = await RunsAsync();
        before.Should().HaveCount(2);
        _broadcasts.Clear();

        (await Service().PreviewReplacementAsync(_definition, at, default)).Replaced.Should().BeNull();
        var start = await StartManuallyAsync(at);

        start.Succession!.Outcome.Should().Be(TrackerSuccessionOutcome.NewerRunning);
        (await RunsAsync()).Should().Equal(before);
        _broadcasts.Should().BeEmpty();
        await using var read = await _contexts.CreateAsync();
        (await read.DeviceEvents.CountAsync()).Should().Be(1);
    }

    private static DeviceEvent Recorded(DeviceEventType type, DateTime at, string source = DataSources.MyLifeConnector) =>
        new() { Timestamp = at, EventType = type, DataSource = source };

    [Theory]
    [InlineData(-5, true)]
    [InlineData(-300, true)]
    [InlineData(10, true)]
    [InlineData(300, true)]
    [InlineData(-5, false)]
    [InlineData(-300, false)]
    [InlineData(10, false)]
    [InlineData(300, false)]
    public async Task A_manual_start_beside_a_recorded_change_of_its_own_rank_is_the_one_run(int secondsAfter, bool recordedFirst)
    {
        await SetDefinitionAsync(d => (d.TriggerEventTypes, d.StartEventType) = ("""["Site Change"]""", "Site Change"));
        var recorded = Recorded(DeviceEventType.SiteChange, ChangedAt);
        if (recordedFirst)
            await Events().CreateAsync(recorded, WriteOrigin.Live);
        var at = ChangedAt.AddSeconds(secondsAfter);

        (await StartManuallyAsync(at)).Started.Should().NotBeNull();
        if (!recordedFirst)
            await Events().CreateAsync(recorded, WriteOrigin.Live);

        await OneRunSinceAsync(at, startedBy: null);
        await Trigger().OnReplayedAsync([await StoredAsync(DataSources.MyLifeConnector)]);
        await OneRunSinceAsync(at, startedBy: null);
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(30, true)]
    [InlineData(10, false)]
    [InlineData(30, false)]
    public async Task An_entry_deleted_and_entered_again_at_another_time_is_the_one_run(int minutesAfter, bool inferredFirst)
    {
        if (inferredFirst)
            await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var mistaken = await Events().CreateAsync(Entry(20), WriteOrigin.Live);
        await Events().DeleteAsync(mistaken.Id, WriteOrigin.Live);

        var entry = await Events().CreateAsync(Entry(minutesAfter), WriteOrigin.Live);
        if (!inferredFirst)
            await Events().CreateAsync(Inferred(), WriteOrigin.Live);

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_entry_entered_again_further_from_the_deleted_one_than_the_window_is_the_one_run(bool live)
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var mistaken = await Events().CreateAsync(Entry(150), WriteOrigin.Live);
        await OneRunSinceAsync(mistaken.Timestamp, mistaken.Id);
        await Events().DeleteAsync(mistaken.Id, WriteOrigin.Live);

        var entry = await Events().CreateAsync(Entry(-60), live ? WriteOrigin.Live : WriteOrigin.Backfill);

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    [Fact]
    public async Task An_entry_further_from_another_of_its_source_than_the_window_is_a_change_of_its_own()
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var first = await Events().CreateAsync(Entry(150), WriteOrigin.Live);

        var second = await Events().CreateAsync(Entry(-60), WriteOrigin.Live);

        await using var db = await _contexts.CreateAsync();
        (await db.DeviceEvents.Where(e => !e.IsDuplicate).Select(e => e.Id).ToListAsync())
            .Should().BeEquivalentTo([first.Id, second.Id]);
        await OneRunSinceAsync(first.Timestamp, first.Id);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(480)]
    public async Task A_merge_joins_no_change_to_a_deleted_one_that_nothing_else_describes(int secondsAfter)
    {
        var deleted = await ApartAsync(Recorded(DeviceEventType.SiteChange, ChangedAt));
        await Events(reacts: false).DeleteAsync(deleted.Id, WriteOrigin.Live);
        await ApartAsync(Recorded(DeviceEventType.SiteChange, ChangedAt.AddSeconds(secondsAfter)));

        (await DeduplicationModules.Reconciler(_contexts, reactor: Trigger()).MergeAllAsync(RecordType.DeviceEvent, default))
            .Should().Be(0);
    }

    [Fact]
    public async Task A_merge_gives_the_run_to_an_entry_that_replaces_a_deleted_one()
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var mistaken = await Events().CreateAsync(Entry(20), WriteOrigin.Live);
        await Events().DeleteAsync(mistaken.Id, WriteOrigin.Live);
        var entry = await ApartAsync(Entry(10));

        await MergeAsync();

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    private Task EndsOnSensorStopAsync() =>
        SetDefinitionAsync(d => (d.TriggerEventTypes, d.EndEventTypes) = ("""["Sensor Start"]""", """["Sensor Stop"]"""));

    public enum Repick { MergeCopyFirst, MergeSurvivorFirst, Import }

    /// <summary>A stop that a relay sends, and the stop of the device itself, which stands for both.</summary>
    private static (DeviceEvent Copy, DeviceEvent Own) Stops(int ownMinutesAfter) => (
        Recorded(DeviceEventType.SensorStop, ChangedAt, DuplicateMatching.RelaysOf(RecordType.DeviceEvent).First()),
        Recorded(DeviceEventType.SensorStop, ChangedAt.AddMinutes(ownMinutesAfter)));

    [Theory]
    [InlineData(-5, 120, true)]
    [InlineData(5, 120, true)]
    [InlineData(5, 2, false)]
    public async Task A_live_end_moves_the_end_its_copy_gave_a_run_that_a_later_one_followed(
        int ownMinutesAfter, int nextMinutesAfter, bool moves)
    {
        await EndsOnSensorStopAsync();
        var (sent, sentLater) = Stops(ownMinutesAfter);
        var copy = await Events().CreateAsync(sent, WriteOrigin.Live);
        var next = ChangedAt.AddMinutes(nextMinutesAfter);
        await Trackers().StartInstanceAsync(_definition, "owner", startedAt: next);
        _broadcasts.Clear();

        var own = await Events().CreateAsync(sentLater, WriteOrigin.Live);

        (await RunsAsync()).Should().Equal(
            new Run(PreviousStart, moves ? own.Timestamp : copy.Timestamp, null), new Run(next, null, null));
        var ended = (await Trackers().GetCompletedInstancesAsync()).Single();
        ended.CompleteTreatmentId.Should().Be((moves ? own : copy).Id.ToString());
        _broadcasts.Should().Equal(moves ? [(TrackerRealtimeAction.Complete, ended.Id)] : []);
        await Trigger().OnCreatedAsync([own]);
        (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Should().ContainSingle("one stop ends one run");
    }

    [Theory]
    [InlineData(TransactionFault.BeforeCommit)]
    [InlineData(TransactionFault.AfterCommit)]
    public async Task A_live_end_moves_an_end_once_when_its_commit_reports_a_failure(TransactionFault failure)
    {
        await EndsOnSensorStopAsync();
        var (copy, sent) = Stops(-5);
        await Events().CreateAsync(copy, WriteOrigin.Live);
        await Trackers().StartInstanceAsync(_definition, "owner", startedAt: ChangedAt.AddHours(2));
        var own = await Events(reacts: false).CreateAsync(sent, WriteOrigin.Live);
        _broadcasts.Clear();
        // The copy's undo commits first, and finds nothing to reopen.
        var fault = new FirstTransactionFault(failure, passing: 1);
        var trackers = new TrackerRepository(
            new SuppliedContextFactory(() => TestContexts.Context(
                database.AppConnectionString, _tenant, [fault], o => o.ExecutionStrategy(d => new RetryOnTransientFault(d)))),
            TimeProvider.System);

        await Trigger(trackers).OnCreatedAsync([own]);

        fault.Fired.Should().BeTrue();
        var ended = (await Trackers().GetCompletedInstancesAsync()).Single();
        ended.CompletedAt.Should().Be(own.Timestamp);
        _broadcasts.Should().Equal((TrackerRealtimeAction.Complete, ended.Id));
    }

    [Fact]
    public async Task A_live_end_keeps_the_reason_and_the_notes_a_person_gave_a_run_that_a_later_one_followed()
    {
        await EndsOnSensorStopAsync();
        var (copy, own) = Stops(-5);
        await Events().CreateAsync(copy, WriteOrigin.Live);
        await using (var db = await _contexts.CreateAsync())
            await db.TrackerInstances.ExecuteUpdateAsync(s => s
                .SetProperty(i => i.CompletionReason, CompletionReason.Failed).SetProperty(i => i.CompletionNotes, "fell off"));
        await Trackers().StartInstanceAsync(_definition, "owner", startedAt: ChangedAt.AddHours(2));

        await Events().CreateAsync(own, WriteOrigin.Live);

        var ended = (await Trackers().GetCompletedInstancesAsync()).Single();
        (ended.CompletedAt, ended.CompletionReason, ended.CompletionNotes).Should().Be((own.Timestamp, CompletionReason.Failed, "fell off"));
    }

    [Theory]
    [InlineData(Repick.MergeCopyFirst, false)]
    [InlineData(Repick.MergeCopyFirst, true)]
    [InlineData(Repick.MergeSurvivorFirst, false)]
    [InlineData(Repick.Import, false)]
    [InlineData(Repick.Import, true)]
    public async Task An_end_that_another_record_comes_to_stand_for_moves_to_it(Repick how, bool followed)
    {
        await EndsOnSensorStopAsync();
        DeviceEvent Copy() => Recorded(DeviceEventType.SensorStop, ChangedAt, DataSources.DexcomConnector);
        DeviceEvent Survivor() => Recorded(DeviceEventType.SensorStop, ChangedAt.AddMinutes(-5));
        var next = ChangedAt.AddHours(2);
        DeviceEvent survivor;
        if (how == Repick.MergeSurvivorFirst)
        {
            survivor = await ApartAsync(Survivor(), reacts: true);
            await ApartAsync(Copy(), reacts: true);
        }
        else
        {
            var copy = how == Repick.Import
                ? await Events().CreateAsync(Copy(), WriteOrigin.Live)
                : await ApartAsync(Copy(), reacts: true);
            (await RunsAsync()).Should().Equal(new Run(PreviousStart, ChangedAt, null));
            (await Trigger().GetReactedAsync([copy.Id])).Should().Equal(copy.Id);
            if (followed)
                await Trackers().StartInstanceAsync(_definition, "owner", startedAt: next);
            survivor = how == Repick.Import
                ? await Events().CreateAsync(Survivor(), WriteOrigin.Backfill)
                : await ApartAsync(Survivor());
        }
        _broadcasts.Clear();

        if (how != Repick.Import)
            await MergeAsync();

        var expected = new List<Run> { new(PreviousStart, survivor.Timestamp, null) };
        if (followed)
            expected.Add(new Run(next, null, null));
        (await RunsAsync()).Should().Equal(expected);
        await using var db = await _contexts.CreateAsync();
        var ended = await db.TrackerInstances.SingleAsync(i => i.CompletedAt != null);
        ended.CompleteTreatmentId.Should().Be(survivor.Id.ToString());
        ended.CompletionReason.Should().Be(TrackerSchedule.ReasonForReplacement(72, PreviousStart, survivor.Timestamp));
        if (how != Repick.Import)
            _broadcasts.Should().Equal(how == Repick.MergeCopyFirst ? [(TrackerRealtimeAction.Complete, ended.Id)] : []);
    }

    [Theory]
    [InlineData("before the run started")]
    [InlineData("after the next run started")]
    [InlineData("the tracker no longer ends on it")]
    [InlineData("the notes are for another tracker")]
    public async Task A_merged_end_stays_where_the_survivors_time_cannot_be_the_end(string because)
    {
        await EndsOnSensorStopAsync();
        var copy = await ApartAsync(Recorded(DeviceEventType.SensorStop, ChangedAt, DataSources.DexcomConnector), reacts: true);
        var survivor = await ApartAsync(Recorded(DeviceEventType.SensorStop, ChangedAt.AddMinutes(-5)));
        switch (because)
        {
            case "before the run started":
                await using (var db = await _contexts.CreateAsync())
                    await db.TrackerInstances.ExecuteUpdateAsync(s => s.SetProperty(i => i.StartedAt, ChangedAt.AddMinutes(-2)));
                break;
            case "after the next run started":
                await Trackers().StartInstanceAsync(_definition, "owner", startedAt: ChangedAt.AddMinutes(-7));
                break;
            case "the tracker no longer ends on it":
                await SetDefinitionAsync(d => d.EndEventTypes = "[]");
                break;
            default:
                await SetDefinitionAsync(d => d.TriggerNotesContains = "left");
                break;
        }
        var before = await RunsAsync();

        await MergeAsync();

        (await RunsAsync()).Should().Equal(before);
        (await Trigger().GetReactedAsync([copy.Id, survivor.Id])).Should().Equal(copy.Id);
    }

    [Fact]
    public async Task A_merged_end_keeps_the_reason_and_the_notes_a_person_gave_it()
    {
        await EndsOnSensorStopAsync();
        await ApartAsync(Recorded(DeviceEventType.SensorStop, ChangedAt, DataSources.DexcomConnector), reacts: true);
        await using (var db = await _contexts.CreateAsync())
            await db.TrackerInstances.ExecuteUpdateAsync(s => s
                .SetProperty(i => i.CompletionReason, CompletionReason.Failed).SetProperty(i => i.CompletionNotes, "fell off"));
        await ApartAsync(Recorded(DeviceEventType.SensorStop, ChangedAt.AddMinutes(-5)));

        await MergeAsync();

        var ended = (await Trackers().GetCompletedInstancesAsync()).Single();
        ended.CompletedAt.Should().Be(ChangedAt.AddMinutes(-5));
        (ended.CompletionReason, ended.CompletionNotes).Should().Be((CompletionReason.Failed, "fell off"));
    }

    [Theory]
    [InlineData(null, "left arm", -10)]
    [InlineData("", "left arm", -10)]
    [InlineData("right arm", "right arm", -10)]
    [InlineData(null, "left arm", 20)]
    [InlineData("right arm", "right arm", 20)]
    public async Task A_manual_start_keeps_the_notes_a_person_gave_the_run_of_its_copy(string? given, string kept, int minutesAfter)
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var copysRun = (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single().Id;
        await Trackers().CorrectInstanceAsync(copysRun, _definition, null, _definition, "left arm", null);

        var started = (await StartManuallyAsync(ChangedAt.AddMinutes(minutesAfter), given)).Started!;

        started.StartNotes.Should().Be(kept);
        (await Trackers().GetInstanceByIdAsync(started.Id))!.StartNotes.Should().Be(kept);
        if (minutesAfter < 0)
            (await StoredAsync(DataSources.Tracker)).Notes.Should().Be(kept);
    }

    private async Task A_group_of_two_running_copies()
    {
        await ApartAsync(Inferred(), reacts: true);
        await ApartAsync(Inferred(ChangedAt.AddMinutes(5)), reacts: true);
        (await RunsAsync()).Should().HaveCount(3);
        await using (var db = await _contexts.CreateAsync())
        {
            var group = Guid.CreateVersion7();
            await db.LinkedRecords.ExecuteUpdateAsync(s => s.SetProperty(l => l.CanonicalId, group));
        }
    }

    [Fact]
    public async Task A_manual_start_before_the_runs_of_two_copies_takes_back_both()
    {
        await A_group_of_two_running_copies();

        await StartManuallyAsync(ChangedAt.AddMinutes(-10));

        await OneRunSinceAsync(ChangedAt.AddMinutes(-10), startedBy: null);
    }

    public static TheoryData<DeviceEventType, string?, bool, int> StoredBeside()
    {
        var cases = new TheoryData<DeviceEventType, string?, bool, int>();
        foreach (var seconds in new[] { -14400, -1200, -300, -5, 0, 5, 300, 1200, 14400 })
        {
            cases.Add(DeviceEventType.ReservoirChange, DataSources.CareLinkConnector, true, seconds);
            cases.Add(DeviceEventType.InsulinChange, DataSources.MyLifeConnector, false, seconds);
            cases.Add(DeviceEventType.SiteChange, DataSources.MyLifeConnector, false, seconds);
            cases.Add(DeviceEventType.InsulinChange, DataSources.Tracker, false, seconds);
        }
        return cases;
    }

    /// <summary>What a start is told of the copies of its event must be the group linking puts the event in once it is stored.</summary>
    [Theory]
    [MemberData(nameof(StoredBeside))]
    public async Task The_copies_of_an_unstored_event_are_those_it_is_linked_to_once_stored(
        DeviceEventType storedType, string? source, bool inferred, int secondsAfter)
    {
        var stored = Inferred();
        (stored.EventType, stored.DataSource, stored.IsInferred) = (storedType, source, inferred);
        if (!inferred)
            stored.LatestPossibleMills = null;
        await Events(reacts: false).CreateAsync(stored, WriteOrigin.Live);
        var manual = TrackerDeviceEventWriter.Describe(
            storedType == DeviceEventType.SiteChange ? "Site Change" : "Insulin Change",
            ChangedAt.AddSeconds(secondsAfter), null, "manual")!;

        var foretold = await Trackers().GetCopiesOfUnstoredAsync(manual);
        await using (var db = await _contexts.CreateAsync())
            (await db.LinkedRecords.CountAsync()).Should().Be(1, "asking stores nothing");

        var written = await Events(reacts: false).CreateAsync(manual, WriteOrigin.Live);
        foretold.Should().Equal((await Events().WithCopiesAsync([written.Id])).Except([written.Id]));
    }

    [Theory]
    [InlineData(150, -60)]
    [InlineData(20, -10)]
    public async Task A_manual_start_replaces_one_deleted_beside_the_inferred_copy_of_its_change(int deletedAfter, int startedAfter)
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var mistaken = await Events().CreateAsync(Entry(deletedAfter, DataSources.Tracker), WriteOrigin.Live);
        await Events().DeleteAsync(mistaken.Id, WriteOrigin.Live);
        var at = ChangedAt.AddMinutes(startedAfter);

        (await StartManuallyAsync(at)).Started.Should().NotBeNull();

        await OneRunSinceAsync(at, startedBy: null);
    }

    [Theory]
    [InlineData(-20, 1)]
    [InlineData(-300, 1)]
    [InlineData(14400, 0)]
    public async Task An_unstored_event_foretells_its_copies(int secondsAfter, int copies)
    {
        await Events(reacts: false).CreateAsync(Inferred(), WriteOrigin.Live);

        (await Trackers().GetCopiesOfUnstoredAsync(
            TrackerDeviceEventWriter.Describe("Insulin Change", ChangedAt.AddSeconds(secondsAfter), null, null)!))
            .Should().HaveCount(copies);
    }

    private static DeviceEvent PodOff(int secondsAfter, string source) => new()
    {
        Timestamp = ChangedAt.AddSeconds(secondsAfter),
        EventType = DeviceEventType.PodDeactivated,
        DataSource = source,
        SyncIdentifier = $"{source}-{Guid.NewGuid()}",
    };

    private static DeviceEvent RelayedPodOff() => PodOff(0, DuplicateMatching.RelaysOf(RecordType.DeviceEvent).First());

    private static DeviceEvent OwnPodOff() => PodOff(20, DataSources.MyLifeConnector);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_records_of_one_end_end_the_run_at_the_one_that_stands_for_it(bool copyFirst)
    {
        await SetDefinitionAsync(d => d.EndEventTypes = """["Pod Deactivated"]""");
        if (copyFirst)
            await Events().CreateAsync(RelayedPodOff(), WriteOrigin.Live);
        var own = await Events().CreateAsync(OwnPodOff(), WriteOrigin.Live);
        if (!copyFirst)
            await Events().CreateAsync(RelayedPodOff(), WriteOrigin.Live);

        await EndedByAsync(own);
    }

    private async Task EndedByAsync(DeviceEvent end)
    {
        var run = (await Trackers().GetCompletedInstancesAsync()).Should().ContainSingle().Subject;
        run.CompletedAt.Should().Be(end.Timestamp);
        run.CompleteTreatmentId.Should().Be(end.Id.ToString());
    }

    [Fact]
    public async Task A_copy_of_an_end_that_read_itself_as_the_survivor_ends_nothing_once_the_other_record_is_linked()
    {
        await SetDefinitionAsync(d => d.EndEventTypes = """["Pod Deactivated"]""");
        var relayed = await Events(reacts: false).CreateAsync(RelayedPodOff(), WriteOrigin.Live);
        var groups = new ReadsThenWaits(
            new DuplicateGroupReader(_contexts), () => Events(reacts: false).CreateAsync(OwnPodOff(), WriteOrigin.Live));

        await Trigger(groups: groups).OnCreatedAsync([relayed]);

        (await RunsAsync()).Should().Equal(new Run(PreviousStart, null, null));
        _broadcasts.Should().BeEmpty();
    }

    /// <summary>Runs <paramref name="between"/> after the ends of the copies are looked for, before the end that follows.</summary>
    private sealed class LooksForEndsThenWaits(INocturneDbContextFactory contexts, Func<Task> between)
        : TrackerRepository(contexts, timeProvider: TimeProvider.System)
    {
        public override async Task<IReadOnlyList<Guid>> GetDefinitionsCompletedByAsync(
            IReadOnlyCollection<string> completeTreatmentIds, CancellationToken cancellationToken = default)
        {
            var found = await base.GetDefinitionsCompletedByAsync(completeTreatmentIds, cancellationToken);
            await between();
            return found;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_end_takes_over_the_run_its_copy_ended_after_the_end_looked_for_it(bool runStartedSince)
    {
        await SetDefinitionAsync(d => d.EndEventTypes = """["Pod Deactivated"]""");
        var relayed = await Events(reacts: false).CreateAsync(RelayedPodOff(), WriteOrigin.Live);
        var own = await Events(reacts: false).CreateAsync(OwnPodOff(), WriteOrigin.Live);
        var run = (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single().Id;
        if (runStartedSince)
            await using (var db = await _contexts.CreateAsync())
                await db.TrackerInstances.ExecuteUpdateAsync(s => s.SetProperty(i => i.StartedAt, own.Timestamp));
        var trackers = new LooksForEndsThenWaits(_contexts, () => Trackers().CompleteInstanceAsync(
            run, CompletionReason.Completed, "Auto-completed", relayed.Id.ToString(), relayed.Timestamp));

        await Trigger(trackers).OnCreatedAsync([own]);

        if (runStartedSince)
        {
            (await RunsAsync()).Should().Equal(new Run(own.Timestamp, null, null));
            _broadcasts.Should().Equal((TrackerRealtimeAction.Reopen, run));
        }
        else
        {
            await EndedByAsync(own);
            _broadcasts.Should().Equal((TrackerRealtimeAction.Reopen, run), (TrackerRealtimeAction.Complete, run));
        }
    }

    private static DeviceEvent Keyed(DeviceEvent entry, string legacyId)
    {
        entry.LegacyId = legacyId;
        return entry;
    }

    private async Task NoteTheRunAsync()
    {
        var run = (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single().Id;
        await Trackers().CorrectInstanceAsync(run, _definition, null, _definition, "left arm", null);
    }

    private async Task NotedAsync() =>
        (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single().StartNotes.Should().Be("left arm");

    [Fact]
    public async Task The_notes_of_a_replaced_row_go_to_the_record_of_its_change_and_not_to_an_earlier_one_beside_it()
    {
        await Events().CreateAsync(Keyed(Entry(0, DataSources.MyLifeConnector), "old"), WriteOrigin.Live);
        await NoteTheRunAsync();

        await Events().BulkUpsertReplacingAsync(
            [Keyed(Entry(-8, DataSources.MyLifeConnector), "earlier"), Keyed(Entry(2, DataSources.MyLifeConnector), "new")],
            [new ReplacedRecords(["old"], "test", WithCopies: false, AsWriter: false, Kept: [])], WriteOrigin.Live);

        await NotedAsync();
        (await Trackers().GetCompletedInstancesAsync()).Should().HaveCount(2).And.OnlyContain(run => run.StartNotes == null);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(3000)]
    public async Task A_record_of_another_change_does_not_get_the_notes_of_the_row_it_replaces(int minutesAfter)
    {
        await Events().CreateAsync(Keyed(Entry(0), "old"), WriteOrigin.Live);
        await NoteTheRunAsync();

        await ReplaceAsync(Keyed(Entry(minutesAfter), "new"));

        (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single().StartNotes.Should().BeNull();
    }

    /// <summary>A person ends the second copy's run once the start has read both and taken back the first.</summary>
    private sealed class EndsAfterTheFirstRevert(INocturneDbContextFactory contexts) : TrackerRepository(contexts, TimeProvider.System)
    {
        public override Task<T> ExecuteUnderDefinitionLockAsync<T>(
            Guid definitionId, Func<ITrackerRepository, CancellationToken, Task<T>> work, Func<T, bool> standsWithoutCheck,
            CancellationToken cancellationToken = default) =>
            base.ExecuteUnderDefinitionLockAsync(
                definitionId,
                (tx, ct) =>
                {
                    var reverts = 0;
                    var seen = new Mock<ITrackerRepository>(MockBehavior.Strict);
                    seen.Setup(r => r.GetActiveInstancesForDefinitionAsync(definitionId, It.IsAny<CancellationToken>()))
                        .Returns(() => tx.GetActiveInstancesForDefinitionAsync(definitionId, ct));
                    seen.Setup(r => r.GetCopiesOfUnstoredAsync(It.IsAny<DeviceEvent>(), It.IsAny<CancellationToken>()))
                        .Returns((DeviceEvent e, CancellationToken _) => tx.GetCopiesOfUnstoredAsync(e, ct));
                    seen.Setup(r => r.GetCompletedByAsync(definitionId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                        .Returns((Guid _, string by, CancellationToken _) => tx.GetCompletedByAsync(definitionId, by, ct));
                    seen.Setup(r => r.RevertStartAsync(definitionId, It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
                        .Returns((Guid _, string by, DateTime? _, CancellationToken _) => ++reverts == 1
                            ? tx.RevertStartAsync(definitionId, by, cancellationToken: ct)
                            : Task.FromResult<TrackerStartRevert?>(null));
                    seen.Setup(r => r.CompleteInstanceAsync(
                            It.IsAny<Guid>(), It.IsAny<CompletionReason>(), null, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
                        .Returns((Guid id, CompletionReason reason, string? _, string? _, DateTime? at, CancellationToken _) =>
                            tx.CompleteInstanceAsync(id, reason, completedAt: at, cancellationToken: ct));
                    seen.Setup(r => r.StartInstanceAsync(
                            definitionId, "owner", null, null, It.IsAny<DateTime?>(), null, It.IsAny<CancellationToken>()))
                        .Returns((Guid _, string by, string? _, string? _, DateTime? at, DateTime? _, CancellationToken _) =>
                            tx.StartInstanceAsync(definitionId, by, startedAt: at, cancellationToken: ct));
                    return work(seen.Object, ct);
                },
                standsWithoutCheck,
                cancellationToken);
    }

    [Fact]
    public async Task A_copys_run_a_person_ended_meanwhile_does_not_stop_the_start_half_way()
    {
        await A_group_of_two_running_copies();
        var at = ChangedAt.AddMinutes(-10);

        var start = await TrackerSuccession.StartAsync(
            new EndsAfterTheFirstRevert(_contexts), _broadcast.Object, TimeProvider.System, NullLogger.Instance,
            (await Trackers().GetDefinitionByIdAsync(_definition))!, at, completionNotes: null, completeTreatmentId: null,
            (tx, _, ct) => tx.StartInstanceAsync(_definition, "owner", startedAt: at, cancellationToken: ct), default,
            records: TrackerDeviceEventWriter.Describe("Insulin Change", at, null, null));

        start.Started.Should().NotBeNull();
        (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Should().ContainSingle()
            .Which.Id.Should().Be(start.Started!.Id);
    }

    private Task ReplaceAsync(DeviceEvent record, WriteOrigin origin = WriteOrigin.Live) =>
        Events().BulkUpsertReplacingAsync(
            [record], [new ReplacedRecords(["old"], "test", WithCopies: false, AsWriter: false, Kept: [])], origin);

    [Theory]
    [InlineData(-5)]
    [InlineData(0)]
    [InlineData(5)]
    public async Task A_record_that_replaces_the_row_that_began_a_run_begins_the_run_instead(int minutesAfter)
    {
        await Events().CreateAsync(Keyed(Entry(0, DataSources.MyLifeConnector), "old"), WriteOrigin.Live);

        await NoteTheRunAsync();

        await ReplaceAsync(Keyed(Entry(minutesAfter, DataSources.MyLifeConnector), "new"));

        await using var db = await _contexts.CreateAsync();
        var stored = await db.DeviceEvents.SingleAsync();
        stored.LegacyId.Should().Be("new");
        await OneRunSinceAsync(ChangedAt.AddMinutes(minutesAfter), stored.Id);
        await NotedAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_replaced_row_gives_its_run_to_the_inferred_copy_promoted_in_its_place(bool inferredFirst)
    {
        DeviceEvent inferred = null!;
        if (inferredFirst)
            inferred = await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        var entry = await Events().CreateAsync(Keyed(Entry(20), "old"), WriteOrigin.Live);
        if (!inferredFirst)
            inferred = await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        await OneRunSinceAsync(entry.Timestamp, entry.Id);
        await NoteTheRunAsync();
        var other = Keyed(Entry(3000), "new");
        other.EventType = DeviceEventType.SiteChange;

        await ReplaceAsync(other);

        await OneRunSinceAsync(inferred.Timestamp, inferred.Id);
        await NotedAsync();
    }

    [Fact]
    public async Task A_record_that_replaces_an_entry_outranks_the_copy_promoted_in_the_entrys_place()
    {
        await Events().CreateAsync(Inferred(), WriteOrigin.Live);
        await Events().CreateAsync(Keyed(Entry(20), "old"), WriteOrigin.Live);
        _broadcasts.Clear();

        await ReplaceAsync(Keyed(Entry(10, DataSources.ManualEntry), "new"));

        await using var db = await _contexts.CreateAsync();
        await OneRunSinceAsync(ChangedAt.AddMinutes(10), (await db.DeviceEvents.SingleAsync(e => e.LegacyId == "new")).Id);
        _broadcasts.Select(b => b.Action).Should().Equal(
            [TrackerRealtimeAction.Delete, TrackerRealtimeAction.Reopen, TrackerRealtimeAction.Complete, TrackerRealtimeAction.Create],
            "the promoted copy starts no run on the way");
    }

    [Fact]
    public async Task An_import_that_replaces_a_row_moves_no_tracker()
    {
        var entry = await Events().CreateAsync(Keyed(Entry(0), "old"), WriteOrigin.Live);

        await ReplaceAsync(Keyed(Entry(3000), "new"), WriteOrigin.Backfill);

        await OneRunSinceAsync(entry.Timestamp, entry.Id);
    }

    /// <summary>A change older than the history a limited member may read, and still in the previous run.</summary>
    private static readonly DateTime BeforeTheLimit = ChangedAt.AddHours(-24);

    /// <summary>Runs <paramref name="work"/> as a member who may read the last 24 hours only.</summary>
    private async Task LimitedAsync(Func<Task> work)
    {
        var full = _context.ReadContext;
        var limited = new CategoryReadContext();
        limited.ClampMemberHistory();
        _context.ReadContext = new TenantReadContext(null, limited, null);
        try
        {
            await using (var db = await _contexts.CreateAsync())
                (await db.DeviceEvents.AnyAsync(e => e.Timestamp <= BeforeTheLimit.AddHours(1)))
                    .Should().BeFalse("the member may not read the change");
            await work();
        }
        finally
        {
            _context.ReadContext = full;
        }
    }

    [Theory]
    [InlineData(20)]
    [InlineData(-20)]
    public async Task A_member_with_limited_history_who_starts_a_run_for_an_old_change_takes_back_its_copys_run(int minutesAfter)
    {
        await Events().CreateAsync(Inferred(BeforeTheLimit), WriteOrigin.Live);
        var at = BeforeTheLimit.AddMinutes(minutesAfter);

        await LimitedAsync(async () => (await StartManuallyAsync(at)).Started.Should().NotBeNull());

        await OneRunSinceAsync(at, startedBy: null);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(-20)]
    public async Task An_old_entry_of_a_member_with_limited_history_takes_the_run_of_its_copy(int minutesAfter)
    {
        await Events().CreateAsync(Inferred(BeforeTheLimit), WriteOrigin.Live);
        var sent = Entry(minutesAfter);
        sent.Timestamp = BeforeTheLimit.AddMinutes(minutesAfter);
        DeviceEvent entry = null!;

        await LimitedAsync(async () => entry = await Events().CreateAsync(sent, WriteOrigin.Live));

        await OneRunSinceAsync(sent.Timestamp, entry.Id);
    }

    [Fact]
    public async Task A_change_sent_again_by_a_member_with_limited_history_starts_no_run_beside_the_manual_one()
    {
        await SetDefinitionAsync(d => (d.TriggerEventTypes, d.StartEventType) = ("""["Site Change"]""", "Site Change"));
        var recorded = await Events().CreateAsync(Recorded(DeviceEventType.SiteChange, BeforeTheLimit), WriteOrigin.Live);
        var at = BeforeTheLimit.AddSeconds(-5);
        await StartManuallyAsync(at);

        await LimitedAsync(() => Trigger().OnCreatedAsync([recorded]));

        await OneRunSinceAsync(at, startedBy: null);
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task An_old_end_sent_by_a_member_with_limited_history_moves_the_end_its_copy_gave(WriteOrigin origin)
    {
        await EndsOnSensorStopAsync();
        await Events().CreateAsync(Recorded(DeviceEventType.SensorStop, BeforeTheLimit, DataSources.DexcomConnector), WriteOrigin.Live);
        var at = BeforeTheLimit.AddMinutes(-5);

        await LimitedAsync(() => Events().CreateAsync(Recorded(DeviceEventType.SensorStop, at), origin));

        (await RunsAsync()).Should().Equal(new Run(PreviousStart, at, null));
    }

    [Fact]
    public async Task A_merge_for_a_member_with_limited_history_takes_back_the_copys_run_before_a_manual_one_that_has_ended()
    {
        await ApartAsync(Inferred(BeforeTheLimit), reacts: true);
        var at = BeforeTheLimit.AddMinutes(20);
        var manual = (await Service(linked: false).StartInstanceAsync(_definition, "owner", null, null, at, null, null, default)).Started!;
        DeviceEvent recorded;
        await using (var db = await _contexts.CreateAsync())
        {
            recorded = DeviceEventMapper.ToDomainModel(
                await db.DeviceEvents.SingleAsync(e => e.SyncIdentifier == TrackerDeviceEventWriter.StartKey(manual.Id)));
            var group = Guid.CreateVersion7();
            await LinkApartAsync(recorded);
            await db.LinkedRecords.ExecuteUpdateAsync(s => s
                .SetProperty(l => l.CanonicalId, group).SetProperty(l => l.IsPrimary, l => l.RecordId == recorded.Id));
        }
        var end = BeforeTheLimit.AddHours(2);
        await Trackers().CompleteInstanceAsync(manual.Id, CompletionReason.Completed, completedAt: end);
        (await RunsAsync()).Should().HaveCount(3);

        await LimitedAsync(async () =>
        {
            (await Trackers().GetInstanceByIdAsync(manual.Id)).Should().BeNull("the member may not read the run");
            await Trigger().OnRepickedAsync([recorded]);
        });

        (await RunsAsync()).Should().Equal(new Run(PreviousStart, at, null), new Run(at, end, null));
    }

    [Fact]
    public async Task A_replay_by_a_member_with_limited_history_starts_no_run_for_a_change_before_a_run_that_has_ended()
    {
        var entry = Entry(0);
        entry.Timestamp = BeforeTheLimit.AddHours(-5);
        entry = await Events(reacts: false).CreateAsync(entry, WriteOrigin.Live);
        var running = (await Trackers().GetActiveInstancesForDefinitionAsync(_definition)).Single();
        await Trackers().CompleteInstanceAsync(running.Id, CompletionReason.Completed, completedAt: BeforeTheLimit);

        await LimitedAsync(() => Trigger().OnReplayedAsync([entry]));

        (await RunsAsync()).Should().Equal(new Run(PreviousStart, BeforeTheLimit, null));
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
