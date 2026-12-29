using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A write of the records treatments are served from, by a V4 client or a connector: a v1 or v3 client that applies
/// each event in turn holds what a read serves, and write-back is told nothing.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TreatmentRecordAnnouncerTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime Now = new(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc);
    private const string Source = DataSources.GlookoConnector;

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));
    private readonly RecentWrites _recent;
    private readonly INocturneDbContextFactory _contexts;
    private readonly List<(string Action, string Id)> _sent = [];
    private readonly List<(string Id, string Json)> _v1 = [];
    private readonly Dictionary<string, string> _v3 = [];
    private readonly List<(string Action, string Id)> _v3Heard = [];
    private readonly List<long> _counts = [];
    private readonly Mock<IDataEventSink<Treatment>> _writeBack = new(MockBehavior.Strict);
    private readonly IDataEventSink<Treatment> _events;
    private bool _readsFail;

    public TreatmentRecordAnnouncerTests()
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast.Setup(b => b.BroadcastStorageCreateAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) =>
            {
                var document = (Treatment)((StorageDocumentEvent)payload).Doc;
                _sent.Add(("create", document.Id!));
                _v1.Add((document.Id!, Wire(document)));
                if (!((StorageDocumentEvent)payload).WithheldFromV3)
                    _v3[document.Id!] = Wire(document);
            }).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageUpdateAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) =>
            {
                var document = (Treatment)((StorageDocumentEvent)payload).Doc;
                _sent.Add(("update", document.Id!));
                if (_v1.FindIndex(d => d.Id == document.Id) is >= 0 and var at)
                    _v1[at] = (document.Id!, Wire(document));
                if (!((StorageDocumentEvent)payload).WithheldFromV3)
                    _v3[document.Id!] = Wire(document);
            }).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageDeleteAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) =>
            {
                if (payload is StorageBulkDeleteEvent bulk)
                {
                    _counts.Add(bulk.DeletedCount);
                    return;
                }

                var delete = (StorageDeleteEvent)payload;
                var id = delete.Identifier!;
                _sent.Add(("delete", id));
                _v1.RemoveAll(d => d.Id == id);
                if (delete.WithheldFromV3)
                    return;
                _v3.Remove(id);
                _v3Heard.Add(("delete", id));
            }).Returns(Task.CompletedTask);
        _writeBack.Setup(s => s.OnServedChangedAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _writeBack.Setup(s => s.OnBulkDeletedAsync(It.IsAny<long>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _events = new CompositeDataEventSink<Treatment>([new SignalRTreatmentEventSink(broadcast.Object), _writeBack.Object]);
        _recent = new RecentWrites(_clock);
        _contexts = _db.CreateContext(TenantId).AsFactory();
    }

    public void Dispose() => _db.Dispose();

    public static TheoryData<string> Kinds => ["bolus", "carbs", "check", "note", "event", "temp"];

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_record_created_through_v4_is_created_for_clients(string kind)
    {
        await new Scope(this).CreateAsync(kind, Now.AddMinutes(-5));

        _sent.Should().ContainSingle().Which.Action.Should().Be("create");
        await HoldsWhatReadsServeAsync(1);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task A_v4_write_is_told_of_however_old_its_record_is(string kind)
    {
        await new Scope(this).CreateAsync(kind, Now.AddDays(-400));

        _sent.Should().ContainSingle().Which.Action.Should().Be("create");
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task Carbs_that_join_a_bolus_update_its_treatment()
    {
        var meal = Guid.NewGuid();
        await new Scope(this).Boluses.CreateAsync(Bolus(Now, meal), WriteOrigin.Live);
        var bolus = _sent.Single().Id;

        await new Scope(this).Carbs.CreateAsync(Carbs(Now, meal), WriteOrigin.Live);

        _sent.Should().Equal(("create", bolus), ("update", bolus));
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_bolus_that_joins_carbs_takes_their_document()
    {
        var meal = Guid.NewGuid();
        await new Scope(this).Carbs.CreateAsync(Carbs(Now, meal), WriteOrigin.Live);
        var carbs = _sent.Single().Id;

        await new Scope(this).Boluses.CreateAsync(Bolus(Now, meal), WriteOrigin.Live);

        _sent.Should().HaveCount(3).And.Contain(("delete", carbs));
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_calculation_that_joins_a_bolus_is_no_treatment_of_its_own()
    {
        var meal = Guid.NewGuid();
        await new Scope(this).Boluses.CreateAsync(Bolus(Now, meal), WriteOrigin.Live);
        var bolus = _sent.Single().Id;

        await new Scope(this).Calculations.CreateAsync(
            new BolusCalculation { Timestamp = Now, CorrelationId = meal, CarbInput = 20, BloodGlucoseInput = 120 }, WriteOrigin.Live);

        _sent.Should().Equal(("create", bolus), ("update", bolus));
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_copy_reads_hide_gives_clients_no_second_dose()
    {
        await new Scope(this).Boluses.CreateAsync(Bolus(Now, source: DataSources.AndroidAps), WriteOrigin.Live);
        _sent.Clear();

        await new Scope(this).Boluses.CreateAsync(Bolus(Now, source: DataSources.TidepoolConnector), WriteOrigin.Live);

        _sent.Should().NotContain(s => s.Action == "create");
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_copy_that_takes_a_dose_over_updates_the_document_clients_hold()
    {
        await new Scope(this).Boluses.CreateAsync(Bolus(Now, source: DataSources.TidepoolConnector), WriteOrigin.Live);
        var held = _sent.Single().Id;
        _sent.Clear();

        await new Scope(this).Boluses.CreateAsync(Bolus(Now, source: DataSources.MyLifeConnector), WriteOrigin.Live);

        _sent.Distinct().Should().Equal(("update", held));
        await HoldsWhatReadsServeAsync(1);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Carbs_that_a_better_source_reports_in_a_meal_leave_their_own_document(bool bolusFirst, bool sync)
    {
        var relayed = Carbs(Now);
        relayed.DataSource = DataSources.TidepoolConnector;
        await new Scope(this).Carbs.CreateAsync(relayed, WriteOrigin.Live);
        var held = _sent.Single().Id;
        var meal = Guid.NewGuid();
        var carbs = Carbs(Now, meal);
        carbs.DataSource = DataSources.MyLifeConnector;

        Func<Scope, Task>[] writes =
        [
            scope => scope.Boluses.BulkCreateAsync([Bolus(Now, meal, DataSources.MyLifeConnector)], WriteOrigin.Live),
            scope => scope.Carbs.BulkCreateAsync([carbs], WriteOrigin.Live),
        ];
        foreach (var write in bolusFirst ? writes : writes.Reverse())
        {
            if (sync)
                await SyncAsync(write);
            else
                await write(new Scope(this));
        }

        _sent.Should().Contain(("delete", held));
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_record_sent_again_updates_its_treatment_once_and_an_unchanged_one_sends_nothing()
    {
        var sent = Bolus(Now, source: Source, key: "dose-1");
        await new Scope(this).Boluses.BulkCreateAsync([sent], WriteOrigin.Live);
        var id = _sent.Single().Id;
        _sent.Clear();

        await new Scope(this).Boluses.BulkCreateAsync([Bolus(Now, source: Source, key: "dose-1")], WriteOrigin.Live);
        _sent.Should().BeEmpty();

        await new Scope(this).Boluses.BulkCreateAsync([Bolus(Now, source: Source, key: "dose-1", insulin: 3)], WriteOrigin.Live);
        _sent.Should().Equal(("update", id));
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task An_edit_that_moves_carbs_to_another_meal_changes_both_meals()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var scope = new Scope(this);
        await scope.Boluses.CreateAsync(Bolus(Now, first), WriteOrigin.Live);
        await scope.Boluses.CreateAsync(Bolus(Now.AddHours(-2), second, insulin: 4), WriteOrigin.Live);
        var carbs = await scope.Carbs.CreateAsync(Carbs(Now, first), WriteOrigin.Live);
        await HoldsWhatReadsServeAsync(2);
        _sent.Clear();

        var edit = new Scope(this);
        carbs.CorrelationId = second;
        await edit.Service.AnnouncingRowsAsync(
            typeof(CarbIntake), () => Task.FromResult<IReadOnlyCollection<Guid>>([carbs.Id]),
            () => edit.Carbs.UpdateAsync(carbs.Id, carbs, WriteOrigin.Live), joins: second);

        _sent.Should().HaveCount(2).And.OnlyContain(s => s.Action == "update");
        await HoldsWhatReadsServeAsync(2);
    }

    /// <summary>A client can store a dose again with the group of carbs it was entered apart from.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_record_sent_again_in_anothers_group_joins_its_meal_and_leaves_no_document(bool bolusMoves)
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        var bolus = Bolus(Now, first, source: Source, key: "dose");
        var carbs = Carbs(Now, second);
        (carbs.DataSource, carbs.SyncIdentifier) = (Source, "carbs");
        await new Scope(this).Boluses.CreateAsync(bolus, WriteOrigin.Live);
        await new Scope(this).Carbs.CreateAsync(carbs, WriteOrigin.Live);
        await HoldsWhatReadsServeAsync(2);

        if (bolusMoves)
            await new Scope(this).Boluses.CreateAsync(Bolus(Now, second, source: Source, key: "dose"), WriteOrigin.Live);
        else
            await new Scope(this).Carbs.CreateAsync(InMeal(carbs, first), WriteOrigin.Live);

        await HoldsWhatReadsServeAsync(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_record_sent_again_in_a_group_of_its_own_leaves_the_rest_of_its_meal_to_clients(bool bulk)
    {
        var meal = Guid.NewGuid();
        await new Scope(this).Boluses.CreateAsync(Bolus(Now, meal, source: Source, key: "dose"), WriteOrigin.Live);
        var carbs = Carbs(Now, meal);
        (carbs.DataSource, carbs.SyncIdentifier) = (Source, "carbs");
        await new Scope(this).Carbs.CreateAsync(carbs, WriteOrigin.Live);
        await HoldsWhatReadsServeAsync(1);

        var alone = Bolus(Now, Guid.NewGuid(), source: Source, key: "dose");
        if (bulk)
            await new Scope(this).Boluses.BulkCreateAsync([alone], WriteOrigin.Live);
        else
            await new Scope(this).Boluses.CreateAsync(alone, WriteOrigin.Live);

        await HoldsWhatReadsServeAsync(2);
    }

    /// <summary>The largest carbs of a meal are the half its bolus is served with, so the old amount and the old group count together.</summary>
    [Theory]
    [InlineData(10, 30, true)]
    [InlineData(10, 30, false)]
    [InlineData(30, 10, true)]
    [InlineData(30, 10, false)]
    public async Task Carbs_sent_again_with_another_amount_in_a_group_of_their_own_are_counted_once(double before, double after, bool bulk)
    {
        var meal = Guid.NewGuid();
        CarbIntake Sent(double amount, Guid group)
        {
            var carbs = Carbs(Now, group);
            (carbs.DataSource, carbs.SyncIdentifier, carbs.Carbs) = (Source, "carbs", amount);
            return carbs;
        }

        await new Scope(this).Boluses.CreateAsync(Bolus(Now, meal), WriteOrigin.Live);
        await new Scope(this).Carbs.CreateAsync(Sent(before, meal), WriteOrigin.Live);
        await new Scope(this).Carbs.CreateAsync(Carbs(Now, meal), WriteOrigin.Live);
        await HoldsWhatReadsServeAsync(2);

        if (bulk)
            await new Scope(this).Carbs.BulkCreateAsync([Sent(after, Guid.NewGuid())], WriteOrigin.Live);
        else
            await new Scope(this).Carbs.CreateAsync(Sent(after, Guid.NewGuid()), WriteOrigin.Live);

        await HoldsWhatReadsServeAsync(2);
    }

    [Fact]
    public async Task A_sync_that_regroups_an_old_meal_sends_nothing()
    {
        var old = Now.AddDays(-30);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await new Scope(this).Boluses.CreateAsync(Bolus(old, first, source: Source, key: "dose"), WriteOrigin.Live);
        await new Scope(this).Carbs.CreateAsync(Carbs(old, first), WriteOrigin.Live);
        _sent.Clear();

        await SyncAsync(scope => scope.Boluses.BulkCreateAsync([Bolus(old, second, source: Source, key: "dose")], WriteOrigin.Live));

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Carbs_a_basal_injection_takes_to_another_group_join_its_bolus()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        BasalInjection Sent(Guid group) =>
            new() { Timestamp = Now, Units = 12, CorrelationId = group, DataSource = Source, SyncIdentifier = "basal" };
        await new Scope(this).Injections.CreateAsync(Sent(first), WriteOrigin.Live);
        await new Scope(this).Carbs.CreateAsync(Carbs(Now, first), WriteOrigin.Live);
        await new Scope(this).Boluses.CreateAsync(Bolus(Now, second), WriteOrigin.Live);
        await HoldsWhatReadsServeAsync(2);

        await new Scope(this).Injections.CreateAsync(Sent(second), WriteOrigin.Live);

        await HoldsWhatReadsServeAsync(1);
    }

    /// <summary>A treatment is stored table by table, its note after its dose.</summary>
    [Fact]
    public async Task A_first_sync_of_treatments_sends_the_recent_ones_whole_and_once()
    {
        Treatment Meal(DateTime at, string id) => new()
        {
            Id = id,
            EventType = "Meal Bolus",
            Mills = at.ToMills(),
            Insulin = 2,
            Carbs = 20,
            Notes = "lunch",
            DataSource = DataSources.NightscoutConnector,
        };

        await SyncAsync(scope => scope.Service.CreateTreatmentsAsync(
            [Meal(Now.AddHours(-1), "65f000000000000000000001"), Meal(Now.AddDays(-30), "65f000000000000000000002")], WriteOrigin.Backfill));

        var recent = (await new Scope(this).Service.GetTreatmentsAsync(find: null, count: 100)).Single(t => t.Mills == Now.AddHours(-1).ToMills());
        recent.Notes.Should().Be("lunch");
        _sent.Where(s => s.Action == "create").Should().ContainSingle();
        _v1.Select(d => d.Json).Should().Equal(Wire(recent));
        _v3.Values.Should().Equal(Wire(recent));
    }

    [Fact]
    public async Task A_note_stored_by_the_retry_of_a_sync_reaches_the_dose_clients_hold()
    {
        var written = Guid.NewGuid();
        await SyncAsync(scope => scope.Boluses.BulkCreateAsync([Legacy(Bolus(Now, written, source: Source), "dose")], WriteOrigin.Backfill));

        await SyncAsync(scope => scope.Notes.BulkCreateAsync(
            [new Note { Timestamp = Now, CorrelationId = written, Text = "lunch", LegacyId = "dose", DataSource = Source }], WriteOrigin.Backfill));

        (await new Scope(this).Service.GetTreatmentsAsync(find: null, count: 100)).Should().ContainSingle().Which.Notes.Should().Be("lunch");
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_batch_that_fails_part_way_still_tells_of_what_it_stored()
    {
        var scope = new Scope(this);
        using var sync = scope.Telling.OfASync();
        Func<Task> publish = () => scope.Telling.TogetherAsync<int>(async () =>
        {
            await scope.Boluses.BulkCreateAsync([Bolus(Now, source: Source, key: "dose")], WriteOrigin.Backfill);
            _sent.Should().BeEmpty();
            throw new InvalidOperationException("lost");
        });

        await publish.Should().ThrowAsync<InvalidOperationException>().WithMessage("lost");

        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_meal_whose_note_an_upload_brings_is_not_sent_upstream_again()
    {
        var upstream = new List<string?>();
        _writeBack.Setup(s => s.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _writeBack.Setup(s => s.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback((Treatment t, CancellationToken _) => upstream.Add(t.Id)).Returns(Task.CompletedTask);
        Treatment Upload(double? insulin) => new()
        {
            Id = "65f000000000000000000003",
            EventType = "Meal Bolus",
            Mills = Now.ToMills(),
            Carbs = 20,
            Insulin = insulin,
            Notes = "lunch",
            DataSource = DataSources.AndroidAps,
        };
        await new Scope(this).Service.CreateTreatmentsAsync([Upload(null)]);
        var meal = Guid.NewGuid();
        var dose = await new Scope(this).Boluses.CreateAsync(Bolus(Now, meal, insulin: 5), WriteOrigin.Live);
        var edit = new Scope(this);
        var carbs = (await edit.Carbs.GetAsync(null, null, null, null, 10, 0, true)).Single();
        carbs.CorrelationId = meal;
        await edit.Service.AnnouncingRowsAsync(
            typeof(CarbIntake), () => Task.FromResult<IReadOnlyCollection<Guid>>([carbs.Id]),
            () => edit.Carbs.UpdateAsync(carbs.Id, carbs, WriteOrigin.Live), joins: meal);

        await new Scope(this).Service.CreateTreatmentsAsync([Upload(1)]);

        upstream.Should().NotContain(dose.Id.ToString());
        await HoldsWhatReadsServeAsync(2);
    }

    /// <summary>A food uploaded before its bolus is stored alone, and named in the bolus's group by the next sync.</summary>
    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task Stored_carbs_a_sync_names_in_a_new_boluss_group_join_its_meal(WriteOrigin origin)
    {
        var carbs = Carbs(Now);
        (carbs.DataSource, carbs.LegacyId) = (Source, "food");
        var meal = Guid.NewGuid();
        await SyncAsync(scope => scope.Carbs.BulkCreateAsync([carbs], origin));

        await SyncAsync(async scope =>
        {
            await scope.Boluses.BulkCreateAsync([Legacy(Bolus(Now, meal, source: Source), "dose")], origin);
            var again = InMeal(carbs, meal);
            again.Id = Guid.Empty;
            await scope.Carbs.BulkCreateAsync([again], origin);
        });

        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task Carbs_a_person_added_to_a_connectors_bolus_stay_in_its_meal_when_its_group_is_renamed()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        await new Scope(this).Boluses.CreateAsync(Bolus(Now, first, source: Source, key: "dose"), WriteOrigin.Live);
        await new Scope(this).Carbs.CreateAsync(Carbs(Now, first), WriteOrigin.Live);
        _sent.Clear();

        await SyncAsync(scope => scope.Boluses.BulkCreateAsync([Bolus(Now, second, source: Source, key: "dose")], WriteOrigin.Live));

        _sent.Should().NotContain(s => s.Action != "update");
        await HoldsWhatReadsServeAsync(1);
    }

    [Theory]
    [InlineData(StateSpanCategory.TemporaryTarget, 1)]
    [InlineData(StateSpanCategory.PumpMode, 0)]
    public async Task A_span_sent_again_in_another_category_is_held_as_reads_serve_it(StateSpanCategory category, int served)
    {
        StateSpan Span(StateSpanCategory of) => new()
        {
            Category = of,
            State = "Active",
            OriginalId = "span-1",
            Source = Source,
            StartTimestamp = Now.AddHours(-1),
            EndTimestamp = Now.AddHours(1),
            Metadata = new Dictionary<string, object>
            {
                [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.TreatmentsCollection,
                [StateSpanMetadataExtensions.UtcOffsetKey] = 0,
            },
        };
        await new Scope(this).Spans.UpsertStateSpanAsync(Span(StateSpanCategory.Override), WriteOrigin.Live);
        await HoldsWhatReadsServeAsync(1);

        // Only a pull writes a record of another kind over a held id.
        using (NightscoutPull.Begin())
            await new Scope(this).Spans.BulkUpsertAsync([Span(category)], WriteOrigin.Live);

        await HoldsWhatReadsServeAsync(served);
    }

    private async Task SyncAsync(Func<Scope, Task> publish)
    {
        var scope = new Scope(this);
        using (scope.Telling.OfASync())
            await publish(scope);
    }

    private static CarbIntake InMeal(CarbIntake carbs, Guid meal) => (CarbIntake)carbs.InGroup(meal);

    [Fact]
    public async Task A_live_upload_is_told_of_once()
    {
        _writeBack.Setup(s => s.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        await new Scope(this).Service.CreateTreatmentsAsync(
            [new Treatment { EventType = "Meal Bolus", Mills = Now.ToMills(), Insulin = 2, Carbs = 20, DataSource = DataSources.AndroidAps }]);

        _sent.Should().ContainSingle().Which.Action.Should().Be("create");
        await HoldsWhatReadsServeAsync(1);
    }

    /// <param name="first">Which of the two copies the source corrects.</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_copy_that_is_corrected_into_a_dose_of_its_own_reaches_clients(bool first, bool sync)
    {
        await RepeatableAsync(sync, ("a", 2), ("b", 2));
        await HoldsWhatReadsServeAsync(1);

        await RepeatableAsync(sync, (first ? "a" : "b", 3));

        await HoldsTheDosesReadsServeAsync(2, 3);
    }

    /// <summary>The group was served under the id of the copy that came first, which another source's copy then led.</summary>
    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task A_copy_corrected_out_of_a_group_another_source_leads_reaches_clients(string corrected)
    {
        await RepeatableAsync(sync: false, ("a", 2));
        await RepeatableAsync(sync: false, ("b", 2));
        await new Scope(this).Boluses.CreateAsync(Bolus(Now, source: DataSources.MyLifeConnector), WriteOrigin.Live);
        await HoldsWhatReadsServeAsync(1);

        await RepeatableAsync(sync: false, (corrected, 3));

        await HoldsTheDosesReadsServeAsync(2, 3);
    }

    [Fact]
    public async Task Copies_that_leave_a_corrected_dose_together_reach_clients_once()
    {
        await RepeatableAsync(sync: false, ("a", 2), ("b", 2), ("c", 2));

        await RepeatableAsync(sync: false, ("a", 3));

        await HoldsWhatReadsServeAsync(2);
    }

    /// <summary>Clients hold the dose it joins already, and count it once.</summary>
    [Fact]
    public async Task A_copy_corrected_into_another_dose_adds_no_second_one()
    {
        await RepeatableAsync(sync: false, ("a", 2));
        await RepeatableAsync(sync: false, ("b", 2));
        await RepeatableAsync(sync: false, ("c", 3));

        await RepeatableAsync(sync: false, ("b", 3));

        InsulinOfV1().Should().BeEquivalentTo([2, 3]);
    }

    /// <summary>The document of the dose that named the group stands for the copy it leaves.</summary>
    [Fact]
    public async Task A_dose_that_names_a_group_and_joins_another_leaves_its_document_for_the_copy()
    {
        await RepeatableAsync(sync: false, ("c", 3));
        await RepeatableAsync(sync: false, ("a", 2));
        await RepeatableAsync(sync: false, ("b", 2));
        await new Scope(this).Boluses.CreateAsync(Bolus(Now, source: DataSources.MyLifeConnector), WriteOrigin.Live);
        InsulinOfV1().Should().BeEquivalentTo([2, 3]);

        await RepeatableAsync(sync: false, ("a", 3));

        InsulinOfV1().Should().BeEquivalentTo([2, 3]);
    }

    /// <summary>The background pass joins the two without a word to clients, so a v1 client still holds both documents.</summary>
    [Fact]
    public async Task A_dose_that_leaves_a_group_joined_in_silence_replaces_the_document_clients_hold()
    {
        await RepeatableAsync(sync: false, ("a", 2), ("b", 3));
        await RepeatableAsync(sync: false, ("b", 2));
        await using (var db = _db.CreateContext(TenantId))
            await db.LinkedRecords.ExecuteUpdateAsync(set => set.SetProperty(link => link.SysCreatedAt, link => DateTime.UtcNow.AddHours(-1)));
        await DeduplicationModules.Reconciler(_contexts).ReconcileNewLinksAsync(1000, 1, null);
        (await new Scope(this).Service.GetTreatmentsAsync(find: null, count: 100)).Should().ContainSingle();

        await RepeatableAsync(sync: false, ("b", 4));

        await HoldsTheDosesReadsServeAsync(2, 4);
        _v3Heard.Should().BeEmpty("a loop would take a delete for one of its dose");
    }

    [Fact]
    public async Task Carbs_of_a_hidden_bolus_leave_their_document_when_it_is_a_dose_of_its_own()
    {
        var meal = Guid.NewGuid();
        await RepeatableAsync(sync: false, ("a", 2));
        await new Scope(this).Boluses.BulkCreateAsync([Bolus(Now, meal, DataSources.TidepoolConnector, "b")], WriteOrigin.Live);
        await new Scope(this).Carbs.CreateAsync(Carbs(Now, meal), WriteOrigin.Live);
        _v1.Sum(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Carbs ?? 0).Should().Be(20);
        _clock.Advance(TimeSpan.FromMinutes(2));

        await new Scope(this).Boluses.BulkCreateAsync([Bolus(Now, meal, DataSources.TidepoolConnector, "b", insulin: 3)], WriteOrigin.Live);

        await HoldsTheDosesReadsServeAsync(2, 3);
        _v1.Sum(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Carbs ?? 0).Should().Be(20);
    }

    private IEnumerable<double?> InsulinOfV1() => _v1.Select(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Insulin);

    /// <summary>
    /// <see cref="HoldsWhatReadsServeAsync"/> by id and by insulin, or carbs without any, alone: a dose that stays when its copy leaves is stamped
    /// again, and no client is told of that.
    /// </summary>
    private async Task HoldsTheDosesReadsServeAsync(params double[] amounts)
    {
        var served = (await new Scope(this).Service.GetTreatmentsAsync(find: null, count: 100)).Select(t => DoseOf(Wire(t))).ToList();
        served.Select(t => t.Amount).Should().BeEquivalentTo(amounts);
        _v1.Select(d => DoseOf(d.Json)).Should().BeEquivalentTo(served);
        _v3.Values.Select(DoseOf).Should().BeEquivalentTo(served);

        static (string? Id, double? Amount) DoseOf(string json) => JsonSerializer.Deserialize<Treatment>(json) is { } t ? (t.Id, t.Insulin ?? t.Carbs) : default;
    }

    /// <summary>Boluses of one time from a source that can hold one dose several times, each under a key of its own.</summary>
    private Task RepeatableAsync(bool sync, params (string Key, double Insulin)[] doses)
    {
        _clock.Advance(TimeSpan.FromMinutes(2));
        List<Bolus> boluses = [.. doses.Select(dose => Bolus(Now, source: DataSources.TidepoolConnector, key: dose.Key, insulin: dose.Insulin))];
        return sync
            ? SyncAsync(scope => scope.Boluses.BulkCreateAsync(boluses, WriteOrigin.Live))
            : new Scope(this).Boluses.BulkCreateAsync(boluses, WriteOrigin.Live);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carbs_a_source_corrects_out_of_their_copies_get_a_document(bool sync)
    {
        Task ReportAsync(params (string Id, double Grams)[] entries)
        {
            _clock.Advance(TimeSpan.FromMinutes(2));
            List<CarbIntake> carbs = [];
            foreach (var (id, grams) in entries)
            {
                var entry = Carbs(Now);
                (entry.DataSource, entry.SyncIdentifier, entry.Carbs) = (DataSources.TidepoolConnector, id, grams);
                carbs.Add(entry);
            }

            return sync
                ? SyncAsync(scope => scope.Carbs.BulkCreateAsync(carbs, WriteOrigin.Live))
                : new Scope(this).Carbs.BulkCreateAsync(carbs, WriteOrigin.Live);
        }

        await ReportAsync(("a", 20), ("b", 20));
        _v1.Should().ContainSingle();

        await ReportAsync(("a", 20), ("b", 50));

        await HoldsTheDosesReadsServeAsync(20, 50);
    }

    [Fact]
    public async Task A_dose_an_app_takes_back_by_its_id_is_deleted_once()
    {
        _writeBack.Setup(s => s.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _writeBack.Setup(s => s.OnDeletedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        await new Scope(this).Service.CreateTreatmentsAsync(
            [new Treatment { EventType = "Correction Bolus", Mills = Now.ToMills(), Insulin = 2, DataSource = DataSources.AndroidAps }]);
        var held = _sent.Single().Id;
        _sent.Clear();

        (await new Scope(this).Service.TakeBackTreatmentAsync(held)).Should().BeTrue();

        _sent.Should().Equal(("delete", held));
        await HoldsWhatReadsServeAsync(0);
    }

    [Fact]
    public async Task A_backfill_outside_a_sync_sends_nothing()
    {
        await new Scope(this).Boluses.BulkCreateAsync([Bolus(Now)], WriteOrigin.Backfill);

        _sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task A_sync_tells_of_the_doses_of_the_last_days_alone(WriteOrigin origin)
    {
        var scope = new Scope(this);
        using (scope.Telling.OfASync())
        {
            await scope.Boluses.BulkCreateAsync(
            [
                Bolus(Now.AddMinutes(-1), source: Source, key: "now"),
                Bolus(Now - CurrentTreatments.Window, source: Source, key: "edge", insulin: 3),
                Bolus(Now - CurrentTreatments.Window - TimeSpan.FromMinutes(1), source: Source, key: "older", insulin: 4),
                Bolus(Now.AddYears(-2), source: Source, key: "old", insulin: 5),
            ], origin);
        }

        _sent.Should().HaveCount(2).And.OnlyContain(s => s.Action == "create");
        _v1.Select(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Insulin).Should().BeEquivalentTo([2.0, 3.0]);
    }

    [Fact]
    public async Task A_sync_tells_of_an_old_temp_basal_only_while_it_runs()
    {
        var start = Now.AddDays(-4);
        var scope = new Scope(this);
        using (scope.Telling.OfASync())
        {
            await scope.TempBasals.BulkCreateAsync(
            [
                Temp(start, start.AddDays(5), "runs"),
                Temp(start.AddHours(-1), start, "ended"),
                Temp(start.AddHours(-2), null, "no end known"),
            ], WriteOrigin.Backfill);
        }

        _sent.Should().ContainSingle().Which.Action.Should().Be("create");
    }

    /// <summary>A site in use for longer than the window is what a client shows the age of.</summary>
    [Fact]
    public async Task A_sync_tells_of_the_latest_site_change_however_old_it_is()
    {
        var scope = new Scope(this);
        using (scope.Telling.OfASync())
        {
            await scope.DeviceEvents.BulkCreateAsync(
            [
                SiteChange(Now.AddDays(-9), "previous"), SiteChange(Now.AddDays(-5), "latest"), SiteChange(Now.AddDays(-13), "first"),
            ], WriteOrigin.Backfill);
        }

        _sent.Should().ContainSingle();
        JsonSerializer.Deserialize<Treatment>(_v1.Single().Json)!.Mills.Should().Be(Now.AddDays(-5).ToMills());
    }

    [Fact]
    public async Task A_sync_does_not_tell_of_an_old_site_change_a_stored_one_followed()
    {
        await new Scope(this).DeviceEvents.CreateAsync(SiteChange(Now.AddDays(-4), "stored"), WriteOrigin.Backfill);

        var scope = new Scope(this);
        using (scope.Telling.OfASync())
            await scope.DeviceEvents.BulkCreateAsync([SiteChange(Now.AddDays(-9), "previous")], WriteOrigin.Live);

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sync_that_moves_a_recent_dose_back_past_the_window_still_tells_of_it()
    {
        var stored = await new Scope(this).Boluses.CreateAsync(Bolus(Now.AddHours(-1), source: Source, key: "dose-1"), WriteOrigin.Live);
        var id = _sent.Single().Id;
        _sent.Clear();

        var scope = new Scope(this);
        using (scope.Telling.OfASync())
            await scope.Boluses.BulkCreateAsync([Bolus(Now.AddDays(-9), source: Source, key: "dose-1")], WriteOrigin.Live);

        stored.Should().NotBeNull();
        _sent.Should().Equal(("update", id));
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_sync_that_deletes_doses_tells_of_the_recent_one()
    {
        foreach (var (key, at) in new[] { ("recent", Now.AddHours(-1)), ("old", Now.AddDays(-9)) })
            await new Scope(this).Boluses.CreateAsync(Legacy(Bolus(at, source: Source), key), WriteOrigin.Live);
        var recent = _v1.Single(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Mills == Now.AddHours(-1).ToMills()).Id;
        _sent.Clear();

        var scope = new Scope(this);
        using (scope.Telling.OfASync())
            await scope.Boluses.DeleteFromSourceAsync(Source, ["recent", "old"], WriteOrigin.Live);

        _sent.Should().Equal(("delete", recent));
    }

    /// <summary>More rows than one delete names, as when a source gives its temp basals other ids.</summary>
    [Fact]
    public async Task A_sync_that_replaces_its_temp_basals_leaves_clients_the_new_ones()
    {
        var first = Now.AddDays(-3);
        List<TempBasal> Reported(string key) =>
            [.. Enumerable.Range(0, 3 * 24 * 12).Select(i => Temp(first.AddMinutes(5 * i), first.AddMinutes(5 * (i + 1)), $"{key}-{i}"))];
        await new Scope(this).TempBasals.BulkCreateAsync(Reported("old"), WriteOrigin.Live);
        var older = _v1.Where(d => Mills(d.Json) < (Now - CurrentTreatments.Window).ToMills()).Select(d => d.Id).ToList();
        _sent.Clear();

        var scope = new Scope(this);
        using (scope.Telling.OfASync())
        {
            (await scope.TempBasals.SoftDeleteAbsentBySourceAndDateRangeAsync(
                Source, first, Now, new HashSet<string>(), Now - CurrentTreatments.Window, WriteOrigin.Live)).Should().Be(3 * 24 * 12);
            await scope.TempBasals.BulkCreateAsync(Reported("new"), WriteOrigin.Live);
        }

        var recent = (int)CurrentTreatments.Window.TotalHours * 12;
        _sent.Count(s => s.Action == "delete").Should().Be(recent);
        _sent.Count(s => s.Action == "create").Should().Be(recent);
        _v1.Select(d => d.Id).Except(older).Should().HaveCount(recent, "a client counts no temp basal twice");
        var served = (await new Scope(this).Service.GetTreatmentsAsync(find: null, count: 5000)).Select(t => t.Id!).ToHashSet();
        _v1.Select(d => d.Id).Except(older).Should().BeSubsetOf(served);
    }

    private static long Mills(string json) => JsonSerializer.Deserialize<Treatment>(json)!.Mills;

    [Fact]
    public async Task A_copy_a_delete_brings_back_takes_the_place_of_the_deleted_dose()
    {
        await new Scope(this).Boluses.CreateAsync(Legacy(Bolus(Now, source: DataSources.MyLifeConnector), "first"), WriteOrigin.Live);
        await new Scope(this).Boluses.CreateAsync(Legacy(Bolus(Now, source: DataSources.TidepoolConnector), "second"), WriteOrigin.Live);

        _sent.Clear();

        await new Scope(this).Boluses.DeleteFromSourceAsync(DataSources.MyLifeConnector, ["first"], WriteOrigin.Live);

        _sent.Select(s => s.Id).Should().OnlyHaveUniqueItems();
        await HoldsWhatReadsServeAsync(1);
    }

    [Fact]
    public async Task A_read_that_fails_leaves_the_write_standing()
    {
        _readsFail = true;

        var stored = await new Scope(this).Carbs.CreateAsync(Carbs(Now, Guid.NewGuid()), WriteOrigin.Live);

        stored.Id.Should().NotBeEmpty();
        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_span_that_no_treatment_is_served_from_is_not_read()
    {
        var telling = new TreatmentTelling();
        var announcer = new TreatmentRecordAnnouncer(
            new Mock<IServiceProvider>(MockBehavior.Strict).Object, telling, _clock, NullLogger<TreatmentRecordAnnouncer>.Instance);

        await announcer.OnChangedAsync(
            RecordsChanged.Of(WriteOrigin.Live, created: [new StateSpan { Category = StateSpanCategory.PumpMode, OriginalId = "x", RecordId = Guid.NewGuid() }]),
            CancellationToken.None);

        _sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_purged_source_leaves_clients_what_reads_serve_of_the_treatments_in_force()
    {
        var other = new Scope(this);
        await other.Boluses.CreateAsync(Legacy(Bolus(Now.AddHours(-2), source: DataSources.TidepoolConnector), "stays"), WriteOrigin.Live);
        var scope = new Scope(this);
        await scope.Boluses.BulkCreateAsync(
            [
                Legacy(Bolus(Now.AddHours(-1), source: Source, insulin: 3), "recent"),
                Legacy(Bolus(Now.AddDays(-20), source: Source, insulin: 4), "old"),
            ], WriteOrigin.Live);
        await scope.DeviceEvents.BulkCreateAsync([SiteChange(Now.AddDays(-9), "site"), SiteChange(Now.AddDays(-12), "older site")], WriteOrigin.Live);
        var gone = _v1.Where(d => Mills(d.Json) == Now.AddHours(-1).ToMills() || Mills(d.Json) == Now.AddDays(-9).ToMills()).Select(d => d.Id).ToList();
        _sent.Clear();

        (await PurgeAsync(Source)).Should().Be(4);

        _sent.Should().BeEquivalentTo(gone.Select(id => ("delete", id)));
        _counts.Should().Equal(4);
    }

    [Fact]
    public async Task A_purge_that_deletes_nothing_sends_nothing()
    {
        (await PurgeAsync(Source)).Should().Be(0);

        _sent.Should().BeEmpty();
        _counts.Should().BeEmpty();
    }

    /// <summary>AAPS that dropped the insulin it delivered would deliver it again, and with the copy would count it twice.</summary>
    [Fact]
    public async Task A_purge_of_a_loops_own_doses_is_told_to_v1_clients_alone()
    {
        await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        await new Scope(this).Boluses.CreateAsync(
            Legacy(Bolus(Now.AddHours(-1), source: DataSources.TidepoolConnector), "copy"), WriteOrigin.Live);
        var held = _v3.ToDictionary();
        var since = await AfterNowAsync();

        await PurgeAsync(DataSources.AndroidAps);

        var served = (await new Scope(this).Service.GetTreatmentsAsync(find: null, count: 100)).Select(Wire).ToList();
        served.Should().ContainSingle();
        _v1.Select(d => d.Json).Should().BeEquivalentTo(served);
        _v3.Should().BeEquivalentTo(held, "the loop keeps the dose it recorded and hears of no other");
        (await new Scope(this).Service.GetTreatmentsModifiedSinceAsync(since)).Should().BeEmpty("its change list tells it of neither");
    }

    [Fact]
    public async Task A_copy_held_back_from_a_loop_stays_so_when_it_is_edited()
    {
        await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        var copy = await new Scope(this).Boluses.CreateAsync(
            Legacy(Bolus(Now.AddHours(-1), source: DataSources.TidepoolConnector), "copy"), WriteOrigin.Live);
        await PurgeAsync(DataSources.AndroidAps);
        var held = _v3.ToDictionary();

        copy.Insulin = 2.5;
        await new Scope(this).Boluses.UpdateAsync(copy.Id, copy, WriteOrigin.Live);

        JsonSerializer.Deserialize<Treatment>(_v1.Single().Json)!.Insulin.Should().Be(2.5);
        _v3.Should().BeEquivalentTo(held);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(200)]
    public async Task A_copy_that_arrives_after_the_purge_of_a_loops_dose_is_held_back_from_it(int secondsLater)
    {
        await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1), insulin: 2.35), "loop dose"), WriteOrigin.Live);
        await PurgeAsync(DataSources.AndroidAps);
        var held = _v3.ToDictionary();
        var since = await AfterNowAsync();

        await SyncAsync(scope => scope.Boluses.BulkCreateAsync(
            [Legacy(Bolus(Now.AddHours(-1).AddSeconds(secondsLater), source: DataSources.TidepoolConnector, insulin: 2.35), "late")], WriteOrigin.Live));

        _v1.Should().ContainSingle();
        _v3.Should().BeEquivalentTo(held);
        (await new Scope(this).Service.GetTreatmentsModifiedSinceAsync(since)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(2.0, 20)]
    [InlineData(2.6, 0)]
    public async Task Another_dose_beside_a_purged_one_is_told_to_the_loop(double insulin, int secondsLater)
    {
        await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        await PurgeAsync(DataSources.AndroidAps);
        await new Scope(this).Boluses.CreateAsync(
            Legacy(Bolus(Now.AddHours(-1), source: DataSources.TidepoolConnector), "copy"), WriteOrigin.Live);
        var held = _v3.Count;

        await new Scope(this).Boluses.CreateAsync(
            Legacy(Bolus(Now.AddHours(-1).AddSeconds(secondsLater), source: DataSources.TidepoolConnector, insulin: insulin), "other"), WriteOrigin.Live);

        _v3.Should().HaveCount(held + 1);
    }

    [Fact]
    public async Task A_copy_of_a_copy_stays_held_back_when_the_first_is_purged()
    {
        await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        await new Scope(this).Boluses.CreateAsync(Legacy(Bolus(Now.AddHours(-1), source: DataSources.MyLifeConnector), "first"), WriteOrigin.Live);
        await PurgeAsync(DataSources.AndroidAps);
        await new Scope(this).Boluses.CreateAsync(Legacy(Bolus(Now.AddHours(-1), source: DataSources.TidepoolConnector), "second"), WriteOrigin.Live);
        var held = _v3.ToDictionary();

        await PurgeAsync(DataSources.MyLifeConnector);

        _v1.Should().ContainSingle();
        _v3.Should().BeEquivalentTo(held);
    }

    /// <summary>After a move from Nightscout, the site can hold a dose twice: pulled from there, and sent by AAPS itself.</summary>
    [Fact]
    public async Task A_loops_own_dose_that_stays_after_a_purge_of_its_copy_is_told_to_it()
    {
        var pulled = Own(Bolus(Now.AddHours(-1)), "pulled");
        pulled.DataSource = DataSources.NightscoutConnector;
        await new Scope(this).Boluses.CreateAsync(pulled, WriteOrigin.Live);
        var sent = await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "sent"), WriteOrigin.Live);
        await PurgeAsync(DataSources.NightscoutConnector);
        _sent.Clear();

        await new Scope(this).Boluses.DeleteAsync(sent.Id, WriteOrigin.Live);

        _v3.Keys.Should().NotContain(sent.Id.ToString());
        _v3Heard.Should().Contain(("delete", sent.Id.ToString()));
    }

    /// <summary>AAPS holds the carbs, and would lose them to a meal it is not told of.</summary>
    [Fact]
    public async Task Carbs_that_fold_into_a_meal_held_back_from_a_loop_stay_with_it()
    {
        var meal = Guid.NewGuid();
        await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        await new Scope(this).Boluses.CreateAsync(
            Legacy(Bolus(Now.AddHours(-1), meal, source: DataSources.MyLifeConnector), "copy"), WriteOrigin.Live);
        var carbs = await new Scope(this).Carbs.CreateAsync(Carbs(Now.AddHours(-1), meal), WriteOrigin.Live);
        var held = _v3.ToDictionary();
        held.Should().HaveCount(2);

        await PurgeAsync(DataSources.AndroidAps);

        _v1.Should().ContainSingle();
        _v3.Should().BeEquivalentTo(held);

        var since = await AfterNowAsync();
        carbs.Carbs = 25;
        await new Scope(this).Carbs.UpdateAsync(carbs.Id, carbs, WriteOrigin.Live);
        var changed = (await new Scope(this).Service.GetTreatmentsModifiedSinceAsync(since)).Should().ContainSingle().Subject;
        (changed.Carbs, changed.Insulin).Should().Be((25, null), "the change list gives it the carbs without the copy of its dose");
    }

    [Fact]
    public async Task A_copy_its_source_writes_again_stays_held_back_from_the_loop()
    {
        await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        Bolus Copy() => Legacy(Bolus(Now.AddHours(-1), source: DataSources.TidepoolConnector), "copy");
        await new Scope(this).Boluses.CreateAsync(Copy(), WriteOrigin.Live);
        await PurgeAsync(DataSources.AndroidAps);
        await PurgeAsync(DataSources.TidepoolConnector, allowReimport: true);
        var held = _v3.ToDictionary();

        await SyncAsync(scope => scope.Boluses.BulkCreateAsync([Copy()], WriteOrigin.Backfill));

        _v1.Should().ContainSingle();
        _v3.Should().BeEquivalentTo(held);
    }

    /// <summary>Tidepool can report one event as two food records, which reads show as one.</summary>
    [Fact]
    public async Task Both_records_of_a_late_copy_are_held_back_from_the_loop()
    {
        var own = Carbs(Now.AddHours(-1));
        (own.DataSource, own.App, own.LegacyId) = (DataSources.AndroidAps, UploadedAppFields.AapsApp, "loop carbs");
        await new Scope(this).Carbs.CreateAsync(own, WriteOrigin.Live);
        await PurgeAsync(DataSources.AndroidAps);
        var held = _v3.ToDictionary();
        CarbIntake Twin(int seconds, string id)
        {
            var twin = Carbs(Now.AddHours(-1).AddSeconds(seconds));
            (twin.DataSource, twin.LegacyId) = (DataSources.TidepoolConnector, id);
            return twin;
        }

        await SyncAsync(scope => scope.Carbs.BulkCreateAsync([Twin(4, "later"), Twin(1, "earlier")], WriteOrigin.Live));

        _v1.Should().ContainSingle();
        _v3.Should().BeEquivalentTo(held);
    }

    /// <summary>The import stores the dose under an id the loop was never given.</summary>
    [Fact]
    public async Task A_loops_own_dose_that_is_imported_again_is_held_back_from_it()
    {
        Bolus Pulled()
        {
            var dose = Own(Bolus(Now.AddHours(-1)), "pulled");
            dose.DataSource = DataSources.NightscoutConnector;
            return dose;
        }

        await new Scope(this).Boluses.CreateAsync(Pulled(), WriteOrigin.Live);
        await PurgeAsync(DataSources.NightscoutConnector, allowReimport: true);
        var held = _v3.ToDictionary();

        await SyncAsync(scope => scope.Boluses.BulkCreateAsync([Pulled()], WriteOrigin.Backfill));

        _v1.Should().ContainSingle();
        _v3.Should().BeEquivalentTo(held);
    }

    [Fact]
    public async Task A_loops_own_dose_another_source_also_holds_is_held_back_from_it()
    {
        await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "sent"), WriteOrigin.Live);
        var pulled = Own(Bolus(Now.AddHours(-1)), "pulled");
        pulled.DataSource = DataSources.NightscoutConnector;
        await new Scope(this).Boluses.CreateAsync(pulled, WriteOrigin.Live);
        var held = _v3.ToDictionary();

        await PurgeAsync(DataSources.AndroidAps);

        _v1.Should().ContainSingle();
        _v3.Should().BeEquivalentTo(held);
    }

    [Fact]
    public async Task A_temporary_profile_switch_that_still_runs_is_in_force()
    {
        ProfileActivationEntity Switch(TimeSpan length) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Timestamp = Now.AddDays(-3),
            DataSource = Source,
            BaseProfileName = "Day",
            Phase = nameof(ProfileActivationPhase.Requested),
            Origin = nameof(ProfileActivationOrigin.User),
            RequestedDurationMs = (long)length.TotalMilliseconds,
        };
        ProfileActivationEntity running = Switch(TimeSpan.FromDays(7)), ended = Switch(TimeSpan.FromHours(1));
        await using (var db = await _contexts.CreateAsync(CancellationToken.None))
        {
            db.AddRange(running, ended);
            await db.SaveChangesAsync();
        }

        var rows = await new SourceOwnedDataRepository(_contexts, new AuditContext(), Mock.Of<IStatusOverrideKeeper>())
            .CurrentTreatmentRowsAsync(RecordSelector.ForSource(Source), Now.AddDays(-2.5), Now, CancellationToken.None);

        rows[typeof(ProfileActivation)].Should().Equal(running.Id);
    }

    [Fact]
    public async Task A_copy_held_back_from_a_loop_stays_so_when_it_is_deleted_and_restored()
    {
        await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        var copy = await new Scope(this).Boluses.CreateAsync(
            Legacy(Bolus(Now.AddHours(-1), source: DataSources.MyLifeConnector), "copy"), WriteOrigin.Live);
        await PurgeAsync(DataSources.AndroidAps);
        var held = _v3.ToDictionary();

        await new Scope(this).Boluses.DeleteAsync(copy.Id, WriteOrigin.Live);
        await new Scope(this).Boluses.RestoreAsync(copy.Id, WriteOrigin.Live);

        _v3.Should().BeEquivalentTo(held);
    }

    [Fact]
    public async Task A_restored_dose_of_a_loop_frees_its_copy()
    {
        var dose = await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        var copy = await new Scope(this).Boluses.CreateAsync(
            Legacy(Bolus(Now.AddHours(-1), source: DataSources.MyLifeConnector), "copy"), WriteOrigin.Live);
        await PurgeAsync(DataSources.AndroidAps);

        await new Scope(this).Boluses.RestoreAsync(dose.Id, WriteOrigin.Live);

        await using var db = await _contexts.CreateAsync(CancellationToken.None);
        (await LoopRecords.WithheldAsync(db, [dose.Id, copy.Id], CancellationToken.None)).Should().BeEmpty();
    }

    /// <summary>AAPS names itself by <c>app</c> on v3, by <c>enteredBy</c> on v1, and a span keeps either in its metadata.</summary>
    [Theory]
    [InlineData("bolus")]
    [InlineData("span")]
    public async Task A_loop_is_known_by_the_name_it_uploads_under(string kind)
    {
        var name = "openaps://AndroidAPS::Phone";
        if (kind == "bolus")
        {
            var dose = Bolus(Now.AddHours(-1), source: Source);
            dose.Device = name;
            await new Scope(this).Boluses.CreateAsync(Legacy(dose, "loop dose"), WriteOrigin.Live);
        }
        else
        {
            await new Scope(this).Spans.UpsertStateSpanAsync(new StateSpan
            {
                Category = StateSpanCategory.TemporaryTarget,
                State = "Active",
                OriginalId = "target",
                Source = Source,
                StartTimestamp = Now.AddHours(-1),
                EndTimestamp = Now.AddHours(1),
                Metadata = new Dictionary<string, object> { [StateSpanMetadataExtensions.UtcOffsetKey] = 0, ["enteredBy"] = name },
            }, WriteOrigin.Live);
        }

        var held = _v3.ToDictionary();
        held.Should().ContainSingle();

        await PurgeAsync(Source);

        _v1.Should().BeEmpty();
        _v3.Should().BeEquivalentTo(held);
    }

    [Fact]
    public async Task A_purge_that_fails_part_way_still_makes_a_client_read_again()
    {
        var dose = await new Scope(this).Boluses.CreateAsync(Bolus(Now, source: Source, key: "dose"), WriteOrigin.Live);
        var scope = new Scope(this);
        Func<Task> purge = () => scope.Service.AnnouncingPurgeAsync<long>(
            Now, (_, _) => Task.FromResult(new[] { dose.Id }.ToLookup(_ => typeof(Bolus))),
            async () =>
            {
                await scope.Boluses.DeleteAsync(dose.Id, WriteOrigin.Live);
                throw new InvalidOperationException("lost");
            },
            count => count);

        await purge.Should().ThrowAsync<InvalidOperationException>();

        _v1.Should().BeEmpty();
        _counts.Should().ContainSingle();
    }

    [Fact]
    public async Task A_dose_of_a_loop_deleted_alone_is_told_to_it()
    {
        var dose = await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        var since = await AfterNowAsync();

        await new Scope(this).Boluses.DeleteAsync(dose.Id, WriteOrigin.Live);

        _v3.Should().BeEmpty();
        (await new Scope(this).Service.GetTreatmentsModifiedSinceAsync(since)).Should().ContainSingle().Which.IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task A_dose_of_a_loop_restored_after_a_purge_is_told_to_it_when_it_is_deleted_alone()
    {
        var dose = await new Scope(this).Boluses.CreateAsync(Own(Bolus(Now.AddHours(-1)), "loop dose"), WriteOrigin.Live);
        await PurgeAsync(DataSources.AndroidAps);
        await new Scope(this).Boluses.RestoreAsync(dose.Id, WriteOrigin.Live);

        await new Scope(this).Boluses.DeleteAsync(dose.Id, WriteOrigin.Live);

        _v3.Should().BeEmpty();
    }

    private static Bolus Own(Bolus bolus, string id)
    {
        bolus.DataSource = DataSources.AndroidAps;
        bolus.App = "AAPS";
        return Legacy(bolus, id);
    }

    private static async Task<long> AfterNowAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await Task.Delay(5);
        return now;
    }

    private async Task<long> PurgeAsync(string source, bool allowReimport = false)
    {
        var purge = new SourceOwnedDataRepository(
            _contexts, new AuditContext { AuthType = "bearer", SubjectId = Guid.NewGuid() }, Mock.Of<IStatusOverrideKeeper>());
        var selector = RecordSelector.ForSource(source);
        var result = await new Scope(this).Service.AnnouncingPurgeAsync(
            Now, (since, now) => purge.CurrentTreatmentRowsAsync(selector, since, now, CancellationToken.None),
            () => purge.SoftDeleteAsync(selector, CancellationToken.None),
            purged => purged.DeletedCounts.Values.Sum());
        if (allowReimport)
            await purge.AllowReimportAsync(selector, CancellationToken.None);
        return result.DeletedCounts.Values.Sum();
    }

    private static Bolus Bolus(DateTime at, Guid? meal = null, string? source = null, string? key = null, double insulin = 2) =>
        new() { Timestamp = at, CorrelationId = meal, Insulin = insulin, DataSource = source, SyncIdentifier = key };

    private static Bolus Legacy(Bolus bolus, string id)
    {
        bolus.LegacyId = id;
        return bolus;
    }

    private static CarbIntake Carbs(DateTime at, Guid? meal = null) => new() { Timestamp = at, CorrelationId = meal, Carbs = 20 };

    private static TempBasal Temp(DateTime from, DateTime? to, string id) =>
        new() { StartTimestamp = from, EndTimestamp = to, Rate = 0.8, DataSource = Source, LegacyId = id };

    private static DeviceEvent SiteChange(DateTime at, string id) =>
        new() { Timestamp = at, EventType = DeviceEventType.SiteChange, DataSource = Source, LegacyId = id };

    private static string Wire(Treatment document) => JsonSerializer.Serialize(document);

    private async Task HoldsWhatReadsServeAsync(int count)
    {
        var served = (await new Scope(this).Service.GetTreatmentsAsync(find: null, count: 100)).Select(Wire).ToList();
        served.Should().HaveCount(count);
        _v1.Select(d => d.Json).Should().BeEquivalentTo(served, "a v1 client applied each delta");
        _v3.Values.Should().BeEquivalentTo(served, "a v3 client applied each storage event");
    }

    /// <summary>The services of one request or sync.</summary>
    private sealed class Scope
    {
        public Scope(TreatmentRecordAnnouncerTests test)
        {
            var contexts = test._contexts;
            var overlapping = new OverlappingWrites(
                test._recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);
            Telling = new TreatmentTelling(overlapping);
            var hiddenCopies = new HiddenTreatmentCopies();
            var services = new Mock<IServiceProvider>();
            var changes = new SubscribersPublisher(
                hiddenCopies, new TreatmentRecordAnnouncer(services.Object, Telling, test._clock, NullLogger<TreatmentRecordAnnouncer>.Instance));
            var linker = DeduplicationModules.Linker(contexts);
            var audit = new AuditContext();
            Boluses = new BolusRepository(contexts, linker, audit, NullLogger<BolusRepository>.Instance, changes);
            Carbs = new CarbIntakeRepository(contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance, changes);
            Checks = new BGCheckRepository(contexts, linker, audit, NullLogger<BGCheckRepository>.Instance, changes);
            Notes = new NoteRepository(contexts, linker, audit, NullLogger<NoteRepository>.Instance, changes);
            DeviceEvents = new DeviceEventRepository(contexts, linker, audit, NullLogger<DeviceEventRepository>.Instance, changes);
            TempBasals = new TempBasalRepository(contexts, linker, audit, NullLogger<TempBasalRepository>.Instance, changes);
            Spans = new StateSpanRepository(contexts, linker, audit, NullLogger<StateSpanRepository>.Instance, changes);
            Injections = new BasalInjectionRepository(contexts, audit, NullLogger<BasalInjectionRepository>.Instance, changes);
            Calculations = new BolusCalculationRepository(contexts, linker, audit, NullLogger<BolusCalculationRepository>.Instance, changes);
            var foods = new Mock<ITreatmentFoodService>();
            foods.Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
                .Returns(() => test._readsFail
                    ? throw new Microsoft.EntityFrameworkCore.DbUpdateException("lost")
                    : Task.FromResult<IEnumerable<TreatmentFood>>([]));
            var projection = new V4ToLegacyProjectionService(
                TestLegacyRepositories.Of(
                    boluses: Boluses, carbIntakes: Carbs, bgChecks: Checks, notes: Notes, deviceEvents: DeviceEvents,
                    tempBasals: TempBasals, bolusCalculations: Calculations),
                foods.Object, contexts, NullLogger<V4ToLegacyProjectionService>.Instance);
            services.Setup(s => s.GetService(typeof(ServedRowChanges))).Returns(
                new ServedRowChanges(
                    projection, test._events, Mock.Of<IServiceProvider>(), NullLogger<ServedRowChanges>.Instance, overlapping, Telling));
            var decomposer = TreatmentDecomposerDoubles.Build(
                contexts, bolus: Boluses, tempBasal: TempBasals, carbIntake: Carbs, bgCheck: Checks, note: Notes,
                deviceEvent: DeviceEvents, bolusCalculation: Calculations, foods: foods.Object, audit: audit, changes: changes);
            Service = WritingTreatmentService.Over(
                decomposer, TempBasals, Boluses, Carbs, Checks, Notes, DeviceEvents, Calculations, contexts, foods.Object,
                test._events, hiddenCopies, overlapping, telling: Telling);
        }

        public TreatmentTelling Telling { get; }
        public ITreatmentService Service { get; }
        public BolusRepository Boluses { get; }
        public CarbIntakeRepository Carbs { get; }
        public BGCheckRepository Checks { get; }
        public NoteRepository Notes { get; }
        public DeviceEventRepository DeviceEvents { get; }
        public TempBasalRepository TempBasals { get; }
        public BolusCalculationRepository Calculations { get; }
        public StateSpanRepository Spans { get; }
        public BasalInjectionRepository Injections { get; }

        public Task CreateAsync(string kind, DateTime at) => kind switch
        {
            "bolus" => Boluses.CreateAsync(Bolus(at), WriteOrigin.Live),
            "carbs" => Carbs.CreateAsync(TreatmentRecordAnnouncerTests.Carbs(at), WriteOrigin.Live),
            "check" => Checks.CreateAsync(new BGCheck { Timestamp = at, Glucose = 110 }, WriteOrigin.Live),
            "note" => Notes.CreateAsync(new Note { Timestamp = at, Text = "walk" }, WriteOrigin.Live),
            "event" => DeviceEvents.CreateAsync(new DeviceEvent { Timestamp = at, EventType = DeviceEventType.SiteChange }, WriteOrigin.Live),
            "temp" => TempBasals.CreateAsync(
                new TempBasal { StartTimestamp = at, EndTimestamp = at.AddMinutes(30), Rate = 1.2 }, WriteOrigin.Live),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
    }
}
