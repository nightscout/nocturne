using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// What the <c>treatments</c> storage events and write-back are told when sources report one dose more than
/// once: a client that applies each event in turn holds what a read serves, and write-back is told of every
/// treatment created, whichever copy reads show.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public sealed class HiddenCopyAnnouncementTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly long At = new DateTimeOffset(2026, 3, 14, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private const string Pump = DataSources.MyLifeConnector;
    private const string OtherPump = DataSources.AndroidAps;
    private const string ThirdPump = DataSources.Trio;
    private const string Relay = DataSources.TidepoolConnector;

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly List<(string Action, string Id)> _sent = [];
    private readonly List<(string Action, string Id)> _writeBack = [];
    private readonly List<string?> _upstreamKeys = [];
    private readonly List<(string Id, string Json)> _v1 = [];
    private readonly Dictionary<string, string> _v3 = [];
    private readonly Dictionary<Guid, IV4Record> _v4 = [];
    private readonly INocturneDbContextFactory _contexts;
    private readonly ITreatmentFoodService _foods;
    private readonly IDataEventSink<Treatment> _events;
    private readonly RecentWrites _recent = new(TimeProvider.System);
    private readonly ISignalRBroadcastService _broadcast;
    private int _uploads;

    public HiddenCopyAnnouncementTests()
    {
        var broadcast = new Mock<ISignalRBroadcastService>();
        broadcast.Setup(b => b.BroadcastStorageCreateAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) => ReceiveCreate(((StorageDocumentEvent)payload).Doc)).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageUpdateAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) => ReceiveUpdate(((StorageDocumentEvent)payload).Doc)).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageDeleteAsync("treatments", It.IsAny<object>()))
            .Callback<string, object>((_, payload) => ReceiveDelete(((StorageDeleteEvent)payload).Identifier!)).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageCreateAsync(RealtimeCategories.Care, It.IsAny<object>()))
            .Callback<string, object>((_, payload) => ReceiveV4(payload)).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageUpdateAsync(RealtimeCategories.Care, It.IsAny<object>()))
            .Callback<string, object>((_, payload) => ReceiveV4(payload)).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageDeleteAsync(RealtimeCategories.Care, It.IsAny<object>()))
            .Callback<string, object>((_, payload) => _v4.Remove((Guid)payload.GetType().GetProperty("id")!.GetValue(payload)!))
            .Returns(Task.CompletedTask);

        var writeBack = new Mock<IDataEventSink<Treatment>>();
        writeBack.Setup(s => s.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Treatment>, CancellationToken>((items, _) =>
            {
                _writeBack.AddRange(items.Select(t => ("create", t.Id!)));
                _upstreamKeys.AddRange(items.Select(t => t.LegacyId));
            })
            .Returns(Task.CompletedTask);
        writeBack.Setup(s => s.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback<Treatment, CancellationToken>((item, _) =>
            {
                _writeBack.Add(("update", item.Id!));
                _upstreamKeys.Add(item.LegacyId);
            })
            .Returns(Task.CompletedTask);

        var foods = new Mock<ITreatmentFoodService>();
        foods.Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        _foods = foods.Object;
        _contexts = _db.CreateContext(TenantId).AsFactory();
        _events = new CompositeDataEventSink<Treatment>([new SignalRTreatmentEventSink(broadcast.Object), writeBack.Object]);
        _broadcast = broadcast.Object;
    }

    /// <summary>The service of a request of its own.</summary>
    private ITreatmentService Service => Writer();

    /// <summary>A request's treatment service, in which <paramref name="between"/> runs once at the step it names.</summary>
    private ITreatmentService Writer(Between? between = null)
    {
        var contexts = _contexts;
        var linker = new InterruptedLinker(DeduplicationModules.Linker(contexts), between);
        var audit = new TestAuditActor();
        var hiddenCopies = new HiddenTreatmentCopies();
        var overlapping = new OverlappingWrites(_recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);
        var changes = new SubscribersPublisher(
            hiddenCopies, new InterruptedAnnouncement(between),
            new SignalRRecordChangeSubscriber(_broadcast, new StoredRecordCorrections(overlapping, contexts)));
        var boluses = new BolusRepository(contexts, linker, audit, NullLogger<BolusRepository>.Instance, changes);
        var carbs = new CarbIntakeRepository(contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance, changes);
        var checks = new BGCheckRepository(contexts, linker, audit, NullLogger<BGCheckRepository>.Instance, changes);
        var notes = new NoteRepository(contexts, linker, audit, NullLogger<NoteRepository>.Instance, changes);
        var events = new DeviceEventRepository(contexts, linker, audit, NullLogger<DeviceEventRepository>.Instance, changes);
        var tempBasals = new TempBasalRepository(contexts, linker, audit, NullLogger<TempBasalRepository>.Instance, changes);
        var calculations = new BolusCalculationRepository(contexts, linker, audit, NullLogger<BolusCalculationRepository>.Instance, changes);
        var decomposer = TreatmentDecomposerDoubles.Build(
            contexts, bolus: boluses, tempBasal: tempBasals, carbIntake: carbs, bgCheck: checks, note: notes,
            deviceEvent: events, bolusCalculation: calculations, foods: _foods, audit: audit);
        return WritingTreatmentService.Over(
            decomposer, tempBasals, boluses, carbs, checks, notes, events, calculations, contexts, _foods,
            between is null ? _events : new InterruptedSend(_events, between), hiddenCopies, overlapping, between);
    }

    public void Dispose() => _db.Dispose();

    public static TheoryData<string> Doses => ["Correction Bolus", "Carb Correction"];

    [Theory]
    [MemberData(nameof(Doses))]
    public async Task A_dose_with_no_copy_is_created(string eventType)
    {
        var id = await UploadAsync(Dose(eventType, Pump));

        _sent.Should().Equal(("create", id));
        _writeBack.Should().Equal(("create", id));
        await HoldsWhatReadsServeAsync(id);
    }

    [Theory]
    [MemberData(nameof(Doses))]
    public async Task A_hidden_copy_that_adds_nothing_sends_nothing(string eventType)
    {
        var first = await UploadAsync(Dose(eventType, Pump));
        Forget();

        var copy = await UploadAsync(Dose(eventType, OtherPump));

        copy.Should().NotBe(first, "the uploader is answered with the record it stored");
        _sent.Should().BeEmpty();
        _writeBack.Should().Equal(("create", copy));
        await HoldsWhatReadsServeAsync(first);
    }

    [Theory]
    [MemberData(nameof(Doses))]
    public async Task A_hidden_copy_that_fills_a_field_updates_the_dose_served(string eventType)
    {
        var first = await UploadAsync(Dose(eventType, Pump));
        Forget();

        var copy = await UploadAsync(Detailed(Dose(eventType, OtherPump)));

        _sent.Should().Equal(("update", first));
        _writeBack.Should().Equal(("create", copy));
        await HoldsWhatReadsServeAsync(first);
    }

    [Theory]
    [MemberData(nameof(Doses))]
    public async Task A_copy_that_takes_the_dose_over_updates_the_document_held(string eventType)
    {
        var relayed = await UploadAsync(Dose(eventType, Relay));
        Forget();

        await UploadAsync(Dose(eventType, Pump));

        _sent.Should().Equal(("update", relayed));
        _writeBack.Should().Equal(("create", relayed));
        await HoldsWhatReadsServeAsync(relayed);
    }

    [Theory]
    [MemberData(nameof(Doses))]
    public async Task Two_copies_in_one_write_are_created_once(string eventType)
    {
        await Service.CreateTreatmentsAsync([Dose(eventType, Pump), Detailed(Dose(eventType, OtherPump))]);

        _sent.Should().ContainSingle().Which.Action.Should().Be("create");
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>
    /// The third copy joins by the wide window, which picks the earliest copy again: the second, which the
    /// tight window had left behind the first.
    /// </summary>
    [Fact]
    public async Task A_stored_copy_that_a_hidden_one_promotes_updates_the_document_held()
    {
        var first = await UploadAsync(Dose("Correction Bolus", Pump));
        await UploadAsync(Dose("Correction Bolus", OtherPump, At - 20_000));
        Forget();

        await UploadAsync(Dose("Correction Bolus", ThirdPump, At + 300_000));

        _sent.Should().Equal(("update", first));
        await HoldsWhatReadsServeAsync(first);
    }

    [Fact]
    public async Task A_resent_hidden_copy_updates_the_dose_served()
    {
        var first = await UploadAsync(Dose("Correction Bolus", Pump));
        var copy = Dose("Correction Bolus", OtherPump);
        var key = copy.Id;
        await UploadAsync(copy);
        Forget();

        var resend = Detailed(Dose("Correction Bolus", OtherPump));
        resend.Id = key;
        var answered = await UploadAsync(resend);

        _sent.Should().Equal(("update", first));
        _writeBack.Should().Equal(("update", answered));
        await HoldsWhatReadsServeAsync(first);
    }

    [Theory]
    [InlineData(Pump, OtherPump)]
    [InlineData(OtherPump, Pump)]
    public async Task A_resent_meal_whose_hidden_bolus_did_not_change_updates_its_carbs(string bolusSource, string mealSource)
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", bolusSource));
        var meal = Meal(mealSource);
        var key = meal.Id;
        await UploadAsync(meal);
        var carbs = _v1.Single(d => d.Id != bolus).Id;
        Forget();

        await UploadAsync(Resent(Meal(mealSource), key, carbs: 30));

        _sent.Should().Equal(("update", carbs));
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>Reads serve the pump's bolus under the id of the relay's, so the re-sent meal reads back as that dose.</summary>
    [Fact]
    public async Task A_resent_meal_whose_bolus_was_taken_over_updates_its_carbs()
    {
        var meal = Meal(Relay);
        var key = meal.Id;
        var served = await UploadAsync(meal);
        await UploadAsync(Dose("Correction Bolus", Pump));
        var carbs = _v1.Single(d => d.Id != served).Id;
        Forget();

        await UploadAsync(Resent(Meal(Relay), key, carbs: 30));

        _sent.Should().Equal(("update", carbs));
        await HoldsWhatReadsServeAsync();
    }

    [Fact]
    public async Task A_resent_hidden_dose_with_other_notes_updates_the_note_served_apart()
    {
        var first = await UploadAsync(Dose("Correction Bolus", Pump));
        var copy = Dose("Correction Bolus", OtherPump);
        copy.Notes = "before lunch";
        var key = copy.Id;
        await UploadAsync(copy);
        await HoldsWhatReadsServeAsync();
        var note = _v1.Single(d => d.Id != first).Id;
        Forget();

        var resend = Resent(Dose("Correction Bolus", OtherPump), key);
        resend.Notes = "after lunch";
        await UploadAsync(resend);

        _sent.Should().Equal(("update", note));
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>No delete is sent, so until its next read a client holds the document of the carbs with no dose.</summary>
    [Fact]
    public async Task A_resent_meal_without_its_carbs_sends_no_second_dose()
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var held = _v1.Select(d => d.Id).ToList();
        var carbs = held.Single(id => id != bolus);
        Forget();

        await UploadAsync(Resent(Dose("Correction Bolus", OtherPump), key));

        _sent.Should().ContainSingle(s => s.Id == carbs).Which.Action.Should().Be("update");
        _sent.Should().OnlyContain(s => s.Action == "update" && held.Contains(s.Id));
        _v1.Select(d => d.Id).Should().Equal(held);
        _v3.Keys.Should().BeEquivalentTo(held);
        foreach (var json in new[] { _v1.Single(d => d.Id == carbs).Json, _v3[carbs] })
        {
            var left = JsonSerializer.Deserialize<Treatment>(json)!;
            left.Carbs.Should().BeNull();
            left.Insulin.Should().BeNull();
            left.Mills.Should().Be(At);
            left.EventType.Should().Be("Carb Correction");
        }

        (await Service.GetTreatmentsAsync(find: null, count: 100)).Should().ContainSingle().Which.Id.Should().Be(bolus);
    }

    /// <summary>The re-send changes the hidden bolus too, so the write reports that row as hidden again.</summary>
    [Fact]
    public async Task A_resent_meal_with_another_bolus_type_and_no_carbs_leaves_no_carbs_on_clients()
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var carbs = _v1.Single(d => d.Id != bolus).Id;
        Forget();

        await UploadAsync(Resent(Detailed(Dose("Correction Bolus", OtherPump)), key));

        _sent.Should().OnlyContain(s => s.Action == "update");
        JsonSerializer.Deserialize<Treatment>(_v1.Single(d => d.Id == carbs).Json)!.Carbs.Should().BeNull();
        JsonSerializer.Deserialize<Treatment>(_v3[carbs])!.Carbs.Should().BeNull();
    }

    [Fact]
    public async Task A_resent_meal_that_already_lost_its_carbs_does_not_send_them_again()
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var carbs = _v1.Last().Id;
        await UploadAsync(Resent(Dose("Correction Bolus", OtherPump), key));
        Forget();

        await UploadAsync(Resent(Dose("Correction Bolus", OtherPump), key));

        _sent.Should().NotContain(s => s.Id == carbs);
    }

    /// <summary>The carbs it loses were a copy too, so clients never held them under their own id.</summary>
    [Fact]
    public async Task A_resent_meal_without_carbs_that_were_a_copy_sends_no_document_clients_do_not_hold()
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        await UploadAsync(Dose("Carb Correction", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var held = _v1.Select(d => d.Id).ToList();
        Forget();

        await UploadAsync(Resent(Dose("Correction Bolus", OtherPump), key));

        _sent.Should().OnlyContain(s => s.Action == "update" && held.Contains(s.Id));
        _v3.Keys.Should().BeEquivalentTo(held);
    }

    /// <summary>
    /// The second source's event updates a document no client holds yet, which a v1 client drops, so the first
    /// source's event still has to create it.
    /// </summary>
    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Carb Correction")]
    [InlineData("Temp Basal")]
    public async Task A_dose_taken_over_before_its_event_is_still_created(string eventType)
    {
        var writer = Writer(new Between(WriteStep.BeforeTheEvent, () => UploadAsync(Dose(eventType, Pump))));

        await writer.CreateTreatmentsAsync([Dose(eventType, Relay)]);

        _sent.Should().ContainSingle(s => s.Action == "create");
        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>
    /// The group is served under the row stored first, whose own write finds the dose already announced under the
    /// other row's id. Clients keep it once, under that id, until their next read.
    /// </summary>
    [Fact]
    public async Task A_dose_stored_first_and_linked_last_is_not_sent_under_a_second_id()
    {
        string? announced = null;
        var writer = Writer(new Between(
            WriteStep.BeforeTheLink, async () => announced = await UploadAsync(Dose("Correction Bolus", Pump))));

        await writer.CreateTreatmentsAsync([Detailed(Dose("Correction Bolus", OtherPump))]);

        _sent.Should().Equal(("create", announced!));
        _v1.Should().ContainSingle();
        _v3.Should().ContainSingle();
    }

    /// <summary>
    /// As <see cref="A_dose_stored_first_and_linked_last_is_not_sent_under_a_second_id"/>, where the meal's carbs are
    /// served as part of its bolus: they take the group over, or fill a field of the carbs that keep it.
    /// </summary>
    [Theory]
    [InlineData(Relay, Pump)]
    [InlineData(Pump, OtherPump)]
    public async Task A_meal_stored_first_and_linked_last_is_not_sent_under_a_second_id(string linkedFirst, string storedFirst)
    {
        string? announced = null;
        var writer = Writer(new Between(WriteStep.BeforeTheLink, async () => announced = await UploadAsync(Meal(linkedFirst))));
        var meal = Meal(storedFirst);
        meal.AbsorptionTime = 180;

        await writer.CreateTreatmentsAsync([meal]);

        _sent.Should().Equal(("create", announced!));
        HoldsOnce(insulin: 2.35, carbs: 24);
    }

    /// <summary>The bolus is held under the other row's id, which leaves the meal's carbs with no document.</summary>
    [Fact]
    public async Task A_meal_whose_bolus_is_held_under_another_id_sends_its_carbs_apart()
    {
        string? announced = null;
        var writer = Writer(new Between(
            WriteStep.BeforeTheLink, async () => announced = await UploadAsync(Dose("Correction Bolus", Relay))));

        await writer.CreateTreatmentsAsync([Meal(Pump)]);

        _sent.Should().HaveCount(2).And.OnlyContain(s => s.Action == "create");
        _sent[0].Id.Should().Be(announced);
        HoldsOnce(insulin: 2.35, carbs: 24);
    }

    [Fact]
    public async Task A_lone_temp_basal_is_created_and_updated_under_its_own_id()
    {
        var temp = Dose("Temp Basal", Pump);
        var key = temp.Id;
        var id = await UploadAsync(temp);
        await UploadAsync(Lasting(Dose("Temp Basal", Pump), key, minutes: 60));

        _sent.Should().Equal(("create", id), ("update", id));
        _writeBack.Should().Equal(("create", id), ("update", id));
        await HoldsWhatReadsServeAsync(id);
    }

    [Fact]
    public async Task A_temp_basal_that_takes_the_group_over_updates_the_document_held()
    {
        var relayed = await UploadAsync(Dose("Temp Basal", Relay));
        Forget();

        await UploadAsync(Dose("Temp Basal", Pump));

        _sent.Should().Equal(("update", relayed));
        await HoldsWhatReadsServeAsync(relayed);
    }

    /// <summary>Write-back is told of the row the re-send wrote, under that row's own id.</summary>
    [Fact]
    public async Task A_resent_temp_basal_that_took_a_group_over_updates_the_document_held()
    {
        var relayed = await UploadAsync(Dose("Temp Basal", Relay));
        var temp = Dose("Temp Basal", Pump);
        var key = temp.Id;
        var own = await UploadAsync(temp);
        Forget();

        await UploadAsync(Lasting(Dose("Temp Basal", Pump), key, minutes: 60));

        _sent.Should().Equal(("update", relayed));
        _writeBack.Should().Equal(("update", own));
        await HoldsWhatReadsServeAsync(relayed);
    }

    [Fact]
    public async Task A_resent_temp_basal_reads_hide_sends_no_second_document()
    {
        var shown = await UploadAsync(Dose("Temp Basal", Pump));
        var temp = Dose("Temp Basal", OtherPump);
        temp.Notes = "before lunch";
        var key = temp.Id;
        var own = await UploadAsync(temp);
        await HoldsWhatReadsServeAsync();
        Forget();

        var resend = Dose("Temp Basal", OtherPump);
        resend.Id = key;
        resend.Notes = "after lunch";
        await UploadAsync(resend);

        _sent.Should().NotContain(s => s.Id == own);
        _v1.Should().ContainSingle(d => d.Id == shown);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The edited row stays in its group also when it moves out of reach of its copies.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 20)]
    [InlineData(false, 20)]
    public async Task An_edited_temp_basal_that_took_a_group_over_updates_the_document_held(bool patch, int movedMinutes)
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(At).AddMinutes(movedMinutes);
        var relayed = await UploadAsync(Dose("Temp Basal", Relay));
        var own = await UploadAsync(Dose("Temp Basal", Pump));
        Forget();

        if (patch)
            await Service.PatchTreatmentAsync(relayed, JsonSerializer.SerializeToElement(
                new { duration = 60, created_at = start.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") }));
        else
            await Service.UpdateTreatmentAsync(
                relayed, Lasting(Dose("Temp Basal", Pump, start.ToUnixTimeMilliseconds()), relayed, minutes: 60));

        _sent.Should().Equal(("update", relayed));
        _writeBack.Should().Equal(("update", relayed));
        _upstreamKeys.Should().Equal([own], "the document upstream is keyed by the row the edit wrote");
        await HoldsWhatReadsServeAsync(relayed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_temp_basal_with_a_copy_is_read_and_edited_under_the_id_lists_serve(bool byItsOwnId)
    {
        var relayed = await UploadAsync(Dose("Temp Basal", Relay));
        var own = await UploadAsync(Dose("Temp Basal", Pump));
        var id = byItsOwnId ? own : relayed;
        Forget();

        (await Service.GetTreatmentByIdAsync(id))!.Id.Should().Be(relayed);
        (await Service.PatchTreatmentAsync(id, MovedByAMinute))!.Id.Should().Be(relayed);
        (await Service.UpdateTreatmentAsync(id, Lasting(Dose("Temp Basal", Pump), id, minutes: 60)))!.Id.Should().Be(relayed);

        _sent.Should().Equal(("update", relayed), ("update", relayed));
        _upstreamKeys.Should().Equal(own, own);
        await HoldsWhatReadsServeAsync(relayed);
    }

    /// <summary>
    /// The pump's record is shown and the relay's is hidden, and both are deleted whichever is named. A client can hold
    /// the pump's own id, as its uploader does from the answer to its create.
    /// </summary>
    [Theory]
    [InlineData("the served id")]
    [InlineData("the shown record's own id")]
    [InlineData("the shown record's uuid")]
    [InlineData("the hidden record's uuid")]
    public async Task A_deleted_temp_basal_is_gone_from_clients_under_each_id_they_hold_it_by(string named)
    {
        var relayed = await UploadAsync(Dose("Temp Basal", Relay));
        var own = await UploadAsync(Dose("Temp Basal", Pump));
        _v1.Add((own, "{}"));
        _v3[own] = "{}";
        var id = named switch
        {
            "the served id" => relayed,
            "the shown record's own id" => own,
            "the shown record's uuid" => await RowOfAsync(own),
            _ => await RowOfAsync(relayed),
        };
        Forget();

        (await Service.DeleteTreatmentAsync(id)).Should().BeTrue();

        _sent.Should().Equal(("delete", relayed), ("delete", own));
        _v1.Should().BeEmpty();
        _v3.Should().BeEmpty();
        (await Service.GetTreatmentsAsync(find: null, count: 100)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_deleted_temp_basal_with_no_copy_is_told_of_once()
    {
        var id = await UploadAsync(Dose("Temp Basal", Pump));
        Forget();

        await Service.DeleteTreatmentAsync(id);

        _sent.Should().Equal(("delete", id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_temp_basal_its_pump_takes_back_leaves_clients_the_copy_under_the_id_they_hold(bool upload)
    {
        var relayed = await UploadAsync(Dose("Temp Basal", Relay));
        var own = await UploadAsync(Dose("Temp Basal", Pump));
        Forget();

        if (upload)
        {
            await InvalidateAsync("Temp Basal", own);
        }
        else
        {
            var invalid = Lasting(Dose("Temp Basal", Pump), own, minutes: 30);
            invalid.IsValid = false;
            (await Service.UpdateTreatmentAsync(own, invalid))!.Id.Should().Be(relayed);
        }

        _sent.Should().Equal(("delete", own), ("update", relayed));
        _v1.Should().ContainSingle().Which.Id.Should().Be(relayed);
        await V3HoldsWhatReadsServeAsync(relayed);
    }

    /// <summary>The relay's record gave the temp basal its id, which goes with it.</summary>
    [Fact]
    public async Task A_temp_basal_whose_first_record_is_taken_back_moves_to_the_copys_id()
    {
        var relayed = await UploadAsync(Dose("Temp Basal", Relay));
        var own = await UploadAsync(Dose("Temp Basal", Pump));
        Forget();

        await InvalidateAsync("Temp Basal", relayed);

        _sent.Should().Equal(("delete", relayed), ("create", own));
        _v1.Should().ContainSingle().Which.Id.Should().Be(own);
        await V3HoldsWhatReadsServeAsync(own);
    }

    /// <summary>An overlapping edit makes the write read both again, and reads serve both under one id.</summary>
    [Fact]
    public async Task Two_copies_of_a_temp_basal_in_one_write_both_go_upstream_after_an_overlapping_edit()
    {
        Treatment[] upload = [Dose("Temp Basal", Relay), Dose("Temp Basal", Pump)];
        var (relayed, own) = (upload[0].Id!, upload[1].Id!);
        var writer = Writer(new Between(
            WriteStep.AfterTheReadBack, () => Service.PatchTreatmentAsync(own, MovedByAMinute)));

        await writer.CreateTreatmentsAsync(upload);

        _writeBack.Where(w => w.Action == "create").Select(w => w.Id).Should().BeEquivalentTo([relayed, own]);
        _upstreamKeys.Should().Contain(relayed).And.Contain(own);
    }

    private async Task<string> RowOfAsync(string legacyId)
    {
        await using var db = _db.CreateContext(TenantId);
        return (await db.TempBasals.AsNoTracking().SingleAsync(t => t.LegacyId == legacyId)).Id.ToString();
    }

    [Fact]
    public async Task A_batch_sends_each_treatment_by_what_became_of_its_own_records()
    {
        const long hour = 3_600_000;
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var carbs = _v1.Single(d => d.Id != bolus).Id;
        await UploadAsync(Dose("Correction Bolus", Pump, At + 6 * hour));
        Forget();

        var answered = (await Service.CreateTreatmentsAsync(
        [
            Dose("Correction Bolus", OtherPump, At + 6 * hour),
            Resent(Meal(OtherPump), key, carbs: 30),
            Dose("Correction Bolus", OtherPump, At + 12 * hour),
        ])).Select(t => t.Id!).ToList();

        _sent.Should().Equal(("create", answered[2]), ("update", carbs));
        _writeBack.Should().Equal(("create", answered[0]), ("create", answered[2]), ("update", answered[1]));
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The meal's event type fills the dose served, so that dose is updated too.</summary>
    [Fact]
    public async Task A_meal_whose_bolus_is_hidden_creates_its_carbs()
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        Forget();

        await UploadAsync(Meal(OtherPump));

        _sent.Should().HaveCount(2).And.Contain(("update", bolus)).And.ContainSingle(s => s.Action == "create");
        await HoldsWhatReadsServeAsync();
        _v1.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_meal_whose_carbs_are_hidden_creates_its_bolus()
    {
        var carbs = await UploadAsync(Dose("Carb Correction", Pump));
        Forget();

        await UploadAsync(Meal(OtherPump));

        _sent.Should().HaveCount(2).And.Contain(("update", carbs)).And.ContainSingle(s => s.Action == "create");
        await HoldsWhatReadsServeAsync();
        _v1.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_meal_whose_bolus_is_taken_over_is_updated_and_its_carbs_are_created()
    {
        var meal = await UploadAsync(Meal(Relay));
        Forget();

        await UploadAsync(Dose("Correction Bolus", Pump));

        _sent.Should().HaveCount(2).And.Contain(("update", meal)).And.ContainSingle(s => s.Action == "create");
        await HoldsWhatReadsServeAsync();
    }

    [Fact]
    public async Task A_meal_whose_carbs_are_taken_over_loses_them_to_a_treatment_of_their_own()
    {
        var meal = await UploadAsync(Meal(Relay));
        Forget();

        await UploadAsync(Dose("Carb Correction", Pump));

        _sent.Should().HaveCount(2).And.Contain(("update", meal)).And.ContainSingle(s => s.Action == "create");
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The other source's write is stored, linked and sent in full at the step.</summary>
    [Theory]
    [InlineData("Correction Bolus", nameof(WriteStep.BeforeTheEvent), Relay, Pump)]
    [InlineData("Correction Bolus", nameof(WriteStep.BeforeTheEvent), Pump, OtherPump)]
    [InlineData("Correction Bolus", nameof(WriteStep.BeforeTheSend), Relay, Pump)]
    [InlineData("Correction Bolus", nameof(WriteStep.BeforeTheSend), Pump, OtherPump)]
    [InlineData("Carb Correction", nameof(WriteStep.BeforeTheSend), Relay, Pump)]
    [InlineData("Temp Basal", nameof(WriteStep.BeforeTheSend), Relay, Pump)]
    [InlineData("Meal Bolus", nameof(WriteStep.BeforeTheEvent), Relay, Pump)]
    [InlineData("Meal Bolus", nameof(WriteStep.BeforeTheSend), Relay, Pump)]
    public async Task Two_overlapping_writes_leave_what_reads_serve(string eventType, string step, string first, string second)
    {
        var other = Detailed(Dose(eventType, second));
        var writer = Writer(new Between(Enum.Parse<WriteStep>(step), () => UploadAsync(other), LastModelOf(eventType)));

        await writer.CreateTreatmentsAsync([Dose(eventType, first)]);

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The bolus is served under the meal's id and the carbs apart, which the other write announces first.</summary>
    [Theory]
    [InlineData(nameof(WriteStep.BeforeTheEvent))]
    [InlineData(nameof(WriteStep.BeforeTheSend))]
    public async Task A_meal_whose_bolus_alone_is_taken_over_before_its_event_sends_its_carbs_once(string step)
    {
        var writer = Writer(new Between(
            Enum.Parse<WriteStep>(step), () => UploadAsync(Dose("Correction Bolus", Pump)), typeof(CarbIntake)));

        await writer.CreateTreatmentsAsync([Meal(Relay)]);

        HoldsOnce(insulin: 2.35, carbs: 24);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>
    /// The meal is stored first and linked last, while the linked bolus has sent nothing: the meal sends its carbs
    /// apart, and the bolus is then served as that meal.
    /// </summary>
    [Fact]
    public async Task Carbs_sent_apart_are_not_sent_again_by_the_event_of_the_other_source()
    {
        var linked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mealSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? bolus = null;
        var bolusWriter = Writer(new Between(WriteStep.BeforeTheEvent, () =>
        {
            linked.SetResult();
            return mealSent.Task;
        }));
        var mealWriter = Writer(new Between(WriteStep.BeforeTheLink, () =>
        {
            bolus = bolusWriter.CreateTreatmentsAsync([Dose("Correction Bolus", Relay)]);
            return Task.WhenAny(linked.Task, bolus);
        }));

        await mealWriter.CreateTreatmentsAsync([Meal(Pump)]);
        _sent.Should().ContainSingle("the bolus has sent nothing yet").Which.Action.Should().Be("create");
        mealSent.SetResult();
        await bolus!;

        HoldsOnce(insulin: 2.35, carbs: 24);
        await HoldsShownRecordsAsync();
    }

    /// <summary>
    /// The first source's V4 events are noted, but no treatment of its is sent. The second one's dose was stored
    /// first, so the group is served under an id clients are never told.
    /// </summary>
    [Theory]
    [InlineData("Correction Bolus", 0)]
    [InlineData("Meal Bolus", 24)]
    public async Task A_dose_linked_last_does_not_correct_the_group_before_the_other_source_creates_it(string eventType, double carbs)
    {
        var readBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? first = null;
        var firstWriter = Writer(new Between(WriteStep.AfterTheReadBack, () =>
        {
            readBack.SetResult();
            return lastSent.Task;
        }));
        var lastWriter = Writer(new Between(WriteStep.BeforeTheLink, () =>
        {
            first = firstWriter.CreateTreatmentsAsync([Dose(eventType, Relay)]);
            return Task.WhenAny(readBack.Task, first);
        }));

        await lastWriter.CreateTreatmentsAsync([Dose(eventType, Pump)]);
        _sent.Should().BeEmpty("the group is the first source's to create");
        lastSent.SetResult();
        await first!;

        _sent.Should().ContainSingle().Which.Action.Should().Be("create");
        HoldsOnce(insulin: 2.35, carbs);
        await HoldsShownRecordsAsync();
    }

    /// <summary>The meal was sent whole after the bolus began, so its carbs move to a treatment of their own.</summary>
    [Fact]
    public async Task A_bolus_that_began_before_a_meal_was_sent_moves_the_carbs_out_of_it()
    {
        string? meal = null;
        var writer = Writer(new Between(WriteStep.BeforeItIsStored, async () => meal = await UploadAsync(Meal(Relay))));

        await writer.CreateTreatmentsAsync([Dose("Correction Bolus", Pump)]);

        _sent[0].Should().Be(("create", meal!));
        _sent.Where(s => s.Action == "create").Should().HaveCount(2);
        HoldsOnce(insulin: 2.35, carbs: 24);
        await HoldsWhatReadsServeAsync();
    }

    [Fact]
    public async Task A_deleted_treatment_is_no_longer_one_clients_were_told_of()
    {
        var overlapping = new OverlappingWrites(_recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);
        var id = await UploadAsync(Dose("Correction Bolus", Pump));
        Guid[] row = [_v4.Keys.Single()];
        var sent = new HashSet<string> { id };
        overlapping.Tell(row, id, sent, creates: false).Should().Be(Telling.Here);

        (await Service.DeleteTreatmentAsync(id)).Should().BeTrue();

        overlapping.Tell(row, id, sent, creates: false).Should().Be(Telling.Unknown);
    }

    [Fact]
    public async Task An_edit_that_another_edit_overtakes_leaves_the_later_one()
    {
        var dose = Dose("Correction Bolus", Pump);
        var key = dose.Id;
        await UploadAsync(dose);
        var later = Dose("Correction Bolus", Pump);
        later.Insulin = 3;
        var earlier = Dose("Correction Bolus", Pump);
        earlier.Insulin = 2.5;
        var writer = Writer(new Between(WriteStep.BeforeTheSend, () => UploadAsync(Resent(later, key))));

        await writer.CreateTreatmentsAsync([Resent(earlier, key)]);

        HoldsOnce(insulin: 3, carbs: 0);
        await HoldsWhatReadsServeAsync();
    }

    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Carb Correction")]
    [InlineData("Meal Bolus")]
    public async Task An_edit_sent_after_a_delete_sends_the_removal_again(string eventType)
    {
        var id = await UploadAsync(Dose(eventType, Pump));
        Forget();
        var writer = Writer(new Between(WriteStep.BeforeTheSend, () => Service.DeleteTreatmentAsync(id)));

        await writer.PatchTreatmentAsync(id, MovedByAMinute);

        _sent.Should().Equal(("delete", id), ("update", id), ("delete", id));
        _writeBack.Should().BeEmpty("the dose was gone before it was sent upstream");
        _v1.Should().BeEmpty();
        _v3.Should().BeEmpty();
    }

    /// <summary>The edit does not read back, so it is sent under its upsert key, and its removal too.</summary>
    [Fact]
    public async Task An_edit_deleted_before_its_read_back_leaves_no_document()
    {
        var dose = Dose("Correction Bolus", Pump);
        dose.Id = "0195f0a1-b2c3-7d4e-8f60-a1b2c3d4e5f6";
        var id = await UploadAsync(dose);
        var writer = Writer(new Between(WriteStep.BeforeTheEvent, () => Service.DeleteTreatmentAsync(id)));

        await writer.PatchTreatmentAsync(id, MovedByAMinute);

        _v1.Should().BeEmpty();
        _v3.Should().BeEmpty();
        _v4.Should().BeEmpty();
    }

    [Fact]
    public async Task A_delete_after_an_edit_is_sent_once()
    {
        var id = await UploadAsync(Dose("Correction Bolus", Pump));
        await Service.PatchTreatmentAsync(id, MovedByAMinute);
        Forget();

        await Service.DeleteTreatmentAsync(id);

        _sent.Should().Equal(("delete", id));
    }

    /// <summary>
    /// The pump takes its own record back with <c>isValid: false</c>, and the relay's copy, whose id the dose is
    /// served under, stays.
    /// </summary>
    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Carb Correction")]
    [InlineData("Temp Basal")]
    public async Task An_edit_sent_after_the_delete_of_its_row_leaves_the_dose_a_copy_still_serves(string eventType)
    {
        var relayed = await UploadAsync(Dose(eventType, Relay));
        var dose = Dose(eventType, Pump);
        var key = dose.Id;
        await UploadAsync(dose);
        Forget();
        var writer = Writer(new Between(WriteStep.BeforeTheSend, () => InvalidateAsync(eventType, key)));

        await writer.PatchTreatmentAsync(relayed, MovedByAMinute);

        _sent.Last().Should().Be(("update", relayed));
        await V3HoldsWhatReadsServeAsync(relayed);
    }

    [Fact]
    public async Task An_edit_sends_no_removal_of_a_temp_basal_stored_again_since_its_delete()
    {
        var temp = Dose("Temp Basal", Pump);
        var key = temp.Id;
        var id = await UploadAsync(temp);
        Forget();
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            await InvalidateAsync("Temp Basal", key);
            await UploadAsync(Lasting(Dose("Temp Basal", Pump), key, minutes: 60));
        }));

        await writer.PatchTreatmentAsync(id, MovedByAMinute);

        _sent.Should().ContainSingle(s => s.Action == "delete");
        _sent.Last().Should().Be(("update", id));
        await V3HoldsWhatReadsServeAsync(id);
    }

    private static readonly JsonElement MovedByAMinute = JsonSerializer.SerializeToElement(new
    {
        created_at = DateTimeOffset.FromUnixTimeMilliseconds(At).AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
    });

    private async Task InvalidateAsync(string eventType, string? key)
    {
        var invalid = Dose(eventType, Pump);
        invalid.Id = key;
        invalid.IsValid = false;
        await Service.CreateTreatmentsAsync([invalid]);
    }

    private async Task V3HoldsWhatReadsServeAsync(string only)
    {
        var served = (await Service.GetTreatmentsAsync(find: null, count: 100)).Should().ContainSingle().Subject;
        served.Id.Should().Be(only);
        _v3.Should().ContainSingle().Which.Value.Should().Be(Wire(served));
    }

    private static Type? LastModelOf(string eventType) => eventType == "Meal Bolus" ? typeof(CarbIntake) : null;

    /// <summary>A storage delete makes AAPS invalidate the dose it uploaded itself.</summary>
    [Fact]
    public async Task No_write_that_hides_a_copy_sends_a_delete()
    {
        await UploadAsync(Dose("Carb Correction", Relay));
        await UploadAsync(Dose("Correction Bolus", Relay));
        await UploadAsync(Meal(Pump));
        await UploadAsync(Meal(OtherPump));

        _sent.Should().NotContain(s => s.Action == "delete");
    }

    private Treatment Dose(string eventType, string source, long? at = null)
    {
        var dose = new Treatment
        {
            Id = $"65f0a1b2c3d4e5f6{++_uploads:x8}",
            EventType = eventType,
            Mills = at ?? At,
            DataSource = source,
        };
        if (eventType == "Temp Basal")
        {
            dose.Absolute = 1.2;
            dose.Duration = 30;
            return dose;
        }

        dose.Insulin = eventType == "Carb Correction" ? null : 2.35;
        dose.Carbs = eventType == "Correction Bolus" ? null : 24;
        return dose;
    }

    private static Treatment Lasting(Treatment temp, string? id, double minutes)
    {
        temp.Id = id;
        temp.Duration = minutes;
        return temp;
    }

    private Treatment Meal(string source) => Dose("Meal Bolus", source);

    private static Treatment Resent(Treatment upload, string? id, double? carbs = null)
    {
        upload.Id = id;
        upload.Carbs = carbs ?? upload.Carbs;
        return upload;
    }

    private static Treatment Detailed(Treatment dose)
    {
        if (dose.Insulin is not null)
            dose.InsulinType = "Novorapid";
        else
            dose.AbsorptionTime = 180;
        return dose;
    }

    private async Task<string> UploadAsync(Treatment treatment) =>
        (await Service.CreateTreatmentsAsync([treatment])).Single().Id!;

    private void Forget()
    {
        _sent.Clear();
        _writeBack.Clear();
        _upstreamKeys.Clear();
    }

    /// <summary>Each client counts the dose once, under whatever ids and in however many documents.</summary>
    private void HoldsOnce(double insulin, double carbs)
    {
        foreach (var documents in new[] { _v1.Select(d => d.Json), _v3.Values })
        {
            var held = documents.Select(json => JsonSerializer.Deserialize<Treatment>(json)!).ToList();
            held.Sum(t => t.Insulin ?? 0).Should().Be(insulin);
            held.Sum(t => t.Carbs ?? 0).Should().Be(carbs);
        }
    }

    private async Task HoldsWhatReadsServeAsync(string? only = null)
    {
        var served = (await Service.GetTreatmentsAsync(find: null, count: 100)).ToList();
        if (only is not null)
            served.Should().ContainSingle().Which.Id.Should().Be(only);

        var documents = served.Select(Wire).ToList();
        _v1.Select(d => d.Json).Should().BeEquivalentTo(documents, "a v1 client applied each delta");
        _v3.Values.Should().BeEquivalentTo(documents, "a v3 client applied each storage event");
        await HoldsShownRecordsAsync();
    }

    /// <summary>A V4 list holds the records reads show, as they are stored.</summary>
    private async Task HoldsShownRecordsAsync()
    {
        await using var db = _db.CreateContext(TenantId);
        IV4Record[] shown =
        [
            .. (await db.Boluses.AsNoTracking().Where(e => !e.IsDuplicate).ToListAsync()).Select(BolusMapper.ToDomainModel),
            .. (await db.CarbIntakes.AsNoTracking().Where(e => !e.IsDuplicate).ToListAsync()).Select(CarbIntakeMapper.ToDomainModel),
            .. (await db.TempBasals.AsNoTracking().Where(e => !e.IsDuplicate).ToListAsync()).Select(TempBasalMapper.ToDomainModel),
            .. (await db.Notes.AsNoTracking().Where(e => !e.IsDuplicate).ToListAsync()).Select(NoteMapper.ToDomainModel),
        ];
        _v4.Keys.Should().BeEquivalentTo(shown.Select(record => record.Id), "a V4 list applied each event");
        _v4.Values.Select(DosesOf).Should().BeEquivalentTo(shown.Select(DosesOf));
    }

    private static (Guid Id, double? Dose) DosesOf(IV4Record record) => (record.Id, record switch
    {
        Bolus bolus => bolus.Insulin,
        CarbIntake carbs => carbs.Carbs,
        TempBasal temp => temp.Rate,
        _ => null,
    });

    private void ReceiveV4(object payload)
    {
        var record = (IV4Record)payload.GetType().GetProperty("doc")!.GetValue(payload)!;
        _v4[record.Id] = record;
    }

    private static string Wire(object document) => JsonSerializer.Serialize(document, document.GetType());

    /// <summary>A v1 client appends a created document, whatever id it has.</summary>
    private void ReceiveCreate(object document)
    {
        var id = ((Treatment)document).Id!;
        _sent.Add(("create", id));
        _v1.Add((id, Wire(document)));
        _v3[id] = Wire(document);
    }

    /// <summary>A v1 client drops an update of a document it does not hold.</summary>
    private void ReceiveUpdate(object document)
    {
        var id = ((Treatment)document).Id!;
        _sent.Add(("update", id));
        if (_v1.FindIndex(d => d.Id == id) is >= 0 and var at)
            _v1[at] = (id, Wire(document));
        _v3[id] = Wire(document);
    }

    private void ReceiveDelete(string id)
    {
        _sent.Add(("delete", id));
        _v1.RemoveAll(d => d.Id == id);
        _v3.Remove(id);
    }

    /// <summary>Stands between the read of what a treatment event sends and its send.</summary>
    private sealed class InterruptedSend(IDataEventSink<Treatment> sink, Between between) : IDataEventSink<Treatment>
    {
        public async Task OnServedChangedAsync(
            IReadOnlyList<Treatment> created, IReadOnlyList<Treatment> updated, CancellationToken ct = default)
        {
            await between.ReachedAsync(WriteStep.BeforeTheSend);
            await sink.OnServedChangedAsync(created, updated, ct);
        }

        public Task OnCreatedAsync(IReadOnlyList<Treatment> items, CancellationToken ct = default) => sink.OnCreatedAsync(items, ct);

        public Task OnUpdatedAsync(Treatment item, CancellationToken ct = default) => sink.OnUpdatedAsync(item, ct);

        public Task OnDeletedAsync(Treatment? item, CancellationToken ct = default) => sink.OnDeletedAsync(item, ct);
    }
}
