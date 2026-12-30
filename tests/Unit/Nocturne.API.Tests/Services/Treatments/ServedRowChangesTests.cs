using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A delete that names rows (a pull, a time range, a v4 delete) or a v4 restore leaves a client that applies each event in turn
/// holding what a read serves, and a v4 client is told of each deleted row.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public sealed class ServedRowChangesTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset At = new(2026, 3, 14, 12, 0, 0, TimeSpan.Zero);
    private const string First = DataSources.AndroidAps;
    private const string Second = DataSources.TidepoolConnector;

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly List<(string Action, string Id)> _sent = [];
    private readonly List<string> _writeBack = [];
    private readonly List<(string Id, string Json)> _v1 = [];
    private readonly Dictionary<string, string> _v3 = [];
    private readonly RecordingRecordChangeSubscriber _published = new();
    private readonly FailingReads _failing = new();
    private readonly FailingSubscriber _lost = new();
    private readonly INocturneDbContextFactory _contexts;
    private readonly BolusRepository _boluses;
    private readonly CarbIntakeRepository _carbs;
    private readonly NoteRepository _notes;
    private readonly BolusCalculationRepository _calculations;
    private readonly TempBasalRepository _tempBasals;
    private readonly IV4ToLegacyProjectionService _projection;
    private readonly ServedRowChanges _changes;
    private readonly ITreatmentService _service;
    private readonly IDataEventSink<Treatment> _sink;
    private readonly RecentWrites _recent = new(TimeProvider.System);
    private Func<Task>? _beforeSend;
    private int _uploads;

    public ServedRowChangesTests()
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast.Setup(b => b.BroadcastStorageCreateAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) => ReceiveCreate((Treatment)((StorageDocumentEvent)payload).Doc)).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageUpdateAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) => ReceiveUpdate((Treatment)((StorageDocumentEvent)payload).Doc)).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageDeleteAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) => ReceiveDelete(((StorageDeleteEvent)payload).Identifier!)).Returns(Task.CompletedTask);

        var writeBack = new Mock<IDataEventSink<Treatment>>();
        writeBack.Setup(s => s.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Treatment>, CancellationToken>((items, _) => _writeBack.AddRange(items.Select(t => t.Id!)))
            .Returns(Task.CompletedTask);
        writeBack.Setup(s => s.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback<Treatment, CancellationToken>((item, _) => _writeBack.Add(item.Id!)).Returns(Task.CompletedTask);

        var foods = new Mock<ITreatmentFoodService>();
        foods.Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .Returns(() => _failing.Next() ? throw new DbUpdateException("lost") : Task.FromResult<IEnumerable<TreatmentFood>>([]));

        _contexts = _db.CreateContext(TenantId).AsFactory();
        var linker = DeduplicationModules.Linker(_contexts);
        var audit = new AuditContext();
        var hiddenCopies = new HiddenTreatmentCopies();
        var changes = new SubscribersPublisher(hiddenCopies, _published, _lost);
        _boluses = new BolusRepository(_contexts, linker, audit, NullLogger<BolusRepository>.Instance, changes);
        _carbs = new CarbIntakeRepository(_contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance, changes);
        _notes = new NoteRepository(_contexts, linker, audit, NullLogger<NoteRepository>.Instance, changes);
        var checks = new BGCheckRepository(_contexts, linker, audit, NullLogger<BGCheckRepository>.Instance, changes);
        var events = new DeviceEventRepository(_contexts, linker, audit, NullLogger<DeviceEventRepository>.Instance, changes);
        _tempBasals = new TempBasalRepository(_contexts, linker, audit, NullLogger<TempBasalRepository>.Instance, changes);
        _calculations = new BolusCalculationRepository(_contexts, linker, audit, NullLogger<BolusCalculationRepository>.Instance, changes);
        var decomposer = TreatmentDecomposerDoubles.Build(
            _contexts, bolus: _boluses, tempBasal: _tempBasals, carbIntake: _carbs, bgCheck: checks, note: _notes,
            deviceEvent: events, bolusCalculation: _calculations, foods: foods.Object, audit: audit, changes: changes);
        var sink = new CompositeDataEventSink<Treatment>(
            [new HeldBack(() => _beforeSend?.Invoke()), new SignalRTreatmentEventSink(broadcast.Object), writeBack.Object]);
        _sink = sink;
        _projection = new V4ToLegacyProjectionService(
            TestLegacyRepositories.Of(
                boluses: _boluses, carbIntakes: _carbs, bgChecks: checks, notes: _notes, deviceEvents: events,
                tempBasals: _tempBasals, bolusCalculations: _calculations),
            foods.Object, _contexts, NullLogger<V4ToLegacyProjectionService>.Instance);
        var services = WritingTreatmentService.TurnOfItsOwn();
        _changes = new ServedRowChanges(_projection, sink, services, NullLogger<ServedRowChanges>.Instance, Scope());
        _service = WritingTreatmentService.Over(
            decomposer, _tempBasals, _boluses, _carbs, checks, _notes, events, _calculations, _contexts, foods.Object, sink, hiddenCopies,
            services: services);
    }

    public void Dispose() => _db.Dispose();

    public static TheoryData<string> Types => ["Correction Bolus", "Carb Correction", "Temp Basal", "BG Check", "Note"];

    [Theory]
    [MemberData(nameof(Types))]
    public async Task A_treatment_a_pull_deletes_is_taken_from_clients(string eventType)
    {
        var upload = Dose(eventType, First);
        var stays = Dose(eventType, First, minutes: 60);
        await UploadAsync(upload, stays);

        (await PullDeletesAsync(First, upload)).Should().Be(1);

        _sent.Should().ContainSingle().Which.Action.Should().Be("delete");
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_pulls_delete_that_fails_after_its_commit_is_still_told()
    {
        var dose = Dose("Correction Bolus", First);
        await UploadAsync(dose);
        _lost.Fails = true;

        var pull = () => PullDeletesAsync(First, dose);

        await pull.Should().ThrowAsync<InvalidOperationException>();
        _sent.Select(s => s.Action).Should().Equal("delete");
        await HoldsWhatReadsServeAsync(0);
    }

    [Fact]
    public async Task A_pull_that_deletes_nothing_sends_nothing()
    {
        await UploadAsync(Dose("Correction Bolus", First));

        (await _service.DeleteFromSourceAsync(First, new HashSet<string> { "absent" })).Should().Be(0);

        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Carb Correction")]
    [InlineData("Temp Basal")]
    public async Task A_dose_a_copy_serves_under_another_id_is_replaced(string eventType)
    {
        var held = Dose(eventType, First);
        await UploadAsync(held);
        await UploadAsync(Dose(eventType, Second));
        _v3.Should().ContainSingle();
        var before = _v3.Keys.Single();

        await PullDeletesAsync(First, held);

        _sent.Select(s => s.Action).Should().Equal("delete", "create");
        _v3.Keys.Should().ContainSingle().Which.Should().NotBe(before);
        await HoldsWhatReadsServeAsync(1);
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Carb Correction")]
    public async Task A_dose_a_copy_still_serves_under_its_id_stays(string eventType)
    {
        await UploadAsync(Dose(eventType, First));
        var copy = Dose(eventType, Second);
        await UploadAsync(copy);
        var before = _v3.Keys.Single();

        await PullDeletesAsync(Second, copy);

        _sent.Should().NotContain(s => s.Action != "update");
        _v3.Keys.Should().Equal(before);
        await HoldsWhatReadsServeAsync(1);
    }

    /// <summary>The app's carbs were a treatment of their own only while the pump's bolus stood for the app's.</summary>
    [Fact]
    public async Task Carbs_served_apart_join_the_meal_whose_bolus_a_pull_brings_back()
    {
        var pump = Dose("Correction Bolus", First);
        await UploadAsync(pump);
        await UploadAsync(Dose("Meal Bolus", Second));

        await PullDeletesAsync(First, pump);

        await HoldsWhatReadsServeAsync(1);
        Held().Sum(t => t.Carbs).Should().Be(24);
        Held().Sum(t => t.Insulin).Should().Be(2.35);
    }

    [Fact]
    public async Task A_time_range_takes_its_treatments_from_clients_and_leaves_the_others()
    {
        await UploadAsync(Dose("Meal Bolus", First), Dose("Temp Basal", First), Dose("Note", First), Dose("Correction Bolus", First, minutes: 60));

        await _service.DeleteTreatmentsAsync(Window(At.AddMinutes(-1), At.AddMinutes(1)));

        _sent.Select(s => s.Action).Should().Equal("delete", "delete", "delete");
        await HoldsWhatReadsServeAsync(1);
    }

    /// <summary>More rows than one read takes, and more than the audited deletes name one by one.</summary>
    [Fact]
    public async Task A_long_time_range_takes_every_treatment_from_clients()
    {
        const int count = ServedRowChanges.RowsPerRead + 50;
        await UploadAsync([.. Enumerable.Range(0, count).Select(i => Dose("Carb Correction", First, minutes: -10 * i))]);

        await _service.DeleteTreatmentsAsync(Window(At.AddYears(-1), At.AddMinutes(1)));

        _sent.Count(s => s.Action == "delete").Should().Be(count);
        await HoldsWhatReadsServeAsync(0);
        _published.Batches.SelectMany(b => b.Changes).Where(c => c.RecordType == typeof(CarbIntake))
            .Should().OnlyContain(c => c.Deleted.Count == 0, "a v4 client reads again instead of taking that many events");
    }

    [Fact]
    public async Task A_dose_that_enters_a_time_range_while_its_delete_waits_is_taken_from_clients()
    {
        await UploadAsync(Dose("Correction Bolus", First), Dose("Correction Bolus", First, minutes: 60));
        var later = await SingleIdAsync(db => db.Boluses.OrderByDescending(b => b.Timestamp).Take(1).Select(b => b.Id));
        var release = new TaskCompletionSource();
        var underWay = DeleteAsync(typeof(Bolus), later, () => release.Task);
        var range = _service.DeleteTreatmentsAsync(Window(At.AddMinutes(-20), At.AddMinutes(1)));
        range.IsCompleted.Should().BeFalse("the write under way has its turn");
        await UploadAsync(Dose("Carb Correction", First, minutes: -10));

        release.SetResult();
        await underWay;
        await range;

        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_copy_outside_the_time_range_is_sent()
    {
        await UploadAsync(Dose("Correction Bolus", First));
        await UploadAsync(Dose("Correction Bolus", Second, minutes: 0.5));
        _v3.Should().ContainSingle();

        await _service.DeleteTreatmentsAsync(Window(At.AddMinutes(-1), At.AddSeconds(10)));

        await HoldsWhatReadsServeAsync(1);
        _sent.Select(s => s.Action).Should().Equal("delete", "create");
    }

    [Fact]
    public async Task A_v4_delete_of_a_meals_bolus_leaves_its_carbs_as_a_treatment_of_their_own()
    {
        await UploadAsync(Dose("Meal Bolus", First));
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));

        await DeleteAsync(typeof(Bolus), bolus, () => _boluses.DeleteAsync(bolus, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("delete", "create");
        await HoldsWhatReadsServeAsync(1);
        Held().Sum(t => t.Insulin ?? 0).Should().Be(0);
    }

    [Fact]
    public async Task A_v4_delete_of_a_meals_carbs_leaves_its_bolus_under_the_id_held()
    {
        await UploadAsync(Dose("Meal Bolus", First));
        var carbs = await SingleIdAsync(db => db.CarbIntakes.Select(c => c.Id));

        await DeleteAsync(typeof(CarbIntake), carbs, () => _carbs.DeleteAsync(carbs, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("update");
        await HoldsWhatReadsServeAsync(1);
        Held().Sum(t => t.Carbs ?? 0).Should().Be(0);
    }

    /// <summary>The entry dialog deletes the parts of a meal, and restores them, in requests of their own at once.</summary>
    [Fact]
    public async Task A_meal_whose_halves_are_deleted_and_restored_at_once_is_told_as_reads_serve_it()
    {
        await UploadAsync(Dose("Meal Bolus", First));
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));
        var carbs = await SingleIdAsync(db => db.CarbIntakes.Select(c => c.Id));

        await AtOnceAsync(
            (typeof(Bolus), bolus, () => _boluses.DeleteAsync(bolus, WriteOrigin.Live)),
            (typeof(CarbIntake), carbs, () => _carbs.DeleteAsync(carbs, WriteOrigin.Live)));

        await HoldsWhatReadsServeAsync(0);

        await AtOnceAsync(
            (typeof(Bolus), bolus, () => _boluses.RestoreAsync(bolus, WriteOrigin.Live)),
            (typeof(CarbIntake), carbs, () => _carbs.RestoreAsync(carbs, WriteOrigin.Live)));

        await HoldsWhatReadsServeAsync(1);
    }

    /// <summary>The first commits, and is told, once the second has read what clients hold, or cannot; then the second commits.</summary>
    private async Task AtOnceAsync((Type Model, Guid Id, Func<Task> Write) first, (Type Model, Guid Id, Func<Task> Write) second)
    {
        var firstRead = new TaskCompletionSource();
        var secondRead = new TaskCompletionSource();
        var one = DeleteAsync(first.Model, first.Id, async () =>
        {
            firstRead.SetResult();
            await Task.WhenAny(secondRead.Task, Task.Delay(TimeSpan.FromMilliseconds(500)));
            await first.Write();
        });
        await firstRead.Task;
        var other = DeleteAsync(second.Model, second.Id, async () =>
        {
            secondRead.SetResult();
            await one;
            await second.Write();
        });
        await Task.WhenAll(one, other);
    }

    /// <summary>
    /// Two writes that both go on without their turn, of any two rows of a treatment or of one row, in every order of
    /// their steps.
    /// </summary>
    [Theory]
    [InlineData(Setup.Meal)]
    [InlineData(Setup.MealWithACopyOfItsBolus)]
    [InlineData(Setup.MealWithACopyOfItsCarbs)]
    [InlineData(Setup.MealWithTwoCarbs)]
    [InlineData(Setup.MealOfTwoSources)]
    [InlineData(Setup.DoseWithNotes)]
    [InlineData(Setup.DoseWithACopyThatIsWithdrawn)]
    [InlineData(Setup.DoseWithItsCalculation)]
    public async Task Two_writes_out_of_turn_are_told_as_reads_serve_them(Setup setup)
    {
        var rows = await StoreAsync(setup);
        for (var first = 0; first < rows.Count; first++)
        {
            for (var second = first; second < rows.Count; second++)
            {
                foreach (var order in Orders("ab"))
                {
                    // The second time from the other state, live or deleted.
                    await OutOfTurnAsync(order, rows[first], rows[second]);
                    await OutOfTurnAsync(order, rows[first], rows[second]);
                }

                await DeleteAsync(rows[second].Model, rows[second].Id, rows[second].WriteAsync);
            }
        }
    }

    /// <summary>The entry dialog sends a request for each part of a meal.</summary>
    [Fact]
    public async Task Three_writes_out_of_turn_are_told_as_reads_serve_them()
    {
        var rows = await StoreAsync(Setup.MealWithTwoCarbs);

        foreach (var order in Orders("abc").Where((_, i) => i % 17 == 0))
        {
            await OutOfTurnAsync(order, [.. rows]);
            await OutOfTurnAsync(order, [.. rows]);
        }
    }

    /// <summary>A write reads what it is to tell once the sends of the one before it have ended.</summary>
    [Fact]
    public async Task A_write_out_of_turn_waits_for_the_sends_of_another()
    {
        var rows = await StoreAsync(Setup.Meal);
        var sending = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _beforeSend = () =>
        {
            _beforeSend = null;
            sending.SetResult();
            return release.Task;
        };
        var first = WriteOutOfTurnAsync(rows[0]);
        await sending.Task;

        var second = WriteOutOfTurnAsync(rows[1]);
        await Task.WhenAny(second, Task.Delay(TimeSpan.FromMilliseconds(200)));

        second.IsCompleted.Should().BeFalse();
        _sent.Should().BeEmpty();
        release.SetResult();
        await Task.WhenAll(first, second);
        await HoldsWhatReadsServeAsync(0);
    }

    public enum Setup
    {
        Meal,
        MealWithACopyOfItsBolus,
        MealWithACopyOfItsCarbs,
        MealWithTwoCarbs,
        MealOfTwoSources,
        DoseWithNotes,

        /// <summary>The notes came with the older copy. The leading one is taken back alone, by its source.</summary>
        DoseWithACopyThatIsWithdrawn,
        DoseWithItsCalculation,
    }

    /// <summary>The rows of the treatment stored.</summary>
    private async Task<List<IRow>> StoreAsync(Setup setup)
    {
        if (setup == Setup.DoseWithACopyThatIsWithdrawn)
        {
            var older = Dose("Correction Bolus", Second);
            older.Notes = "before lunch";
            await UploadAsync(older);
        }

        var treatment = setup switch
        {
            Setup.DoseWithACopyThatIsWithdrawn => Dose("Correction Bolus", First),
            Setup.DoseWithNotes => Dose("Correction Bolus", First),
            Setup.DoseWithItsCalculation => Wizard(),
            _ => Dose("Meal Bolus", First),
        };
        treatment.Notes = setup == Setup.DoseWithNotes ? "before lunch" : null;
        await UploadAsync(treatment);
        if (setup == Setup.MealWithACopyOfItsBolus)
            await UploadAsync(Dose("Correction Bolus", Second));
        if (setup == Setup.MealWithACopyOfItsCarbs)
            await UploadAsync(Dose("Carb Correction", Second));
        if (setup == Setup.MealOfTwoSources)
            await UploadAsync(Dose("Meal Bolus", Second));
        if (setup == Setup.MealWithTwoCarbs)
        {
            var bolus = await _boluses.GetByIdAsync(await SingleIdAsync(db => db.Boluses.Select(b => b.Id)));
            await _carbs.CreateAsync(
                new CarbIntake { Timestamp = bolus!.Timestamp, CorrelationId = bolus.CorrelationId, Carbs = 40, DataSource = First, LegacyId = "beside" },
                WriteOrigin.Live);
        }

        await using var db = await _contexts.CreateAsync();
        List<IRow> rows =
        [
            .. (await db.Boluses.Select(b => new { b.Id, b.IsDuplicate }).ToListAsync()).Select(b => new Row<Bolus>(
                _boluses, b.Id,
                setup == Setup.DoseWithACopyThatIsWithdrawn && !b.IsDuplicate
                    ? () => _boluses.InvalidateAsync([], [b.Id], WriteOrigin.Live)
                    : null)),
            .. (await db.CarbIntakes.Select(c => c.Id).ToListAsync()).Select(id => new Row<CarbIntake>(_carbs, id)),
            .. (await db.Notes.Select(n => n.Id).ToListAsync()).Select(id => new Row<Note>(_notes, id)),
            .. (await db.BolusCalculations.Select(c => c.Id).ToListAsync()).Select(id => new Row<BolusCalculation>(_calculations, id)),
        ];
        rows.Should().HaveCount(setup switch
        {
            Setup.MealOfTwoSources => 4,
            Setup.MealWithACopyOfItsBolus or Setup.MealWithACopyOfItsCarbs or Setup.MealWithTwoCarbs or Setup.DoseWithACopyThatIsWithdrawn => 3,
            _ => 2,
        });
        await ReloadAsync();
        return rows;
    }

    /// <summary>Every order of the steps of <paramref name="writes"/>, each its first read, its commit and its telling.</summary>
    private static List<string> Orders(string writes)
    {
        const int steps = 3;
        List<string> orders = [""];
        for (var step = 0; step < writes.Length * steps; step++)
            orders = [.. orders.SelectMany(o => writes.Where(write => o.Count(c => c == write) < steps).Select(write => o + write))];
        return orders;
    }

    private async Task OutOfTurnAsync(string order, params IRow[] rows)
    {
        _sent.Clear();
        var before = _v1.Select(d => d.Json).ToList();
        var writes = rows.Select(row => new Steps(steps => WriteOutOfTurnAsync(row, steps))).ToList();
        foreach (var write in order)
            await writes[write - 'a'].NextAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await Task.WhenAll(writes.Select(write => write.Write));

        var count = (await _service.GetTreatmentsAsync(find: null, count: 5_000)).Count();
        await HoldsWhatReadsServeAsync(
            count, $"in order {order} of {string.Join(", ", rows.Select(row => row.Id))}, from {string.Join(" and ", before)}, told {string.Join(", ", _sent)}"
                .Replace("{", "{{").Replace("}", "}}"));
    }

    /// <summary>A request's write, which has a turn of its own and so waits for no other.</summary>
    private async Task WriteOutOfTurnAsync(IRow row, Steps? steps = null) =>
        await new ServedRowChanges(
                _projection, _sink, WritingTreatmentService.TurnOfItsOwn(), NullLogger<ServedRowChanges>.Instance, Scope())
            .AnnounceAsync(
                () => Task.FromResult<IReadOnlyCollection<StoredTreatmentRow>>([new StoredTreatmentRow(row.Model, row.Id)]),
                async () =>
                {
                    if (steps is not null)
                        await steps.PauseAsync();
                    await row.WriteAsync();
                    if (steps is not null)
                        await steps.PauseAsync();
                    return true;
                },
                CancellationToken.None);

    private OverlappingWrites Scope() =>
        new(_recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);

    /// <summary>The clients read again.</summary>
    private async Task ReloadAsync()
    {
        _v1.Clear();
        _v3.Clear();
        foreach (var treatment in await _service.GetTreatmentsAsync(find: null, count: 5_000))
            ReceiveCreate(treatment);
        _sent.Clear();
    }

    private interface IRow
    {
        Type Model { get; }

        Guid Id { get; }

        /// <summary>Deletes the row, or restores it when it is deleted by then.</summary>
        Task WriteAsync();
    }

    private sealed class Row<T>(IV4Repository<T> repository, Guid id, Func<Task>? withdraw = null) : IRow
        where T : class, IV4Record
    {
        public Type Model => typeof(T);

        public Guid Id => id;

        public async Task WriteAsync()
        {
            if (await repository.GetByIdAsync(id) is null)
                await repository.RestoreAsync(id, WriteOrigin.Live);
            else
                await (withdraw?.Invoke() ?? repository.DeleteAsync(id, WriteOrigin.Live));
        }
    }

    /// <summary>Runs a write from one pause to the next.</summary>
    private sealed class Steps
    {
        private TaskCompletionSource _go = NewSignal();
        private TaskCompletionSource _paused = NewSignal();

        public Steps(Func<Steps, Task> write) => Write = StartAsync(write);

        public Task Write { get; }

        public async Task PauseAsync()
        {
            var go = _go;
            _paused.SetResult();
            await go.Task;
        }

        /// <summary>Ends at the next pause, or with the write.</summary>
        public async Task NextAsync()
        {
            if (Write.IsCompleted)
                return;

            await _paused.Task;
            var go = _go;
            (_go, _paused) = (NewSignal(), NewSignal());
            go.SetResult();
            await Task.WhenAny(_paused.Task, Write);
        }

        private async Task StartAsync(Func<Steps, Task> write)
        {
            await PauseAsync();
            await write(this);
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [Fact]
    public async Task A_v4_delete_of_a_doses_note_updates_the_dose()
    {
        var dose = Dose("Correction Bolus", First);
        dose.Notes = "before lunch";
        await UploadAsync(dose);
        var note = await SingleIdAsync(db => db.Notes.Select(n => n.Id));

        await DeleteAsync(typeof(Note), note, () => _notes.DeleteAsync(note, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("update");
        await HoldsWhatReadsServeAsync(1);
        Held().Single().Notes.Should().BeNull();
    }

    [Fact]
    public async Task A_v4_delete_of_a_dose_leaves_the_note_beside_it_as_a_treatment_of_its_own()
    {
        var dose = Dose("Correction Bolus", First);
        dose.Notes = "before lunch";
        await UploadAsync(dose);
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));

        await DeleteAsync(typeof(Bolus), bolus, () => _boluses.DeleteAsync(bolus, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("delete", "create");
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_v4_delete_of_a_dose_tells_nothing_of_the_note_a_member_entered_with_it()
    {
        await UploadAsync(Dose("Correction Bolus", First));
        Guid? group;
        await using (var db = await _contexts.CreateAsync())
            group = await db.Boluses.Select(b => b.CorrelationId).SingleAsync();
        var note = await _notes.CreateAsync(new Note { Timestamp = At.UtcDateTime, Text = "pizza", CorrelationId = group }, WriteOrigin.Live);
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));

        await DeleteAsync(typeof(Bolus), bolus, () => _boluses.DeleteAsync(bolus, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("delete");
        (await _projection.GetServedRowsAsync([bolus, note.Id])).InPlaceOf.Should().BeEmpty();
    }

    [Fact]
    public async Task A_v4_delete_and_restore_of_a_doses_calculation_update_the_dose()
    {
        await UploadAsync(Wizard());
        var calculation = await SingleIdAsync(db => db.BolusCalculations.Select(c => c.Id));

        await DeleteAsync(typeof(BolusCalculation), calculation, () => _calculations.DeleteAsync(calculation, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("update");
        await HoldsWhatReadsServeAsync(1);
        Held().Single().InsulinOnBoard.Should().BeNull();

        await DeleteAsync(typeof(BolusCalculation), calculation, () => _calculations.RestoreAsync(calculation, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("update", "update");
        await HoldsWhatReadsServeAsync(1);
        Held().Single().InsulinOnBoard.Should().Be(0.7);
    }

    [Fact]
    public async Task A_v4_delete_of_a_dose_leaves_its_calculation_as_a_treatment_of_its_own()
    {
        await UploadAsync(Wizard());
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));

        await DeleteAsync(typeof(Bolus), bolus, () => _boluses.DeleteAsync(bolus, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("delete", "create");
        await HoldsWhatReadsServeAsync(1);
        Held().Sum(t => t.Insulin ?? 0).Should().Be(0);
    }

    [Fact]
    public async Task A_v4_delete_and_restore_of_the_extended_part_of_a_combo_bolus_update_the_dose()
    {
        await UploadAsync(Combo());
        var extended = await SingleIdAsync(db => db.TempBasals.Select(t => t.Id));

        await DeleteAsync(typeof(TempBasal), extended, () => _tempBasals.DeleteAsync(extended, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("update");
        await HoldsWhatReadsServeAsync(1);
        Held().Single().Relative.Should().BeNull();

        await DeleteAsync(typeof(TempBasal), extended, () => _tempBasals.RestoreAsync(extended, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("update", "update");
        await HoldsWhatReadsServeAsync(1);
        Held().Single().Relative.Should().Be(1.5);
    }

    [Fact]
    public async Task A_v4_delete_and_restore_of_a_combo_boluss_dose_leave_and_take_back_its_extended_part()
    {
        await UploadAsync(Combo());
        var held = Held().Single().Id;
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));

        await DeleteAsync(typeof(Bolus), bolus, () => _boluses.DeleteAsync(bolus, WriteOrigin.Live));

        _sent.Select(s => s.Action).Should().Equal("delete", "create");
        await HoldsWhatReadsServeAsync(1);
        Held().Single().Relative.Should().Be(1.5);
        Held().Single().Id.Should().NotBe(held);

        await DeleteAsync(typeof(Bolus), bolus, () => _boluses.RestoreAsync(bolus, WriteOrigin.Live));

        await HoldsWhatReadsServeAsync(1);
        Held().Single().Id.Should().Be(held);
    }

    [Fact]
    public async Task A_time_range_takes_a_combo_bolus_as_one_treatment()
    {
        await UploadAsync(Combo());

        (await _service.DeleteTreatmentsAsync(Window(At.AddMinutes(-1), At.AddMinutes(1)))).Should().Be(1);

        _sent.Select(s => s.Action).Should().Equal("delete");
        await HoldsWhatReadsServeAsync(0);
    }

    [Fact]
    public async Task A_v4_delete_of_a_span_takes_its_treatment_from_clients()
    {
        var span = await AddSpanAsync("override-1", First);

        await DeleteAsync(typeof(StateSpan), span, async () =>
        {
            await using var db = await _contexts.CreateAsync();
            await db.StateSpans.Where(s => s.Id == span).ExecuteUpdateAsync(s => s.SetProperty(e => e.DeletedAt, DateTime.UtcNow));
        });

        _sent.Should().Equal(("delete", span.ToString()));
    }

    [Fact]
    public async Task A_delete_that_fails_takes_nothing_from_clients()
    {
        await UploadAsync(Dose("Correction Bolus", First));
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));

        var failing = () => DeleteAsync(typeof(Bolus), bolus, () => throw new KeyNotFoundException());

        await failing.Should().ThrowAsync<KeyNotFoundException>();
        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_that_fails_after_its_commit_is_still_told()
    {
        await UploadAsync(Dose("Correction Bolus", First));
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));

        var failing = () => DeleteAsync(typeof(Bolus), bolus, async () =>
        {
            await _boluses.DeleteAsync(bolus, WriteOrigin.Live);
            throw new OperationCanceledException();
        });

        await failing.Should().ThrowAsync<OperationCanceledException>();
        _sent.Select(s => s.Action).Should().Equal("delete");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_read_that_fails_stops_no_delete_and_guesses_nothing(int failingRead)
    {
        var dose = Dose("Carb Correction", First);
        await UploadAsync(dose);
        _failing.FailOn(failingRead);

        // The second read finds no carbs, so a copy keeps it reading some.
        if (failingRead == 2)
        {
            await UploadAsync(Dose("Carb Correction", Second, minutes: 0.5));
            _failing.FailOn(failingRead);
        }

        await _service.DeleteTreatmentsAsync(Window(At.AddMinutes(-1), At.AddSeconds(10)));

        await using var db = await _contexts.CreateAsync();
        (await db.CarbIntakes.CountAsync()).Should().Be(failingRead - 1);
        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Write_back_is_told_of_no_delete_and_no_copy_that_takes_its_place()
    {
        var held = Dose("Correction Bolus", First);
        await UploadAsync(held);
        await UploadAsync(Dose("Correction Bolus", Second));
        _writeBack.Clear();

        await PullDeletesAsync(First, held);
        await _service.DeleteTreatmentsAsync(Window(At.AddMinutes(-1), At.AddMinutes(1)));

        _writeBack.Should().BeEmpty();
    }

    [Fact]
    public async Task A_v4_client_is_told_of_each_row_a_pull_deletes_and_of_the_copy_shown_for_it()
    {
        var held = Dose("Correction Bolus", First);
        await UploadAsync(held);
        await UploadAsync(Dose("Correction Bolus", Second));
        List<Guid> rows;
        await using (var db = await _contexts.CreateAsync())
            rows = await db.Boluses.OrderBy(b => b.IsDuplicate).Select(b => b.Id).ToListAsync();

        await PullDeletesAsync(First, held);

        var change = LiveChanges().Should().ContainSingle(c => c.RecordType == typeof(Bolus)).Subject;
        change.Deleted.Cast<Bolus>().Should().ContainSingle().Which.LegacyId.Should().Be(_keys[held]);
        change.Updated.Cast<Bolus>().Select(b => b.Id).Concat(change.Deleted.Cast<Bolus>().Select(b => b.Id))
            .Should().BeEquivalentTo(rows);
    }

    [Fact]
    public async Task A_v4_client_is_told_of_the_rows_a_v1_delete_and_a_time_range_take()
    {
        await UploadAsync(Dose("Meal Bolus", First), Dose("Correction Bolus", First, minutes: 60));

        await _service.DeleteTreatmentAsync(Id("Meal Bolus"));
        LiveChanges().Where(c => c.Deleted.Count == 1).Select(c => c.RecordType)
            .Should().BeEquivalentTo([typeof(Bolus), typeof(CarbIntake)]);

        _published.Batches.Clear();
        await _service.DeleteTreatmentsAsync(Window(At.AddMinutes(30), At.AddMinutes(90)));
        LiveChanges().Should().ContainSingle(c => c.Deleted.Count == 1).Which.RecordType.Should().Be(typeof(Bolus));
    }

    [Fact]
    public async Task A_v4_client_is_told_of_the_carbs_an_edit_takes_out_of_a_meal()
    {
        await UploadAsync(Dose("Meal Bolus", First));

        await _service.PatchTreatmentAsync(Id("Meal Bolus"), JsonSerializer.SerializeToElement(new { carbs = (double?)null }));

        LiveChanges().Should().ContainSingle(c => c.RecordType == typeof(CarbIntake) && c.Deleted.Count == 1);
        await HoldsWhatReadsServeAsync(1);
    }

    [Theory]
    [InlineData("Correction Bolus", null)]
    [InlineData("Correction Bolus", "before lunch")]
    [InlineData("Meal Bolus", null)]
    public async Task A_bolus_deleted_and_restored_is_what_clients_hold_again(string eventType, string? notes)
    {
        var dose = Dose(eventType, First);
        dose.Notes = notes;
        await UploadAsync(dose);
        var before = _v3.ToDictionary();
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));

        await DeleteAsync(typeof(Bolus), bolus, () => _boluses.DeleteAsync(bolus, WriteOrigin.Live));
        await DeleteAsync(typeof(Bolus), bolus, () => _boluses.RestoreAsync(bolus, WriteOrigin.Live));

        await HoldsWhatReadsServeAsync(1);
        _v3.Keys.Should().Equal(before.Keys);
        Held().Sum(t => t.Insulin ?? 0).Should().Be(2.35);
    }

    [Fact]
    public async Task A_restored_group_is_held_once()
    {
        await UploadAsync(Dose("Correction Bolus", First));
        await UploadAsync(Dose("Correction Bolus", Second));
        Guid shown;
        await using (var db = await _contexts.CreateAsync())
            shown = await db.Boluses.Where(b => !b.IsDuplicate).Select(b => b.Id).SingleAsync();

        await DeleteAsync(typeof(Bolus), shown, () => _boluses.DeleteAsync(shown, WriteOrigin.Live));
        await HoldsWhatReadsServeAsync(0);
        await DeleteAsync(typeof(Bolus), shown, () => _boluses.RestoreAsync(shown, WriteOrigin.Live));

        await HoldsWhatReadsServeAsync(1);
    }

    /// <summary>The copy is stored after the delete read what clients hold, and it is what the delete promotes.</summary>
    [Fact]
    public async Task A_copy_stored_while_a_delete_is_under_way_is_sent()
    {
        await UploadAsync(Dose("Correction Bolus", First));
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));

        await DeleteAsync(typeof(Bolus), bolus, async () =>
        {
            var copy = Dose("Correction Bolus", Second);
            await _service.CreateTreatmentsAsync([copy]);
            await _boluses.InvalidateAsync([], [bolus], WriteOrigin.Live);
        });

        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_delete_does_not_wait_for_one_that_ended_before_it()
    {
        await UploadAsync(Dose("Correction Bolus", First));
        var bolus = await SingleIdAsync(db => db.Boluses.Select(b => b.Id));
        var failing = () => DeleteAsync(typeof(Bolus), bolus, () => throw new KeyNotFoundException());
        await failing.Should().ThrowAsync<KeyNotFoundException>();

        var next = () => DeleteAsync(typeof(Bolus), bolus, () => _boluses.DeleteAsync(bolus, WriteOrigin.Live));

        // Below ServedRowChanges.TurnWithin, after which a turn that was never given back is passed over.
        await next.Should().CompleteWithinAsync(TimeSpan.FromSeconds(8));
    }

    /// <summary>The events go to every client of the tenant, so what the writer may not see is told too.</summary>
    [Fact]
    public async Task What_a_history_clamped_writer_changes_is_read_as_no_one()
    {
        var row = new StoredTreatmentRow(typeof(Bolus), Guid.CreateVersion7());
        var old = new Treatment { Id = "t1", RecordId = row.Id, EventType = "Correction Bolus" };
        var asNoOne = new Mock<IV4ToLegacyProjectionService>();
        asNoOne.Setup(p => p.GetServedAroundAsync(It.IsAny<IReadOnlyCollection<StoredTreatmentRow>>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServedRows([row], [row], [old]));
        asNoOne.Setup(p => p.GetServedNowAsync(It.IsAny<ServedRows>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ServedRows([row], [row], []));
        var readers = new List<(bool Clamped, Guid Tenant)>();
        await using var provider = new ServiceCollection()
            .AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor())
            .AddScoped(_ => ReadContext())
            .AddScoped(scope =>
            {
                readers.Add((
                    scope.GetRequiredService<ICategoryReadContext>().IsHistoryClamped,
                    scope.GetRequiredService<ITenantAccessor>().TenantId));
                return asNoOne.Object;
            })
            .BuildServiceProvider();
        await using var writer = provider.CreateAsyncScope();
        writer.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(SettableTenantAccessor.Resolved().Context!);
        writer.ServiceProvider.GetRequiredService<ICategoryReadContext>().ClampMemberHistory();
        var asWriter = new Mock<IV4ToLegacyProjectionService>(MockBehavior.Strict);
        var told = new Mock<IDataEventSink<Treatment>>();
        var changes = new ServedRowChanges(
            asWriter.Object, told.Object, writer.ServiceProvider, NullLogger<ServedRowChanges>.Instance);

        await changes.AnnounceAsync(
            () => Task.FromResult<IReadOnlyCollection<StoredTreatmentRow>>([row]),
            () => Task.FromResult(true),
            CancellationToken.None);

        told.Verify(t => t.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(created => created.Count == 0),
            It.Is<IReadOnlyList<Treatment>>(updated => updated.Count == 0),
            It.Is<IReadOnlyList<Treatment>>(removed => removed.Single() == old && old.IsValid == false),
            It.IsAny<CancellationToken>()), Times.Once);
        readers.Should().NotBeEmpty().And.OnlyContain(r => !r.Clamped && r.Tenant == SettableTenantAccessor.DefaultTenantId);
    }

    private static ICategoryReadContext ReadContext()
    {
        var clamped = false;
        var context = new Mock<ICategoryReadContext>();
        context.Setup(c => c.ClampMemberHistory()).Callback(() => clamped = true);
        context.SetupGet(c => c.IsHistoryClamped).Returns(() => clamped);
        return context.Object;
    }

    private IEnumerable<RecordTypeChange> LiveChanges() =>
        _published.Batches.SelectMany(b => b.Changes).Where(c => c.Origin == WriteOrigin.Live);

    private string Id(string eventType) => Held().Single(t => t.EventType == eventType).Id!;

    private Task DeleteAsync(Type model, Guid id, Func<Task> delete) =>
        _changes.AnnounceAsync(() => Task.FromResult<IReadOnlyCollection<StoredTreatmentRow>>([new StoredTreatmentRow(model, id)]), async () =>
        {
            await delete();
            return true;
        }, CancellationToken.None);

    private Task<int> PullDeletesAsync(string source, Treatment upload) =>
        _service.DeleteFromSourceAsync(source, new HashSet<string> { upload.LegacyId ?? _keys[upload] });

    private static string Window(DateTimeOffset from, DateTimeOffset to) =>
        $"find[created_at][$gte]={from:yyyy-MM-ddTHH:mm:ss.fffZ}&find[created_at][$lte]={to:yyyy-MM-ddTHH:mm:ss.fffZ}";

    private readonly Dictionary<Treatment, string> _keys = new(ReferenceEqualityComparer.Instance);

    private Treatment Wizard()
    {
        var wizard = Dose("Bolus Wizard", First);
        (wizard.Carbs, wizard.InsulinOnBoard) = (null, 0.7);
        return wizard;
    }

    private Treatment Combo()
    {
        var combo = Dose("Combo Bolus", First);
        (combo.Carbs, combo.Relative, combo.Duration) = (null, 1.5, 120);
        return combo;
    }

    private Treatment Dose(string eventType, string source, double minutes = 0)
    {
        var dose = new Treatment
        {
            Id = $"65f0a1b2c3d4e5f6{++_uploads:x8}",
            EventType = eventType,
            Mills = At.AddMinutes(minutes).ToUnixTimeMilliseconds(),
            DataSource = source,
        };
        switch (eventType)
        {
            case "Temp Basal":
                (dose.Absolute, dose.Duration) = (1.2, 30);
                break;
            case "BG Check":
                (dose.Glucose, dose.GlucoseType, dose.Units) = (120, "Finger", "mg/dl");
                break;
            case "Note":
                dose.Notes = "walk";
                break;
            default:
                dose.Insulin = eventType == "Carb Correction" ? null : 2.35;
                dose.Carbs = eventType == "Correction Bolus" ? null : 24;
                break;
        }

        _keys[dose] = dose.Id;
        return dose;
    }

    private async Task UploadAsync(params Treatment[] treatments)
    {
        await _service.CreateTreatmentsAsync(treatments);
        _sent.Clear();
        _published.Batches.Clear();
    }

    private async Task<Guid> AddSpanAsync(string legacyId, string source)
    {
        await using var db = await _contexts.CreateAsync();
        var span = new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyId,
            Source = source,
            Category = nameof(StateSpanCategory.Override),
            State = "Custom",
            StartTimestamp = At.UtcDateTime,
            MetadataJson = """{"collection":"treatments","utcOffset":0}""",
        };
        db.StateSpans.Add(span);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return span.Id;
    }

    private async Task<Guid> SingleIdAsync(Func<NocturneDbContext, IQueryable<Guid>> ids)
    {
        await using var db = await _contexts.CreateAsync();
        return await ids(db).SingleAsync();
    }

    private List<Treatment> Held() => [.. _v3.Values.Select(json => JsonSerializer.Deserialize<Treatment>(json)!)];

    private async Task HoldsWhatReadsServeAsync(int count, string because = "")
    {
        var served = (await _service.GetTreatmentsAsync(find: null, count: 5_000)).Select(Wire).ToList();
        served.Should().HaveCount(count, because);
        _v1.Select(d => d.Json).Should().BeEquivalentTo(served, $"a v1 client applied each event {because}");
        _v3.Values.Should().BeEquivalentTo(served, $"a v3 client applied each event {because}");
    }

    private static string Wire(Treatment document) => JsonSerializer.Serialize(document);

    /// <summary>A v1 client appends a created document, whatever id it has.</summary>
    private void ReceiveCreate(Treatment document)
    {
        _sent.Add(("create", document.Id!));
        _v1.Add((document.Id!, Wire(document)));
        _v3[document.Id!] = Wire(document);
    }

    /// <summary>A v1 client drops an update of a document it does not hold.</summary>
    private void ReceiveUpdate(Treatment document)
    {
        _sent.Add(("update", document.Id!));
        if (_v1.FindIndex(d => d.Id == document.Id) is >= 0 and var at)
            _v1[at] = (document.Id!, Wire(document));
        _v3[document.Id!] = Wire(document);
    }

    private void ReceiveDelete(string id)
    {
        _sent.Add(("delete", id));
        _v1.RemoveAll(d => d.Id == id);
        _v3.Remove(id);
    }

    /// <summary>The extended part was a copy of a temp basal, and another one is stored under the id of that since.</summary>
    [Fact]
    public async Task A_deleted_part_of_a_dose_does_not_take_the_document_of_a_live_temp_basal()
    {
        const string key = "65f0a1b2c3d4e5f6000000aa";
        var dose = new BolusEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At.UtcDateTime, Insulin = 1, CorrelationId = Guid.CreateVersion7() };
        var withdrawn = Basal(key);
        var part = Basal(legacyId: null);
        part.CorrelationId = dose.CorrelationId;
        part.ExtendedBolusRate = 1;
        part.Origin = nameof(TempBasalOrigin.ExtendedBolus);
        withdrawn.SysCreatedAt = part.SysCreatedAt.AddDays(-1);
        withdrawn.DeletedAt = part.DeletedAt = At.UtcDateTime;
        withdrawn.IsDuplicate = true;
        var live = Basal(key);
        await using (var db = _db.CreateContext(TenantId))
        {
            var group = Guid.CreateVersion7();
            db.AddRange(dose, withdrawn, part, live);
            db.LinkedRecords.AddRange(new[] { part, withdrawn }.Select((row, i) => new LinkedRecordEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                CanonicalId = group,
                RecordType = RecordTypeKeys.Key(RecordType.TempBasal),
                RecordId = row.Id,
                SourceTimestamp = At.ToUnixTimeMilliseconds(),
                DataSource = $"source-{i}",
                IsPrimary = i == 0,
            }));
            await db.SaveChangesAsync();
        }

        var served = await _projection.GetServedRowsAsync([dose.Id]);

        served.GoneApart.Select(t => t.Id).Should().Contain(part.Id.ToString()).And.NotContain(key);

        static TempBasalEntity Basal(string? legacyId) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyId,
            Rate = 1,
            Origin = nameof(TempBasalOrigin.Algorithm),
            Timestamp = At.UtcDateTime,
            EndTimestamp = At.UtcDateTime.AddMinutes(30),
            SysCreatedAt = At.UtcDateTime,
        };
    }

    /// <summary>Runs before the clients receive a send.</summary>
    private sealed class HeldBack(Func<Task?> before) : IDataEventSink<Treatment>
    {
        public Task OnServedChangedAsync(
            IReadOnlyList<Treatment> created, IReadOnlyList<Treatment> updated, IReadOnlyList<Treatment> removed, CancellationToken ct) =>
            before() ?? Task.CompletedTask;
    }

    /// <summary>Fails the food read of one carb projection, counted from when it was asked for.</summary>
    private sealed class FailingReads
    {
        private int _left = -1;

        public void FailOn(int read) => _left = read;

        public bool Next() => _left > 0 && --_left == 0;
    }

    /// <summary>Loses what follows a commit once <see cref="Fails"/> is set.</summary>
    private sealed class FailingSubscriber : IRecordChangeSubscriber
    {
        public bool Fails { get; set; }

        public RecordChangeStage Stage => RecordChangeStage.Invalidate;

        public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct) =>
            Fails ? throw new InvalidOperationException("lost") : Task.CompletedTask;
    }
}
