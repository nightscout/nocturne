using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Realtime;

/// <summary>
/// A V4 list that applies every event in order holds the records reads show, wherever in one write another write
/// of the same records runs.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public sealed class OverlappingRecordBroadcastTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime At = new(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc);
    private const string Pump = DataSources.MyLifeConnector;
    private const string OtherPump = DataSources.AndroidAps;
    private const string Relay = DataSources.TidepoolConnector;

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly RecentWrites _recent = new(TimeProvider.System);
    private readonly RecentWrites _recentReadings = new(TimeProvider.System);
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly List<(string Action, string Id)> _sent = [];
    private readonly HashSet<string> _held = [];
    private IV4Record? _last;
    private readonly HashSet<(string Category, string Id)> _lists = [];
    private readonly INocturneDbContextFactory _contexts;

    public OverlappingRecordBroadcastTests()
    {
        _contexts = _db.CreateContext(TenantId).AsFactory();
        _broadcast.Setup(b => b.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((category, payload) => Receive("create", category, DocId(payload))).Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastStorageUpdateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((category, payload) =>
            {
                _last = Prop(payload, "doc") as IV4Record;
                Receive("update", category, DocId(payload));
            }).Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastStorageDeleteAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((category, payload) => Receive("delete", category, Prop(payload, "id").ToString()!)).Returns(Task.CompletedTask);
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(nameof(WriteStep.BeforeTheLink), Relay, Pump)]
    [InlineData(nameof(WriteStep.BeforeTheLink), Pump, Relay)]
    [InlineData(nameof(WriteStep.BeforeTheEvent), Relay, Pump)]
    [InlineData(nameof(WriteStep.BeforeTheEvent), Pump, Relay)]
    public async Task Two_overlapping_boluses_leave_the_one_reads_show(string step, string first, string second)
    {
        var writer = Boluses(new Between(
            Enum.Parse<WriteStep>(step), () => Boluses().CreateAsync(Bolus(second), WriteOrigin.Live)));

        await writer.CreateAsync(Bolus(first), WriteOrigin.Live);

        await HoldsTheBolusShownAsync();
    }

    [Theory]
    [InlineData(nameof(WriteStep.BeforeTheLink), Relay, OtherPump)]
    [InlineData(nameof(WriteStep.BeforeTheLink), OtherPump, Relay)]
    [InlineData(nameof(WriteStep.BeforeTheEvent), Relay, OtherPump)]
    [InlineData(nameof(WriteStep.BeforeTheEvent), OtherPump, Relay)]
    public async Task Two_overlapping_overrides_leave_the_one_reads_show(string step, string first, string second)
    {
        var writer = Spans(new Between(
            Enum.Parse<WriteStep>(step), () => Spans().UpsertStateSpanAsync(Override(second), WriteOrigin.Live)));

        await writer.UpsertStateSpanAsync(Override(first), WriteOrigin.Live);

        await using var db = _db.CreateContext(TenantId);
        var shown = (await db.StateSpans.AsNoTracking().Where(s => !s.IsDuplicate).ToListAsync())
            .Select(s => StateSpanMapper.ToDomainModel(s).Id!);
        _held.Should().ContainSingle();
        _held.Should().BeEquivalentTo(shown);
    }

    /// <summary>The edit still takes its copy for hidden, and its delete of it reaches the client last.</summary>
    [Fact]
    public async Task An_edit_of_a_hidden_copy_that_a_delete_promotes_meanwhile_leaves_the_dose()
    {
        var first = await Boluses().CreateAsync(Bolus(Pump), WriteOrigin.Live);
        var second = await Boluses().CreateAsync(Bolus(OtherPump), WriteOrigin.Live);
        _sent.Clear();
        var writer = Boluses(new Between(
            WriteStep.BeforeTheEvent,
            () => Boluses().DeleteFromSourceAsync(Pump, [first.LegacyId!], WriteOrigin.Live)));

        second.Insulin = 2.5;
        await writer.UpdateAsync(second.Id, second, WriteOrigin.Live);

        _sent.TakeLast(2).Should().Equal(("delete", second.Id.ToString()), ("update", second.Id.ToString()));
        await HoldsTheBolusShownAsync();
    }

    [Fact]
    public async Task An_edit_of_a_span_that_another_edit_moves_to_another_list_leaves_it_in_that_list_alone()
    {
        var id = (await Spans().UpsertStateSpanAsync(Override(Pump), WriteOrigin.Live)).Id!;
        var moved = Override(Pump);
        moved.Category = StateSpanCategory.DataExclusion;
        moved.State = nameof(DataExclusionState.UserMarked);
        var edited = Override(Pump);
        edited.Metadata = new Dictionary<string, object> { ["reason"] = "Cycling" };
        var writer = Spans(new Between(
            WriteStep.BeforeTheEvent, () => Spans().UpdateStateSpanAsync(id, moved, WriteOrigin.Live)));

        await writer.UpdateStateSpanAsync(id, edited, WriteOrigin.Live);

        _lists.Should().Equal((RealtimeCategories.Glucose, id));
    }

    /// <summary>A row of each type clients follow, by its id and the time it was deleted.</summary>
    private static readonly IReadOnlyDictionary<Type, Func<Guid, DateTime?, object>> Rows =
        new Dictionary<Type, Func<Guid, DateTime?, object>>
        {
            [typeof(SensorGlucose)] = (id, deleted) => new SensorGlucoseEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(MeterGlucose)] = (id, deleted) => new MeterGlucoseEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(Calibration)] = (id, deleted) => new CalibrationEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(Bolus)] = (id, deleted) => new BolusEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(CarbIntake)] = (id, deleted) => new CarbIntakeEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(BGCheck)] = (id, deleted) => new BGCheckEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(BolusCalculation)] = (id, deleted) => new BolusCalculationEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(BasalInjection)] = (id, deleted) => new BasalInjectionEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(TempBasal)] = (id, deleted) => new TempBasalEntity { Origin = nameof(TempBasalOrigin.Algorithm), Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(Note)] = (id, deleted) => new NoteEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(DeviceEvent)] = (id, deleted) => new DeviceEventEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(ApsSnapshot)] = (id, deleted) => new ApsSnapshotEntity { AidAlgorithm = nameof(AidAlgorithm.Loop), Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(PumpSnapshot)] = (id, deleted) => new PumpSnapshotEntity { Id = id, Timestamp = At, DeletedAt = deleted },
            [typeof(UploaderSnapshot)] = (id, deleted) => new UploaderSnapshotEntity { Id = id, Timestamp = At, DeletedAt = deleted },
        };

    public static TheoryData<Type, bool> Followed
    {
        get
        {
            var data = new TheoryData<Type, bool>();
            foreach (var type in typeof(IV4Record).Assembly.GetTypes().Where(type => V4BroadcastMap.TryGet(type, out _, out _)))
            {
                data.Add(type, false);
                data.Add(type, true);
            }

            return data;
        }
    }

    /// <summary>The other write commits and sends its events before the first event of this one.</summary>
    [Theory]
    [MemberData(nameof(Followed))]
    public async Task An_edit_that_another_write_overtakes_ends_as_the_record_is_stored(Type type, bool deleted)
    {
        var id = Guid.CreateVersion7();
        await using (var db = _db.CreateContext(TenantId))
        {
            db.Add(Rows[type](id, deleted ? At : null));
            await db.SaveChangesAsync();
        }

        var given = (IV4Record)Activator.CreateInstance(type)!;
        given.Id = id;
        var writer = new SignalRRecordChangeSubscriber(_broadcast.Object, Corrections(_contexts));
        NoteByAnother(id);

        await writer.OnChangedAsync(
            new RecordsChanged([new RecordTypeChange(type, WriteOrigin.Live, [], [given], [])]), CancellationToken.None);

        _sent.Should().Equal(("update", id.ToString()), (deleted ? "delete" : "update", id.ToString()));
        if (!deleted)
            _last!.Timestamp.Should().Be(At, "the last event carries the record as it is stored");
    }

    /// <summary>The other write linked the reading as a copy, which reads hide. A reading of a second sensor they show.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_edited_reading_that_another_write_hides_ends_as_deleted(bool copy)
    {
        var (shown, edited) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await using (var db = _db.CreateContext(TenantId))
        {
            db.AddRange(
                new SensorGlucoseEntity { Id = shown, Timestamp = At },
                new SensorGlucoseEntity { Id = edited, Timestamp = At, IsSecondaryStream = !copy });
            await db.SaveChangesAsync();
            if (copy)
                await DuplicateGroups.LinkAsync(db, RecordType.SensorGlucose, shown, edited);
        }

        var writer = new SignalRRecordChangeSubscriber(_broadcast.Object, Corrections(_contexts));
        NoteByAnother(edited);

        await writer.OnChangedAsync(
            RecordsChanged.Of(WriteOrigin.Live, updated: [new SensorGlucose { Id = edited, Timestamp = At }]), CancellationToken.None);

        _sent.Select(s => s.Action).Should().Equal("update", copy ? "delete" : "update");
    }

    [Fact]
    public async Task A_write_nothing_overlapped_reads_no_record_again()
    {
        await Boluses().CreateAsync(Bolus(Pump), WriteOrigin.Live);
        var unread = new Mock<INocturneDbContextFactory>(MockBehavior.Strict);

        await Boluses(corrections: unread.Object).CreateAsync(Bolus(OtherPump), WriteOrigin.Live);

        await HoldsTheBolusShownAsync();
    }

    [Fact]
    public async Task An_import_sends_and_notes_nothing()
    {
        await Boluses().CreateAsync(Bolus(Pump), WriteOrigin.Backfill);
        await Spans().UpsertStateSpanAsync(Override(Pump), WriteOrigin.Backfill);

        _sent.Should().BeEmpty();
        (_recent.Count + _recentReadings.Count).Should().Be(0);
    }

    /// <summary>The bolus repository of a request of its own.</summary>
    private BolusRepository Boluses(Between? between = null, INocturneDbContextFactory? corrections = null) => new(
        _contexts, new InterruptedLinker(DeduplicationModules.Linker(_contexts), between), new TestAuditActor(),
        NullLogger<BolusRepository>.Instance,
        new SubscribersPublisher(
            new InterruptedAnnouncement(between),
            new SignalRRecordChangeSubscriber(_broadcast.Object, Corrections(corrections ?? _contexts))));

    /// <summary>The span repository of a request of its own.</summary>
    private StateSpanRepository Spans(Between? between = null) => new(
        _contexts, new InterruptedLinker(DeduplicationModules.Linker(_contexts), between), new TestAuditActor(),
        NullLogger<StateSpanRepository>.Instance,
        new SubscribersPublisher(
            new InterruptedAnnouncement(between),
            new StateSpanRecordChangeSubscriber(_broadcast.Object, Corrections(_contexts))));

    private StoredRecordCorrections Corrections(INocturneDbContextFactory contexts) => new(
        OfARequest(_recent), OfARequest(_recentReadings), contexts);

    private static OverlappingWrites OfARequest(RecentWrites recent) =>
        new(recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);

    private void NoteByAnother(Guid row)
    {
        OfARequest(_recent).Note([row]);
        OfARequest(_recentReadings).Note([row]);
    }

    private static Bolus Bolus(string source) =>
        new() { Timestamp = At, Insulin = 2.35, DataSource = source, LegacyId = $"{source}-record" };

    private static StateSpan Override(string source) => new()
    {
        Category = StateSpanCategory.Override,
        State = nameof(OverrideState.Custom),
        StartTimestamp = At,
        EndTimestamp = At.AddHours(1),
        Source = source,
        OriginalId = $"{source}-override",
        Metadata = new Dictionary<string, object> { ["reason"] = "Running" },
    };

    private async Task HoldsTheBolusShownAsync()
    {
        await using var db = _db.CreateContext(TenantId);
        var shown = await db.Boluses.AsNoTracking().Where(b => !b.IsDuplicate).Select(b => b.Id).ToListAsync();
        _held.Should().ContainSingle();
        _held.Should().BeEquivalentTo(shown.Select(id => id.ToString()));
    }

    private void Receive(string action, string category, string id)
    {
        _sent.Add((action, id));
        if (action == "delete")
        {
            _held.Remove(id);
            _lists.Remove((category, id));
        }
        else
        {
            _held.Add(id);
            _lists.Add((category, id));
        }
    }

    private static string DocId(object payload) => Prop(payload, "doc") switch
    {
        StateSpan span => span.Id!,
        var record => ((IV4Record)record).Id.ToString(),
    };

    private static object Prop(object payload, string name) =>
        payload.GetType().GetProperty(name)!.GetValue(payload)!;
}
