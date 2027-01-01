using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Legacy.Socket;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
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
    private static readonly Guid Credential = Guid.Parse("00000000-0000-0000-0000-0000000000c1");
    private const string Pump = DataSources.MyLifeConnector;
    private const string OtherPump = DataSources.AndroidAps;
    private const string ThirdPump = DataSources.Trio;
    private const string Relay = DataSources.TidepoolConnector;
    private const string OtherRelay = DataSources.GlookoConnector;

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly List<(string Action, string Id)> _sent = [];
    private readonly List<(string Action, string Id)> _writeBack = [];
    private readonly List<Treatment> _created = [];
    private readonly List<Treatment> _documents = [];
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
                _created.AddRange(items);
            })
            .Returns(Task.CompletedTask);
        writeBack.Setup(s => s.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback<Treatment, CancellationToken>((item, _) =>
            {
                _writeBack.Add(("update", item.Id!));
                _documents.Add(item);
            })
            .Returns(Task.CompletedTask);
        writeBack.Setup(s => s.OnDeletedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback<Treatment, CancellationToken>((item, _) => _writeBack.Add(("delete", item.Id!)))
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

    private OverlappingWrites Scope() =>
        new(_recent, SettableTenantAccessor.Resolved(TenantId), NullLogger<OverlappingWrites>.Instance);

    /// <summary>A request's treatment service, in which <paramref name="between"/> runs once at the step it names.</summary>
    private ITreatmentService Writer(Between? between = null, OverlappingWrites? scope = null)
    {
        var contexts = _contexts;
        var linker = new InterruptedLinker(DeduplicationModules.Linker(contexts), between);
        var audit = new AuditContext { AuthType = nameof(AuthType.ApiKey), TokenId = Credential };
        var hiddenCopies = new HiddenTreatmentCopies();
        var overlapping = scope ?? Scope();
        var changes = new SubscribersPublisher(
            hiddenCopies, new InterruptedAnnouncement(between),
            new SignalRRecordChangeSubscriber(_broadcast, new StoredRecordCorrections(overlapping, overlapping, contexts)));
        var boluses = new BolusRepository(contexts, linker, audit, NullLogger<BolusRepository>.Instance, changes);
        var carbs = new CarbIntakeRepository(contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance, changes);
        var checks = new BGCheckRepository(contexts, linker, audit, NullLogger<BGCheckRepository>.Instance, changes);
        var notes = new NoteRepository(contexts, linker, audit, NullLogger<NoteRepository>.Instance, changes);
        var events = new DeviceEventRepository(contexts, linker, audit, NullLogger<DeviceEventRepository>.Instance, changes);
        var tempBasals = new TempBasalRepository(contexts, linker, audit, NullLogger<TempBasalRepository>.Instance, changes);
        var calculations = new BolusCalculationRepository(contexts, linker, audit, NullLogger<BolusCalculationRepository>.Instance, changes);
        var decomposer = TreatmentDecomposerDoubles.Build(
            contexts, bolus: boluses, tempBasal: tempBasals, carbIntake: carbs, bgCheck: checks, note: notes,
            deviceEvent: events, bolusCalculation: calculations, foods: _foods, audit: audit,
            changes: changes);
        return WritingTreatmentService.Over(
            decomposer, tempBasals, boluses, carbs, checks, notes, events, calculations, contexts, _foods,
            between is null ? _events : new InterruptedSend(_events, between), hiddenCopies, overlapping, between);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>The notes are stored in a row of their own beside a dose that stays as it was.</summary>
    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Carb Correction")]
    [InlineData("Meal Bolus")]
    [InlineData("Temp Basal")]
    [InlineData("Bolus Wizard")]
    [InlineData("Bolus Wizard", false)]
    public async Task A_treatment_sent_again_with_notes_for_the_first_time_is_one_update(string eventType, bool insulin = true)
    {
        var first = Dose(eventType, Pump);
        var key = first.Id;
        first.Insulin = insulin ? first.Insulin : null;
        var served = await UploadAsync(first);
        Forget();

        var again = Resent(Dose(eventType, Pump), key);
        again.Insulin = first.Insulin;
        again.Notes = "before lunch";
        await UploadAsync(again);

        _sent.Should().Equal(("update", served));
        _writeBack.Should().Equal(("update", served));
        _v1.Should().ContainSingle();
        JsonSerializer.Deserialize<Treatment>(_v1[0].Json)!.Notes.Should().Be("before lunch");
        await HoldsWhatReadsServeAsync(served);
    }

    /// <summary>Another record is added beside one that stays as it was: the first carbs, dose or calculation of a treatment.</summary>
    [Theory]
    [InlineData("Correction Bolus", "Meal Bolus")]
    [InlineData("Carb Correction", "Meal Bolus")]
    [InlineData("Correction Bolus", "Bolus Wizard")]
    [InlineData("Carb Correction", "Bolus Wizard")]
    public async Task A_treatment_sent_again_with_a_part_more_is_not_a_second_document(string before, string after)
    {
        var first = Dose(before, Pump);
        await UploadAsync(first);
        var key = _v1.Single().Id;
        Forget();

        var served = await UploadAsync(Resent(Dose(after, Pump), first.Id));

        _writeBack.Should().OnlyContain(w => w.Action == "update").And.NotBeEmpty();
        _sent.Should().Equal(served == key ? [("update", key)] : [("delete", key), ("create", served)]);
        await HoldsWhatReadsServeAsync(served);
        HoldsOnce(insulin: 2.35, carbs: 24);
    }

    /// <summary>Reads show the other source's dose, and the notes as a treatment of their own.</summary>
    [Fact]
    public async Task A_hidden_dose_sent_again_with_notes_creates_the_notes_and_no_dose()
    {
        var first = await UploadAsync(Dose("Correction Bolus", Pump));
        var copy = Dose("Correction Bolus", OtherPump);
        var key = copy.Id;
        await UploadAsync(copy);
        Forget();

        var again = Resent(Dose("Correction Bolus", OtherPump), key);
        again.Notes = "before lunch";
        await UploadAsync(again);

        _sent.Where(s => s.Action == "create").Should().ContainSingle().Which.Id.Should().NotBe(first);
        _writeBack.Should().OnlyContain(w => w.Action == "update").And.NotBeEmpty();
        HoldsOnce(insulin: 2.35, carbs: 0);
        await HoldsWhatReadsServeAsync();
    }

    [Fact]
    public async Task A_treatment_sent_twice_in_one_batch_and_the_second_time_with_notes_is_one_create()
    {
        var first = Dose("Correction Bolus", Pump);
        var again = Resent(Dose("Correction Bolus", Pump), first.Id);
        again.Notes = "before lunch";

        await Service.CreateTreatmentsAsync([first, again]);

        _sent.Should().ContainSingle().Which.Action.Should().Be("create");
        _writeBack.Should().ContainSingle().Which.Action.Should().Be("create");
        await HoldsWhatReadsServeAsync();
    }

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

    /// <summary>The bolus and the carbs are documents clients already hold, so neither is a create, which a v1 client appends.</summary>
    [Fact]
    public async Task A_resent_meal_whose_hidden_bolus_changed_too_updates_both_documents()
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var carbs = _v1.Single(d => d.Id != bolus).Id;
        Forget();

        await UploadAsync(Resent(Detailed(Meal(OtherPump)), key, carbs: 30));

        _sent.Should().BeEquivalentTo([("update", bolus), ("update", carbs)]);
        await HoldsWhatReadsServeAsync();
        HoldsOnce(insulin: 2.35, carbs: 30);
    }

    /// <summary>
    /// Clients hold the carbs alone, and one write gives them a bolus and has another source's copy take their place.
    /// </summary>
    [Fact]
    public async Task Carbs_that_gain_a_bolus_as_a_copy_takes_them_over_keep_their_document()
    {
        var carbs = Meal(Relay);
        carbs.Insulin = null;
        var key = carbs.Id;
        var held = await UploadAsync(carbs);
        Forget();

        await Service.CreateTreatmentsAsync([Resent(Meal(Relay), key), Dose("Carb Correction", Pump)]);

        _sent.Should().ContainSingle(s => s.Action == "update").Which.Id.Should().Be(held);
        _sent.Should().ContainSingle(s => s.Action == "create");
        await HoldsWhatReadsServeAsync();
        HoldsOnce(insulin: 2.35, carbs: 24);
    }

    [Fact]
    public async Task An_edit_written_with_a_new_copy_of_the_dose_updates_the_document_held()
    {
        var dose = Dose("Correction Bolus", Pump);
        var key = dose.Id;
        var held = await UploadAsync(dose);
        Forget();

        await Service.CreateTreatmentsAsync(
            [Resent(Detailed(Dose("Correction Bolus", Pump)), key), Dose("Correction Bolus", OtherPump)]);

        _sent.Should().Equal(("update", held));
        await HoldsWhatReadsServeAsync(held);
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

    /// <param name="keyed">Whether the carbs are stored under the meal's id, under one of their own, or under none.</param>
    [Theory]
    [InlineData("meal")]
    [InlineData("own")]
    [InlineData("none")]
    public async Task A_resent_meal_without_its_carbs_deletes_the_document_of_the_carbs(string keyed)
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var carbs = _v1.Single(d => d.Id != bolus).Id;
        if (keyed != "meal")
            await KeyCarbsAsync(keyed == "own" ? "carbs-of-their-own" : null);
        Forget();

        await UploadAsync(Resent(Dose("Correction Bolus", OtherPump), key));

        _sent.Should().ContainSingle(s => s.Action == "delete").Which.Id.Should().Be(carbs);
        _sent.Should().NotContain(s => s.Action == "create");
        _writeBack.Should().OnlyContain(w => w.Action == "update");
        await HoldsWhatReadsServeAsync(bolus);
        await HoldsShownRecordsAsync();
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

        _sent.Should().ContainSingle(s => s.Action == "delete").Which.Id.Should().Be(carbs);
        await HoldsWhatReadsServeAsync(bolus);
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

    /// <summary>The carbs it loses were a copy, whose whole group goes: clients hold it under the id of the other one.</summary>
    [Fact]
    public async Task A_resent_meal_without_carbs_that_were_a_copy_deletes_the_document_clients_hold()
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var carbs = await UploadAsync(Dose("Carb Correction", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        Forget();

        await UploadAsync(Resent(Dose("Correction Bolus", OtherPump), key));

        _sent.Should().ContainSingle(s => s.Action == "delete").Which.Id.Should().Be(carbs);
        await HoldsWhatReadsServeAsync(bolus);
    }

    /// <summary>
    /// A meal of the Nightscout connector, with carbs another source entered beside its bolus. A pull that takes the
    /// meal back leaves those.
    /// </summary>
    /// <param name="others">The carbs of the other source. Reads serve the larger ones with the bolus.</param>
    [Theory]
    [InlineData(50)]
    [InlineData(10)]
    public async Task A_meal_taken_back_whose_other_carbs_stay_leaves_clients_what_reads_serve(double others)
    {
        var meal = Meal(DataSources.NightscoutConnector);
        var key = meal.Id;
        await UploadAsync(meal);
        var stays = await AddCarbsAsync(others, OtherPump);
        await ReloadAsync();
        var before = await ServedAsync();
        var since = Now();

        using (NightscoutPull.Begin())
            await Service.CreateTreatmentsAsync([Invalid(Meal(DataSources.NightscoutConnector), key)]);

        var gone = before.Where(t => t.Id != stays.ToString()).Select(t => ("delete", t.Id!));
        _sent.Should().BeEquivalentTo(others > 24 ? gone.Append(("create", stays.ToString())) : gone);
        _writeBack.Should().Equal(("delete", before.Single(t => t.Insulin is not null).Id!));
        await HoldsWhatReadsServeAsync(stays.ToString());
        await HoldsShownRecordsAsync();
        await HistoryLeavesWhatReadsServeAsync(before, since);
    }

    /// <summary>
    /// Carbs of another source stay when an upload takes their bolus back, and are served with it again once it is sent
    /// again. Clients held them under their own id meanwhile.
    /// </summary>
    [Theory]
    [InlineData(null, 24)]
    [InlineData(24.0, 24)]
    [InlineData(45.0, 69)]
    public async Task A_bolus_taken_back_and_sent_again_leaves_clients_what_reads_serve(double? carbs, double held)
    {
        var bolus = Dose("Correction Bolus", Pump);
        var key = bolus.Id;
        await UploadAsync(bolus);
        var stays = await AddCarbsAsync(24, OtherPump);
        await ReloadAsync();
        await Service.CreateTreatmentsAsync([Invalid(Dose("Correction Bolus", Pump), key)]);
        await HoldsWhatReadsServeAsync(stays.ToString());

        var meal = Dose(carbs is null ? "Correction Bolus" : "Meal Bolus", Pump);
        await UploadAsync(Resent(meal, key, carbs));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, held);
        await HoldsShownRecordsAsync();
    }

    /// <summary>An app that posted the carbs keeps the id of their record, which names them and not the meal.</summary>
    [Fact]
    public async Task Carbs_taken_back_by_the_id_of_their_record_leave_clients_the_bolus()
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var carbs = await AddCarbsAsync(24, OtherPump);
        await ReloadAsync();

        await Service.CreateTreatmentsAsync([Invalid(Dose("Carb Correction", OtherPump), MongoObjectId.FromGuid(carbs))]);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 0);
    }

    /// <summary>Only the carbs go, so clients keep the bolus under the id they hold the meal under.</summary>
    [Fact]
    public async Task Carbs_taken_back_by_their_own_id_leave_the_bolus_of_their_meal()
    {
        var meal = await UploadAsync(Meal(Pump));
        await KeyCarbsAsync("carbs-of-their-own");
        await ReloadAsync();
        var before = await ServedAsync();
        var since = Now();

        await Service.CreateTreatmentsAsync([Invalid(Dose("Carb Correction", Pump), "carbs-of-their-own")]);

        _sent.Should().Equal(("update", meal));
        await HoldsWhatReadsServeAsync(meal);
        await HoldsShownRecordsAsync();
        await HistoryLeavesWhatReadsServeAsync(before, since);
    }

    /// <summary>
    /// Reads serve the largest carbs of a correlation with its bolus, so an amount that changes puts others in the meal
    /// or takes them out, though nothing was written to those.
    /// </summary>
    /// <param name="write">Which carbs change, and by what: those the meal is sent with, or those served apart.</param>
    [Theory]
    [InlineData("meal sent again", 24, 10, 15)]
    [InlineData("meal sent again", 24, 60, 30)]
    [InlineData("meal edited", 24, 10, 15)]
    [InlineData("meal patched", 24, 10, 15)]
    [InlineData("others sent again", 24, 60, 15)]
    [InlineData("others edited", 24, 60, 15)]
    [InlineData("others patched", 24, 60, 15)]
    [InlineData("others edited", 24, 5, 30)]
    [InlineData("meal sent again", 24, 10, 50)]
    [InlineData("meal sent again", 24, 30, 50)]
    [InlineData("meal patched", 24, 30, 50)]
    public async Task An_amount_that_changes_which_carbs_are_the_meals_leaves_clients_what_reads_serve(
        string write, double sent, double changed, double others)
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        var served = await UploadAsync(Resent(meal, key, sent));
        var other = MongoObjectId.FromGuid(await AddCarbsAsync(others, OtherPump));
        await ReloadAsync();
        var before = await ServedAsync();
        var since = Now();

        switch (write)
        {
            case "meal sent again":
                await UploadAsync(Resent(Meal(Pump), key, changed));
                break;
            case "meal edited":
                await Service.UpdateTreatmentAsync(served, Resent(Meal(Pump), served, changed));
                break;
            case "meal patched":
                await Service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { carbs = changed }));
                break;
            case "others sent again":
                await UploadAsync(Resent(Dose("Carb Correction", OtherPump), other, changed));
                break;
            case "others edited":
                await Service.UpdateTreatmentAsync(other, Resent(Dose("Carb Correction", OtherPump), other, changed));
                break;
            default:
                await Service.PatchTreatmentAsync(other, JsonSerializer.SerializeToElement(new { carbs = changed }));
                break;
        }

        _writeBack.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, write.StartsWith("meal", StringComparison.Ordinal) ? changed + others : sent + changed);
        await HoldsShownRecordsAsync();
        await HistoryLeavesWhatReadsServeAsync(before, since);
    }

    /// <summary>The row of the bolus does not move, and the meal is served under its id.</summary>
    [Theory]
    [InlineData(30.0)]
    [InlineData(null)]
    public async Task Carbs_changed_or_added_beside_a_bolus_reach_a_client_that_reads_only_changes_as_the_meal(double? changed)
    {
        var meal = changed is null ? Dose("Correction Bolus", Pump) : Meal(Pump);
        var key = meal.Id!;
        await UploadAsync(meal);
        var before = await ServedAsync();
        var since = Now();
        if (changed is null)
            await AddCarbsAsync(24, OtherPump);
        else
            await Service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { carbs = changed }));

        await HistoryLeavesWhatReadsServeAsync(before, since);
    }

    [Fact]
    public async Task A_dose_that_changes_which_bolus_is_the_meals_leaves_clients_what_reads_serve()
    {
        var first = Meal(Pump);
        var key = first.Id!;
        await UploadAsync(first);
        await using (var db = await _contexts.CreateAsync())
        {
            var stored = await db.Boluses.SingleAsync();
            db.Boluses.Add(new BolusEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                CorrelationId = stored.CorrelationId,
                Insulin = 1,
                Timestamp = stored.Timestamp,
                DataSource = OtherPump,
                LegacyId = "another-bolus",
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        var before = await ServedAsync();
        var since = Now();
        var smaller = Resent(Meal(Pump), key);
        smaller.Insulin = 0.5;

        await UploadAsync(smaller);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(1.5, 24);
        await HistoryLeavesWhatReadsServeAsync(before, since);
    }

    /// <summary>A write that changes no amount cannot move carbs between treatments, so it costs no read and no event.</summary>
    [Fact]
    public async Task A_meal_sent_again_as_it_was_beside_other_carbs_sends_only_itself()
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        var served = await UploadAsync(meal);
        await AddCarbsAsync(10, OtherPump);
        await ReloadAsync();

        await UploadAsync(Resent(Detailed(Meal(Pump)), key));

        _sent.Should().Equal(("update", served));
        await HoldsWhatReadsServeAsync();
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("socket")]
    [InlineData("take back")]
    [InlineData("delete")]
    [InlineData("insulin")]
    [InlineData("less insulin")]
    [InlineData("insulin sent again")]
    public async Task A_write_that_names_the_carbs_of_a_meal_leaves_clients_what_reads_serve(string write)
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var carbs = MongoObjectId.FromGuid(await AddCarbsAsync(24, OtherPump));
        await ReloadAsync();
        var before = await ServedAsync();
        var since = Now();
        var sent = Resent(Dose("Carb Correction", OtherPump), carbs, 40);

        switch (write)
        {
            case "edit":
                await Service.UpdateTreatmentAsync(carbs, sent);
                break;
            case "socket":
                var socket = new TreatmentSocketCollection(
                    Service, new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
                    NullLogger<TreatmentSocketCollection>.Instance);
                (await (await socket.FindAsync(carbs, default))!.ChangeAsync(new JsonObject { ["carbs"] = 40 }, [], default)).Should().BeTrue();
                break;
            case "take back":
                await Service.UpdateTreatmentAsync(carbs, Invalid(sent, carbs));
                break;
            case "delete":
                await Service.DeleteTreatmentAsync(carbs);
                break;
            case "insulin sent again":
                sent.Insulin = 3;
                await UploadAsync(sent);
                break;
            default:
                sent.Insulin = write == "insulin" ? 3 : 1;
                await Service.UpdateTreatmentAsync(carbs, sent);
                break;
        }

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35 + (sent.Insulin ?? 0), write is "take back" or "delete" ? 0 : 40);
        await HistoryLeavesWhatReadsServeAsync(before, since);
        if (write == "take back")
            _writeBack.Should().Equal([("delete", bolus)], "a take-back is not sent upstream");
        else
            _writeBack.Should().Contain(("update", bolus), "upstream holds the meal as one document");
    }

    private async Task WriteCarbsByAsync(string write, string id, long? at = null)
    {
        var sent = Resent(Dose("Carb Correction", Relay, at), id, 20);
        switch (write)
        {
            case "edit":
                await Service.UpdateTreatmentAsync(id, sent);
                break;
            case "send again":
                await UploadAsync(sent);
                break;
            case "patch":
                await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { carbs = 20 }));
                break;
            case "take back":
                await Service.UpdateTreatmentAsync(id, Invalid(sent, id));
                break;
            case "send invalid":
                await Service.CreateTreatmentsAsync([Invalid(sent, id)]);
                break;
            default:
                await Service.DeleteTreatmentAsync(id);
                break;
        }
    }

    public static TheoryData<string> CarbWrites => ["edit", "send again", "patch", "take back", "send invalid", "delete"];

    /// <summary>
    /// Clients hold the carbs as a treatment of their own, though they were sent with the bolus, whose legacy id they have.
    /// </summary>
    [Theory]
    [MemberData(nameof(CarbWrites))]
    public async Task A_write_of_meal_carbs_served_apart_leaves_the_bolus_they_were_sent_with(string write)
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        await UploadAsync(meal);
        await AddCarbsAsync(50, OtherPump);
        await ReloadAsync();
        var apart = _v1.Single(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Insulin is null).Id;
        var before = await ServedAsync();
        var since = Now();
        var stays = write is "edit" or "send again" or "patch";

        await WriteCarbsByAsync(write, MongoObjectId.FromGuid(Guid.Parse(apart)));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, stays ? 70 : 50);
        await HistoryLeavesWhatReadsServeAsync(before, since);
        if (stays)
        {
            await UploadAsync(Resent(Meal(Pump), key));
            HoldsOnce(2.35, 74);
        }
    }

    /// <summary>The carbs of the meal are shown for those of the other source, whose app never sent the bolus.</summary>
    [Theory]
    [MemberData(nameof(CarbWrites))]
    public async Task A_write_of_carbs_a_meal_took_over_leaves_its_bolus(string write)
    {
        foreach (var byServedId in new[] { false, true })
        {
            var at = At + (byServedId ? 6 : 0) * 3_600_000L;
            var carbs = Dose("Carb Correction", Relay, at);
            var key = carbs.Id!;
            var served = await UploadAsync(carbs);
            await UploadAsync(Dose("Meal Bolus", Pump, at));
            await ReloadAsync();

            await WriteCarbsByAsync(write, byServedId ? MongoObjectId.FromGuid(Guid.Parse(served)) : key);

            await using var db = await _contexts.CreateAsync();
            (await db.Boluses.AsNoTracking().CountAsync(b => b.Insulin == 2.35)).Should().Be(byServedId ? 2 : 1, "{0} {1}", write, byServedId);
            (await ServedAsync()).Sum(t => t.Insulin ?? 0).Should().BeApproximately(byServedId ? 4.7 : 2.35, 1e-9);
        }
    }

    /// <summary>
    /// The carbs keep the legacy id of the meal whatever is sent with them, so the app that sent the meal finds them by it
    /// again, and does not write its carbs onto those of the other source.
    /// </summary>
    [Theory]
    [InlineData("edit", false)]
    [InlineData("edit", true)]
    [InlineData("edit with notes", false)]
    [InlineData("edit with insulin", false)]
    [InlineData("send with insulin", false)]
    [InlineData("patch", true)]
    [InlineData("patch the notes", false)]
    public async Task The_meal_sent_again_after_a_write_of_its_carbs_served_apart_restores_only_them(string write, bool mealHasNotes)
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        meal.Notes = mealHasNotes ? "lunch" : null;
        await UploadAsync(meal);
        await AddCarbsAsync(50, OtherPump);
        await ReloadAsync();
        var apart = _v1.Single(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Insulin is null).Id;
        var id = MongoObjectId.FromGuid(Guid.Parse(apart));
        var insulin = write.EndsWith("insulin", StringComparison.Ordinal) ? 1.0 : 0;

        for (var time = 0; time < 2; time++)
        {
            var sent = Resent(Dose("Carb Correction", Pump), id, 20);
            sent.Notes = write == "edit with notes" ? "synthetic text" : null;
            sent.Insulin = insulin > 0 ? insulin : null;
            if (write.StartsWith("patch", StringComparison.Ordinal))
                await Service.PatchTreatmentAsync(id, write == "patch"
                    ? JsonSerializer.SerializeToElement(new { carbs = 20 })
                    : JsonSerializer.SerializeToElement(new { notes = "synthetic text" }));
            else if (write.StartsWith("send", StringComparison.Ordinal))
                await UploadAsync(sent);
            else
                await Service.UpdateTreatmentAsync(id, sent);

            await HoldsWhatReadsServeAsync();
            HoldsOnce(2.35 + insulin, write == "patch the notes" ? 74 : 70);
            _documents.Where(d => d.LegacyId == key).Should().OnlyContain(
                d => d.Insulin == 2.35, "upstream holds the bolus and the carbs as one document");
        }

        var again = Resent(Meal(Pump), key);
        again.Notes = mealHasNotes ? "lunch" : null;
        await UploadAsync(again);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35 + insulin, 74);
        (await ServedAsync()).Select(t => t.Carbs ?? 0).Where(c => c > 0).Should().BeEquivalentTo([50.0, 24.0]);

        if (insulin > 0)
        {
            await Service.DeleteTreatmentAsync(id);
            await HoldsWhatReadsServeAsync();
            HoldsOnce(2.35, 50);
        }
    }

    /// <summary>The calculation is the bolus's, so a write that names the carbs neither shows it as theirs nor stores one.</summary>
    [Theory]
    [MemberData(nameof(CarbWrites))]
    public async Task A_write_of_carbs_beside_the_bolus_of_a_wizard_leaves_its_calculation(string write)
    {
        var wizard = Dose("Bolus Wizard", Pump);
        wizard.Carbs = null;
        wizard.BloodGlucoseInput = 180;
        await UploadAsync(wizard);
        var carbs = await AddCarbsAsync(24, OtherPump);
        await ReloadAsync();

        await WriteCarbsByAsync(write, MongoObjectId.FromGuid(carbs));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, write is "edit" or "send again" or "patch" ? 20 : 0);
        var served = (await ServedAsync()).Should().ContainSingle().Subject;
        (served.EventType, served.BloodGlucoseInput).Should().Be(("Bolus Wizard", 180.0));
        await using var db = await _contexts.CreateAsync();
        (await db.BolusCalculations.AsNoTracking().CountAsync()).Should().Be(1);
    }

    /// <summary>The app sends the meal again as it was. The carbs a person deleted stay deleted, and are written onto no others.</summary>
    [Fact]
    public async Task The_meal_sent_again_after_its_carbs_served_apart_became_a_dose_leaves_the_others()
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        await UploadAsync(meal);
        await AddCarbsAsync(50, OtherPump);
        await ReloadAsync();
        var apart = _v1.Single(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Insulin is null).Id;
        var id = MongoObjectId.FromGuid(Guid.Parse(apart));
        await Service.UpdateTreatmentAsync(id, Resent(Dose("Correction Bolus", Pump), id));

        await UploadAsync(Resent(Meal(Pump), key));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(4.7, 50);
    }

    [Fact]
    public async Task Carbs_that_lost_their_group_are_changed_and_not_stored_again()
    {
        await UploadAsync(Meal(Pump));
        await using (var db = await _contexts.CreateAsync())
        {
            await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.CorrelationId, (Guid?)null));
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        var apart = _v1.Single(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Insulin is null).Id;

        await WriteCarbsByAsync("edit", MongoObjectId.FromGuid(Guid.Parse(apart)));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 20);
    }

    [Theory]
    [InlineData(true, 20)]
    [InlineData(false, 24)]
    public async Task A_batch_with_a_meal_and_its_carbs_served_apart_leaves_the_others(bool mealFirst, double left)
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        await UploadAsync(meal);
        await AddCarbsAsync(50, OtherPump);
        await ReloadAsync();
        var apart = _v1.Single(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Insulin is null).Id;
        var carbs = Resent(Dose("Carb Correction", Pump), MongoObjectId.FromGuid(Guid.Parse(apart)), 20);
        var again = Resent(Meal(Pump), key);

        await Service.CreateTreatmentsAsync(mealFirst ? [again, carbs] : [carbs, again]);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 50 + left);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("send again")]
    [InlineData("patch")]
    public async Task Carbs_at_another_time_than_their_bolus_stay_on_the_meal_clients_hold(string write)
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var carbs = await AddCarbsAsync(24, OtherPump);
        await using (var db = await _contexts.CreateAsync())
        {
            await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.Timestamp, DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime.AddMinutes(15)));
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        var id = MongoObjectId.FromGuid(carbs);
        var sent = Resent(Dose("Carb Correction", OtherPump, At + 900_000), id, 40);
        if (write == "edit")
            await Service.UpdateTreatmentAsync(id, sent);
        else if (write == "patch")
            await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { carbs = 40 }));
        else
            await UploadAsync(sent);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 40);
    }

    public static TheoryData<string, int, string> WritesOfCarbsWhoseBolusIsHidden
    {
        get
        {
            var data = new TheoryData<string, int, string>();
            foreach (var write in new[] { "edit", "send again", "patch", "patch the notes", "take back", "send invalid", "delete" })
            {
                foreach (var minutes in new[] { 0, 15 })
                {
                    data.Add(write, minutes, Pump);
                    data.Add(write, minutes, Relay);
                }
            }

            return data;
        }
    }

    /// <summary>
    /// Two sources report the bolus and one of them its carbs. Lists serve one bolus, and the carbs apart from it, so a
    /// write that names the carbs says nothing about insulin.
    /// </summary>
    [Theory]
    [MemberData(nameof(WritesOfCarbsWhoseBolusIsHidden))]
    public async Task A_write_of_carbs_whose_bolus_is_hidden_leaves_the_insulin(string write, int minutes, string first)
    {
        var (_, carbs) = await StoreMealBesideItsHiddenBolusAsync(minutes, first);
        var before = await ServedAsync();
        var since = Now();
        var id = MongoObjectId.FromGuid(Guid.Parse(carbs));

        if (write == "patch the notes")
            await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { notes = "synthetic text" }));
        else
            await WriteCarbsByAsync(write, id, At + minutes * 60_000L);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, write switch { "patch the notes" => 24, "edit" or "send again" or "patch" => 20, _ => 0 });
        await HistoryLeavesWhatReadsServeAsync(before, since);
        await using var db = await _contexts.CreateAsync();
        (await db.Boluses.AsNoTracking().Select(b => b.Insulin).ToListAsync()).Should().Equal(2.35, 2.35);
    }

    [Theory]
    [InlineData(0, Pump)]
    [InlineData(15, Pump)]
    [InlineData(0, Relay)]
    [InlineData(15, Relay)]
    public async Task Each_treatment_of_a_list_is_read_by_its_id_as_the_list_serves_it(int minutes, string first)
    {
        await StoreMealBesideItsHiddenBolusAsync(minutes, first);

        await ReadsByIdServeWhatListsServeAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public async Task A_bolus_whose_carbs_are_hidden_is_read_by_its_id_without_them(int minutes)
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        await UploadAsync(Meal(Relay));
        await MoveCarbsAsync(minutes);

        (await ServedAsync()).Should().HaveCount(2);
        await ReadsByIdServeWhatListsServeAsync();
    }

    /// <summary>The other way round: the carbs are the hidden half, and a write of the bolus says nothing about them.</summary>
    [Theory]
    [InlineData("edit", 0)]
    [InlineData("edit", 15)]
    [InlineData("patch", 0)]
    [InlineData("patch", 15)]
    [InlineData("send again", 0)]
    [InlineData("send again", 15)]
    [InlineData("delete", 0)]
    [InlineData("delete", 15)]
    public async Task A_write_of_a_bolus_whose_carbs_are_hidden_leaves_the_carbs(string write, int minutes)
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        await UploadAsync(Meal(Relay));
        await MoveCarbsAsync(minutes);
        await ReloadAsync();
        var before = await ServedAsync();
        var since = Now();
        var id = MongoObjectId.FromGuid(Guid.Parse(before.Single(t => t.Insulin is not null).Id!));
        var sent = Resent(Dose("Correction Bolus", Relay), id);
        sent.Insulin = 3;

        if (write == "edit")
            await Service.UpdateTreatmentAsync(id, sent);
        else if (write == "patch")
            await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { insulin = 3 }));
        else if (write == "send again")
            await UploadAsync(sent);
        else
            await Service.DeleteTreatmentAsync(id);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(write == "delete" ? 0 : 3, 24);
        await HistoryLeavesWhatReadsServeAsync(before, since);
    }

    /// <summary>The app names its own upload. A patch says nothing of the carbs, and a whole document without them takes them out.</summary>
    [Theory]
    [InlineData("patch", 0, 24)]
    [InlineData("patch", 15, 24)]
    [InlineData("edit", 0, 0)]
    [InlineData("delete", 0, 0)]
    public async Task A_write_by_the_id_of_the_upload_reaches_its_hidden_carbs(string write, int minutes, double left)
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id!;
        await UploadAsync(meal);
        await MoveCarbsAsync(minutes);
        await ReloadAsync();

        if (write == "patch")
            await Service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { insulin = 3 }));
        else if (write == "edit")
            await Service.UpdateTreatmentAsync(key, Resent(Dose("Correction Bolus", OtherPump), key));
        else
            await Service.DeleteTreatmentAsync(key);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(write switch { "patch" => 3, "edit" => 2.35, _ => 0 }, left);
    }

    /// <summary>Upstream holds the meal of the hidden bolus as one document, which reads serve nobody.</summary>
    [Theory]
    [InlineData("edit", 0)]
    [InlineData("edit", 15)]
    [InlineData("patch", 0)]
    [InlineData("delete", 0)]
    [InlineData("delete", 15)]
    public async Task A_write_of_carbs_whose_bolus_is_hidden_sends_upstream_the_whole_meal(string write, int minutes)
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id!;
        await UploadAsync(meal);
        await MoveCarbsAsync(minutes);
        await ReloadAsync();
        var carbs = (await ServedAsync()).Single(t => t.Carbs is not null).Id!;
        _documents.Clear();

        await WriteCarbsByAsync(write, MongoObjectId.FromGuid(Guid.Parse(carbs)), At + minutes * 60_000L);

        var sent = _documents.Should().ContainSingle().Subject;
        (sent.LegacyId, sent.Insulin, sent.Carbs).Should().Be((key, 2.35, write == "delete" ? null : 20.0));
    }

    /// <summary>The calculation is stored with the hidden bolus, and is served with the carbs of the same upload.</summary>
    [Theory]
    [MemberData(nameof(CarbWrites))]
    public async Task A_write_of_carbs_beside_a_hidden_wizard_bolus_leaves_its_calculation(string write)
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var wizard = Dose("Bolus Wizard", Relay);
        wizard.BloodGlucoseInput = 180;
        await UploadAsync(wizard);
        await ReloadAsync();
        var carbs = (await ServedAsync()).Single(t => t.Carbs is not null).Id!;
        await ReadsByIdServeWhatListsServeAsync();

        await WriteCarbsByAsync(write, MongoObjectId.FromGuid(Guid.Parse(carbs)));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, write is "edit" or "send again" or "patch" ? 20 : 0);
        await using var db = await _contexts.CreateAsync();
        (await db.Boluses.AsNoTracking().CountAsync(), await db.BolusCalculations.AsNoTracking().CountAsync()).Should().Be((2, 1));
    }

    /// <summary>The carbs and the calculation are served as one wizard entry, which holds no insulin.</summary>
    [Fact]
    public async Task Carbs_and_a_calculation_beside_their_hidden_bolus_are_sent_again_as_served_and_count_once()
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var wizard = Dose("Bolus Wizard", Relay);
        wizard.BloodGlucoseInput = 180;
        await UploadAsync(wizard);
        await ReloadAsync();
        var served = (await ServedAsync()).Single(t => t.Carbs is not null);
        (served.EventType, served.Insulin).Should().Be(("Bolus Wizard", null));
        var sent = Dose("Bolus Wizard", Relay);
        sent.Insulin = null;

        await UploadAsync(Resent(sent, MongoObjectId.FromGuid(Guid.Parse(served.Id!))));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
        await using var db = await _contexts.CreateAsync();
        (await db.Boluses.AsNoTracking().CountAsync(), await db.BolusCalculations.AsNoTracking().CountAsync()).Should().Be((2, 1));
    }

    /// <summary>Upstream holds the upload as one document, whose insulin the calculation alone does not name.</summary>
    [Theory]
    [InlineData("edit", true)]
    [InlineData("edit", false)]
    [InlineData("send again", true)]
    [InlineData("send again", false)]
    [InlineData("patch", true)]
    [InlineData("patch", false)]
    [InlineData("take back", false)]
    [InlineData("send invalid", false)]
    [InlineData("delete", false)]
    public async Task A_write_of_a_calculation_apart_from_its_dose_keeps_the_dose_upstream(string write, bool withCarbs)
    {
        var upload = Dose("Bolus Wizard", Relay);
        upload.Carbs = withCarbs ? 24 : null;
        upload.BloodGlucoseInput = 180;
        var key = upload.Id!;
        await UploadAsync(upload);
        Guid group = Guid.CreateVersion7(), row;
        await using (var db = await _contexts.CreateAsync())
        {
            await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.CorrelationId, group));
            await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.CorrelationId, group));
            db.ChangeTracker.Clear();
            row = await db.BolusCalculations.Select(c => c.Id).SingleAsync();
        }

        await ReloadAsync();
        _documents.Clear();
        _writeBack.Clear();
        var id = MongoObjectId.FromGuid(row);
        var sent = Dose("Bolus Wizard", Relay);
        (sent.Id, sent.Insulin, sent.Carbs, sent.BloodGlucoseInput) = (id, null, withCarbs ? 24 : null, 190);

        switch (write)
        {
            case "edit": await Service.UpdateTreatmentAsync(id, sent); break;
            case "send again": await UploadAsync(sent); break;
            case "patch": await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { bloodGlucoseInput = 190 })); break;
            case "take back": await Service.UpdateTreatmentAsync(id, Invalid(sent, id)); break;
            case "send invalid": await Service.CreateTreatmentsAsync([Invalid(sent, id)]); break;
            default: await Service.DeleteTreatmentAsync(id); break;
        }

        _documents.Where(d => d.LegacyId == key).Should().OnlyContain(d => d.Insulin == 2.35 && d.Carbs == upload.Carbs);
        if (write is "edit" or "send again" or "patch")
            _documents.Should().Contain(d => d.LegacyId == key && d.EventType == "Bolus Wizard" && d.BloodGlucoseInput == 190);
        await using var after = await _contexts.CreateAsync();
        (await after.Boluses.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task An_edit_of_a_calculation_apart_leaves_it_to_its_source()
    {
        var upload = Dose("Bolus Wizard", Relay);
        var key = upload.Id;
        await UploadAsync(upload);
        Guid group = Guid.CreateVersion7(), row;
        await using (var db = await _contexts.CreateAsync())
        {
            await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.CorrelationId, group));
            await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.CorrelationId, group));
            db.ChangeTracker.Clear();
            row = await db.BolusCalculations.Select(c => c.Id).SingleAsync();
        }

        var sent = Dose("Bolus Wizard", OtherPump);
        (sent.Insulin, sent.BloodGlucoseInput) = (null, 190);
        await Service.UpdateTreatmentAsync(MongoObjectId.FromGuid(row), sent);

        await using var after = await _contexts.CreateAsync();
        var stored = await after.BolusCalculations.AsNoTracking().SingleAsync();
        (stored.DataSource, stored.BloodGlucoseInput, stored.LegacyId).Should().Be((Relay, 190, key));
    }

    /// <param name="carbs">The carbs of the upload, which are then of another group than its bolus.</param>
    /// <param name="pumpReports">Whether reads show a pump's copy of the bolus.</param>
    [Theory]
    [InlineData(24.0, false)]
    [InlineData(24.0, true)]
    [InlineData(null, true)]
    public async Task An_edit_of_a_calculation_apart_keeps_what_reads_show_elsewhere_of_its_upload_upstream(double? carbs, bool pumpReports)
    {
        if (pumpReports)
            await UploadAsync(Dose("Correction Bolus", Pump));
        var upload = Dose("Bolus Wizard", Relay);
        upload.Carbs = carbs;
        var key = upload.Id!;
        await UploadAsync(upload);
        Guid bolusGroup = Guid.CreateVersion7(), carbsGroup = Guid.CreateVersion7(), row;
        await using (var db = await _contexts.CreateAsync())
        {
            await db.Boluses.Where(b => b.LegacyId == key).ExecuteUpdateAsync(s => s.SetProperty(b => b.CorrelationId, bolusGroup));
            await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.CorrelationId, carbsGroup));
            db.ChangeTracker.Clear();
            row = await db.BolusCalculations.Select(c => c.Id).SingleAsync();
            (await db.Boluses.AsNoTracking().AnyAsync(b => b.LegacyId == key && b.IsDuplicate)).Should().Be(pumpReports);
        }

        await ReloadAsync();
        _documents.Clear();
        var sent = Dose("Bolus Wizard", Relay);
        (sent.Insulin, sent.Carbs, sent.BloodGlucoseInput) = (null, carbs, 190);

        await Service.UpdateTreatmentAsync(MongoObjectId.FromGuid(row), sent);

        var document = _documents.Should().ContainSingle(d => d.LegacyId == key).Subject;
        (document.Insulin, document.Carbs, document.BloodGlucoseInput).Should().Be((2.35, carbs, 190));
    }

    /// <summary>
    /// A meal entered in Nocturne has no legacy id, and its first edit stores it under the id of its row. That id is still
    /// the one lists give, so the second write is told from an upload too.
    /// </summary>
    [Theory]
    [InlineData("edit")]
    [InlineData("send again")]
    [InlineData("split")]
    [InlineData("delete")]
    public async Task A_second_write_of_a_native_bolus_leaves_its_hidden_carbs(string write)
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        await UploadAsync(Meal(OtherPump));
        await using (var db = await _contexts.CreateAsync())
        {
            await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.LegacyId, (string?)null));
            await db.CarbIntakes.Where(c => c.IsDuplicate).ExecuteUpdateAsync(s => s.SetProperty(c => c.LegacyId, (string?)null));
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        var id = MongoObjectId.FromGuid(Guid.Parse((await ServedAsync()).Single(t => t.Insulin is not null).Id!));
        for (var time = 0; time < 2; time++)
        {
            var sent = Resent(Dose("Correction Bolus", OtherPump), id);
            sent.Insulin = 3 + time;
            if (write == "send again")
                await UploadAsync(sent);
            else
                await Service.UpdateTreatmentAsync(id, sent);
            await HoldsWhatReadsServeAsync();
            HoldsOnce(3 + time, 24);
        }

        if (write == "delete")
        {
            await Service.DeleteTreatmentAsync(id);
            await HoldsWhatReadsServeAsync();
            HoldsOnce(0, 24);
        }
        else if (write == "split")
        {
            var meal = Resent(Meal(OtherPump), id, 10);
            meal.PreBolus = 15;
            await Service.UpdateV1TreatmentAsync(id, meal);
            (await ServedAsync()).Sum(t => t.Carbs ?? 0).Should().Be(34);
        }
    }

    /// <summary>
    /// A client that read the meal before the other source reported its carbs sends it whole. The carbs are those stored
    /// with it, whatever id they have.
    /// </summary>
    [Theory]
    [InlineData("edit", "meal")]
    [InlineData("send again", "meal")]
    [InlineData("edit", null)]
    [InlineData("send again", null)]
    [InlineData("edit", "carbs-of-their-own")]
    [InlineData("send again", "carbs-of-their-own")]
    public async Task A_meal_sent_whole_with_its_hidden_carbs_counts_them_once(string write, string? carbsKey)
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        await UploadAsync(Meal(OtherPump));
        if (carbsKey != "meal")
        {
            await using var db = await _contexts.CreateAsync();
            await db.CarbIntakes.Where(c => c.IsDuplicate).ExecuteUpdateAsync(s => s.SetProperty(c => c.LegacyId, carbsKey));
            if (carbsKey is null)
                await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.LegacyId, (string?)null));
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        var id = MongoObjectId.FromGuid(Guid.Parse((await ServedAsync()).Single(t => t.Insulin is not null).Id!));
        for (var time = 0; time < 2; time++)
        {
            var sent = Resent(Meal(OtherPump), id);
            sent.Insulin = 3;
            if (write == "edit")
                await Service.UpdateTreatmentAsync(id, sent);
            else
                await UploadAsync(sent);

            await HoldsWhatReadsServeAsync();
            HoldsOnce(3, 24);
        }
    }

    [Fact]
    public async Task A_meal_sent_again_with_its_sync_id_beside_other_carbs_is_stored()
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        var meal = Meal(OtherPump);
        meal.SyncIdentifier = "sync-of-the-meal";
        await UploadAsync(meal);
        await AddCarbsAsync(10, OtherPump);
        await ReloadAsync();
        var id = MongoObjectId.FromGuid(Guid.Parse((await ServedAsync()).Single(t => t.Insulin is not null).Id!));
        var sent = Resent(Meal(OtherPump), id, 12);
        sent.SyncIdentifier = "sync-of-the-meal";

        await UploadAsync(sent);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 36);
        await using var db = await _contexts.CreateAsync();
        (await db.CarbIntakes.AsNoTracking().CountAsync(c => c.SyncIdentifier == "sync-of-the-meal")).Should().Be(1, "one row holds a sync id");
    }

    /// <summary>
    /// The app takes its whole upload back. Its carbs are hidden behind those of the pump, which reports them still, so
    /// it is not the only source of the meal.
    /// </summary>
    [Theory]
    [InlineData("socket", true)]
    [InlineData("socket", false)]
    [InlineData("edit", true)]
    [InlineData("edit", false)]
    [InlineData("send invalid", true)]
    [InlineData("send invalid", false)]
    public async Task A_meal_taken_back_whose_carbs_are_hidden_leaves_those_of_the_other_source(string write, bool byUpload)
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id!;
        await UploadAsync(meal);
        await ReloadAsync();
        var id = byUpload ? key : MongoObjectId.FromGuid(Guid.Parse((await ServedAsync()).Single(t => t.Insulin is not null).Id!));

        if (write == "socket")
        {
            var socket = new TreatmentSocketCollection(
                Service, new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
                NullLogger<TreatmentSocketCollection>.Instance);
            await (await socket.FindAsync(id, default))!.RemoveAsync(default);
        }
        else if (write == "edit")
            await Service.UpdateTreatmentAsync(id, Invalid(Meal(OtherPump), id));
        else
            await Service.CreateTreatmentsAsync([Invalid(Meal(OtherPump), id)]);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(0, 24);
        await using var db = await _contexts.CreateAsync();
        (await db.CarbIntakes.AsNoTracking().CountAsync()).Should().Be(1, "the app's own carbs go with its bolus");
    }

    /// <summary>
    /// The v1 PUT of a meal with a <c>preBolus</c> writes through a create, which resolves the id again when it has the
    /// shape of a row's, as the id of an upload from another Nocturne has.
    /// </summary>
    [Fact]
    public async Task A_split_meal_by_the_id_of_its_upload_leaves_the_carbs_of_the_other_source()
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id = MongoObjectId.FromGuid(Guid.CreateVersion7());
        await UploadAsync(meal);
        await ReloadAsync();
        var sent = Resent(Meal(OtherPump), key, 10);
        sent.PreBolus = 15;

        await Service.UpdateV1TreatmentAsync(key, sent);

        (await ServedAsync()).Sum(t => t.Carbs ?? 0).Should().Be(34);
    }

    /// <summary>A socket update sets the fields it names in the document it read, which has no carbs.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 15)]
    [InlineData(false, 0)]
    public async Task A_socket_update_of_a_bolus_leaves_its_hidden_carbs(bool byUpload, int minutes)
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id!;
        await UploadAsync(meal);
        await MoveCarbsAsync(minutes);
        await ReloadAsync();
        var id = byUpload ? key : MongoObjectId.FromGuid(Guid.Parse((await ServedAsync()).Single(t => t.Insulin is not null).Id!));
        var socket = new TreatmentSocketCollection(
            Service, new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            NullLogger<TreatmentSocketCollection>.Instance);

        (await (await socket.FindAsync(id, default))!.ChangeAsync(new JsonObject { ["insulin"] = 3 }, [], default)).Should().BeTrue();

        await HoldsWhatReadsServeAsync();
        HoldsOnce(3, 24);
    }

    /// <summary>The carbs are served with a bolus entered beside the hidden one, whose legacy id they have.</summary>
    [Theory]
    [InlineData("delete", 2.35, 0, false)]
    [InlineData("delete", 2.35, 0, true)]
    [InlineData("edit", 4.35, 0, false)]
    [InlineData("v1 edit", 4.35, 0, false)]
    [InlineData("upload", 4.35, 24, false)]
    [InlineData("patch", 4.35, 24, false)]
    public async Task A_write_of_a_meal_with_the_carbs_of_a_hidden_bolus_leaves_that_dose(
        string write, double insulin, double carbs, bool wizard)
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Dose(wizard ? "Bolus Wizard" : "Meal Bolus", OtherPump);
        meal.BloodGlucoseInput = wizard ? 180 : null;
        var key = meal.Id!;
        await UploadAsync(meal);
        var beside = Guid.CreateVersion7();
        await using (var db = await _contexts.CreateAsync())
        {
            var hidden = await db.Boluses.AsNoTracking().SingleAsync(b => b.IsDuplicate);
            db.Boluses.Add(new BolusEntity
            {
                Id = beside,
                TenantId = TenantId,
                CorrelationId = hidden.CorrelationId,
                Insulin = 1,
                Timestamp = hidden.Timestamp,
                LegacyId = "bolus-beside",
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        HoldsOnce(3.35, 24);
        var id = MongoObjectId.FromGuid(beside);
        var sent = Resent(Dose("Correction Bolus", OtherPump), id);
        sent.Insulin = 2;
        _documents.Clear();

        if (write == "delete")
            await Service.DeleteTreatmentAsync(id);
        else if (write == "edit")
            await Service.UpdateTreatmentAsync(id, sent);
        else if (write == "v1 edit")
            await Service.UpdateV1TreatmentAsync(id, sent);
        else if (write == "upload")
            await Service.ReplaceV1TreatmentAsync(id, sent);
        else
            await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { insulin = 2 }));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(insulin, carbs);
        if (write == "delete")
            _documents.Should().ContainSingle(d => d.LegacyId == key).Which.Carbs.Should().BeNull("upstream holds the hidden meal as one document");
    }

    /// <summary>The calculation of the hidden bolus is served with the one beside it, and has the legacy id of the hidden one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delete_of_a_bolus_beside_a_hidden_wizard_leaves_the_dose_of_the_wizard(bool withCarbs)
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var wizard = Dose("Bolus Wizard", OtherPump);
        wizard.Carbs = null;
        wizard.BloodGlucoseInput = 180;
        await UploadAsync(wizard);
        var beside = Guid.CreateVersion7();
        await using (var db = await _contexts.CreateAsync())
        {
            var hidden = await db.Boluses.AsNoTracking().SingleAsync(b => b.IsDuplicate);
            db.Boluses.Add(new BolusEntity
            {
                Id = beside,
                TenantId = TenantId,
                CorrelationId = hidden.CorrelationId,
                Insulin = 1,
                Timestamp = hidden.Timestamp,
                LegacyId = "bolus-beside",
            });
            if (withCarbs)
                db.CarbIntakes.Add(new CarbIntakeEntity
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = TenantId,
                    CorrelationId = hidden.CorrelationId,
                    Carbs = 10,
                    Timestamp = hidden.Timestamp,
                    LegacyId = "carbs-beside",
                });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        HoldsOnce(3.35, withCarbs ? 10 : 0);

        await Service.DeleteTreatmentAsync(MongoObjectId.FromGuid(beside));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 0);
    }

    /// <summary>A food log that is held is served to no client, so a write of the meal is not meant for it.</summary>
    [Fact]
    public async Task A_meal_sent_whole_with_its_hidden_carbs_leaves_a_held_food_log()
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        await UploadAsync(Meal(OtherPump));
        var log = await AddCarbsAsync(10, OtherPump);
        await using (var db = await _contexts.CreateAsync())
        {
            await db.CarbIntakes.Where(c => c.Id == log).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.LegacyId, (string?)null).SetProperty(c => c.SyncIdentifier, FoodLogCarbs.Held(log)));
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        var id = MongoObjectId.FromGuid(Guid.Parse((await ServedAsync()).Single(t => t.Insulin is not null).Id!));

        await Service.UpdateTreatmentAsync(id, Resent(Meal(OtherPump), id));

        await using var after = await _contexts.CreateAsync();
        (await after.CarbIntakes.AsNoTracking().SingleAsync(c => c.Id == log)).Carbs.Should().Be(10);
        (await ServedAsync()).Sum(t => t.Carbs ?? 0).Should().Be(24);
    }

    /// <summary>Other carbs are served with the bolus whose own are hidden, and a write of it reaches only those.</summary>
    [Theory]
    [InlineData("edit", "entered-beside", 24)]
    [InlineData("patch", "entered-beside", 34)]
    [InlineData("delete", "entered-beside", 24)]
    [InlineData("edit", null, 24)]
    [InlineData("patch", null, 34)]
    [InlineData("delete", null, 24)]
    public async Task A_write_of_a_bolus_served_with_other_carbs_leaves_its_hidden_ones(string write, string? besideKey, double left)
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        await UploadAsync(Meal(OtherPump));
        var beside = await AddCarbsAsync(10, OtherPump);
        await using (var db = await _contexts.CreateAsync())
        {
            await db.CarbIntakes.Where(c => c.Id == beside).ExecuteUpdateAsync(s => s
                .SetProperty(c => c.LegacyId, besideKey).SetProperty(c => c.WriterGrantId, Credential));
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        HoldsOnce(2.35, 34);
        var id = MongoObjectId.FromGuid(Guid.Parse((await ServedAsync()).Single(t => t.Insulin is not null).Id!));
        var sent = Resent(Dose("Correction Bolus", OtherPump), id);
        sent.Insulin = 3;

        if (write == "edit")
            await Service.UpdateTreatmentAsync(id, sent);
        else if (write == "patch")
            await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { insulin = 3 }));
        else
            await Service.DeleteTreatmentAsync(id);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(write == "delete" ? 0 : 3, left);
    }

    /// <summary>A client that read the calculation before its dose was stored holds its id, which names the carbs it is served with.</summary>
    [Theory]
    [MemberData(nameof(CarbWrites))]
    public async Task A_write_by_the_id_of_a_calculation_whose_bolus_is_hidden_leaves_the_insulin(string write)
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var wizard = Dose("Bolus Wizard", OtherPump);
        wizard.BloodGlucoseInput = 180;
        await UploadAsync(wizard);
        await ReloadAsync();
        Guid calculation;
        await using (var db = await _contexts.CreateAsync())
            calculation = (await db.BolusCalculations.AsNoTracking().SingleAsync()).Id;

        await WriteCarbsByAsync(write, MongoObjectId.FromGuid(calculation));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, write is "edit" or "send again" or "patch" ? 20 : 0);
    }

    /// <summary>The insulin is a dose of its own, as for carbs whose bolus is shown apart from them.</summary>
    [Fact]
    public async Task Insulin_added_to_carbs_whose_bolus_is_hidden_is_a_dose_beside_it()
    {
        var (_, carbs) = await StoreMealBesideItsHiddenBolusAsync(0, Pump);
        var id = MongoObjectId.FromGuid(Guid.Parse(carbs));
        var sent = Resent(Meal(Relay), id, 20);
        sent.Insulin = 3;

        await Service.UpdateTreatmentAsync(id, sent);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(5.35, 20);
    }

    /// <summary>
    /// Stores one bolus from two sources and carbs of the relay's, <paramref name="minutes"/> after it, and answers the
    /// ids lists serve the two treatments by.
    /// </summary>
    private async Task<(string Bolus, string Carbs)> StoreMealBesideItsHiddenBolusAsync(int minutes, string first)
    {
        foreach (var source in new[] { first, first == Pump ? Relay : Pump })
            await UploadAsync(source == Pump ? Dose("Correction Bolus", Pump) : Meal(Relay));
        await MoveCarbsAsync(minutes);
        await ReloadAsync();
        var served = await ServedAsync();
        served.Select(t => (t.Insulin, t.Carbs)).Should().BeEquivalentTo(new (double?, double?)[] { (2.35, null), (null, 24) });
        return (served.Single(t => t.Insulin is not null).Id!, served.Single(t => t.Carbs is not null).Id!);
    }

    private async Task MoveCarbsAsync(int minutes)
    {
        await using var db = await _contexts.CreateAsync();
        var at = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime.AddMinutes(minutes);
        await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.Timestamp, at));
        db.ChangeTracker.Clear();
    }

    private async Task ReadsByIdServeWhatListsServeAsync()
    {
        foreach (var served in await ServedAsync())
        {
            foreach (var id in new[] { served.Id!, MongoObjectId.FromGuid(Guid.Parse(served.Id!)) })
            {
                var read = await Service.GetTreatmentByIdAsync(id);
                (read is null ? null : Wire(read)).Should().Be(Wire(served));
            }
        }
    }

    /// <summary>Clients hold the carbs under the id of the copy that was stored first.</summary>
    [Fact]
    public async Task Carbs_served_under_the_id_of_a_copy_leave_history_when_a_bolus_joins_them()
    {
        await UploadAsync(Dose("Carb Correction", Relay));
        await UploadAsync(Dose("Carb Correction", Pump));
        var before = await ServedAsync();
        var since = Now();
        await using (var db = await _contexts.CreateAsync())
        {
            var shown = await db.CarbIntakes.AsNoTracking().SingleAsync(c => !c.IsDuplicate);
            db.Boluses.Add(new BolusEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = TenantId,
                CorrelationId = shown.CorrelationId,
                Insulin = 1,
                Timestamp = shown.Timestamp,
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        await HistoryLeavesWhatReadsServeAsync(before, since);
    }

    [Fact]
    public async Task Carbs_deleted_with_a_dose_of_their_own_are_taken_out_of_the_meal_upstream()
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        await AddCarbsAsync(24, OtherPump);
        await ReloadAsync();
        var sent = Resent(Dose("Carb Correction", OtherPump), "entered-beside", 40);
        sent.Insulin = 1;
        await Service.UpdateTreatmentAsync("entered-beside", sent);
        Forget();

        await Service.DeleteTreatmentAsync("entered-beside");

        await HoldsWhatReadsServeAsync(bolus);
        _writeBack.Should().Contain(("update", bolus));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("send again")]
    [InlineData("send other notes")]
    [InlineData("edit")]
    [InlineData("patch")]
    public async Task The_event_of_a_temp_basal_has_its_notes(string write)
    {
        var temp = Dose("Temp Basal", Pump);
        var key = temp.Id!;
        temp.Notes = "first text";
        await UploadAsync(temp);
        await HoldsWhatReadsServeAsync();
        var again = Dose("Temp Basal", Pump);
        again.Notes = "second text";
        again.Duration = write == "send other notes" ? 30 : 45;

        switch (write)
        {
            case "send again" or "send other notes":
                await UploadAsync(Resent(again, key));
                break;
            case "edit":
                await Service.UpdateTreatmentAsync(key, Resent(again, key));
                break;
            case "patch":
                await Service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { duration = 45 }));
                break;
        }

        await HoldsWhatReadsServeAsync();
        var served = (await ServedAsync()).Should().ContainSingle().Subject;
        served.Notes.Should().Be(write is "create" or "patch" ? "first text" : "second text");
        Wire((await Service.GetTreatmentByIdAsync(served.Id!))!).Should().Be(Wire(served));
    }

    /// <summary>Reads show the dose of the other source since, under its own id or the one it always had.</summary>
    [Theory]
    [InlineData(Pump, OtherPump, "upload")]
    [InlineData(Relay, Pump, "upload")]
    [InlineData(Pump, Relay, "upload")]
    [InlineData(Pump, OtherPump, "edit")]
    [InlineData(Pump, OtherPump, "source")]
    [InlineData(Relay, Pump, "source")]
    public async Task A_copy_that_a_deleted_dose_hid_is_announced(string first, string second, string by)
    {
        foreach (var eventType in new[] { "Correction Bolus", "Carb Correction", "Temp Basal" })
        {
            foreach (var taken in new[] { first, second })
            {
                // Each round has a dose of its own: one Tidepool gives again at the same time stays deleted.
                var at = At + (eventType.Length * 2 + (taken == first ? 0 : 1)) * 3_600_000L;
                var doses = new[] { Dose(eventType, first, at), Detailed(Dose(eventType, second, at)) };
                var key = doses.Single(d => d.DataSource == taken).Id!;
                foreach (var dose in doses)
                    await UploadAsync(dose);
                await HoldsWhatReadsServeAsync();
                Forget();

                if (by == "source")
                    await Service.DeleteFromSourceAsync(taken, new HashSet<string> { key });
                else if (by == "edit")
                    await Service.UpdateTreatmentAsync(key, Invalid(Dose(eventType, taken, at), key));
                else
                    await Service.CreateTreatmentsAsync([Invalid(Dose(eventType, taken, at), key)]);

                _sent.Select(s => s.Id).Should().OnlyHaveUniqueItems();
                await HoldsWhatReadsServeAsync();
                await HoldsShownRecordsAsync();
                (await ServedAsync()).Should().ContainSingle(t => t.Mills == at);

                foreach (var left in await ServedAsync())
                    await Service.DeleteTreatmentAsync(left.Id!);
                await HoldsWhatReadsServeAsync();
                _v1.Should().BeEmpty();
            }
        }
    }

    /// <summary>Reads show the pump's record under the id of the relay's, which the relay's app sends again.</summary>
    [Theory]
    [InlineData("Correction Bolus", "create")]
    [InlineData("Correction Bolus", "replace")]
    [InlineData("Carb Correction", "create")]
    [InlineData("Carb Correction", "replace")]
    [InlineData("Temp Basal", "create")]
    [InlineData("Temp Basal", "replace")]
    public async Task A_dose_sent_again_under_the_id_reads_show_a_copy_by_leaves_the_copy_on_clients(string eventType, string write)
    {
        var id = await UploadAsync(Dose(eventType, Relay));
        await UploadAsync(Dose(eventType, Pump));
        var before = (await ServedAsync()).Should().ContainSingle().Subject;
        Forget();

        var again = Dose(eventType, Relay);
        again.Id = MongoObjectId.Coerce(id);
        (again.Insulin, again.Carbs, again.Absolute) = (again.Insulin * 2, again.Carbs * 2, again.Absolute * 2);
        if (write == "create")
            await Service.CreateTreatmentsAsync([again]);
        else
            (await Service.ReplaceTreatmentAsync(id, again))!.Id.Should().Be(id);

        var after = (await ServedAsync()).Should().ContainSingle().Subject;
        (after.Id, after.Insulin, after.Carbs, after.Absolute).Should().Be((before.Id, before.Insulin, before.Carbs, before.Absolute));
        var own = (await Service.GetUploadedTreatmentAsync(id))!;
        (own.Id, own.Insulin, own.Carbs, own.Absolute).Should().Be((id, again.Insulin, again.Carbs, again.Absolute));
        _sent.Select(s => $"{s.Action} {s.Id}").Distinct().Should().BeSubsetOf([$"update {id}"]);
        await HoldsWhatReadsServeAsync(id);
    }

    [Theory]
    [InlineData("Correction Bolus", "create")]
    [InlineData("Correction Bolus", "update")]
    [InlineData("Correction Bolus", "take back")]
    [InlineData("Carb Correction", "create")]
    [InlineData("Carb Correction", "update")]
    [InlineData("Carb Correction", "take back")]
    [InlineData("Temp Basal", "create")]
    [InlineData("Temp Basal", "update")]
    [InlineData("Temp Basal", "take back")]
    public async Task A_dose_taken_back_under_the_id_reads_show_a_copy_by_leaves_the_copy_on_clients(string eventType, string write)
    {
        var id = await UploadAsync(Dose(eventType, Relay));
        var left = await UploadAsync(Dose(eventType, Pump));
        Forget();

        if (write == "take back")
            (await Service.TakeBackTreatmentAsync(id)).Should().BeTrue();
        else if (write == "update")
            await Service.UpdateTreatmentAsync(id, Invalid(Dose(eventType, Relay), id));
        else
            await Service.CreateTreatmentsAsync([Invalid(Dose(eventType, Relay), MongoObjectId.Coerce(id)!)]);

        _sent.Should().BeEquivalentTo([("delete", id), ("create", left)]);
        _writeBack.Should().Equal(("delete", id));
        await HoldsWhatReadsServeAsync(left);
        await HoldsShownRecordsAsync();
    }

    [Fact]
    public async Task A_hidden_copy_taken_back_sends_nothing()
    {
        var shown = await UploadAsync(Dose("Correction Bolus", Pump));
        var copy = Dose("Correction Bolus", OtherPump);
        var key = copy.Id!;
        await UploadAsync(copy);
        Forget();

        await Service.DeleteFromSourceAsync(OtherPump, new HashSet<string> { key });

        _sent.Should().BeEmpty();
        await HoldsWhatReadsServeAsync(shown);
    }

    /// <summary>The meal keeps both its records, and loses only the absorption time the copy lent it.</summary>
    [Fact]
    public async Task A_hidden_copy_taken_back_that_filled_the_carbs_of_a_meal_updates_the_meal()
    {
        var meal = await UploadAsync(Meal(Pump));
        var copy = Detailed(Dose("Carb Correction", OtherPump));
        var key = copy.Id!;
        await UploadAsync(copy);
        (await ServedAsync()).Should().ContainSingle().Which.AbsorptionTime.Should().Be(180);
        Forget();

        await Service.DeleteFromSourceAsync(OtherPump, new HashSet<string> { key });

        _sent.Should().Equal(("update", meal));
        (await ServedAsync()).Should().ContainSingle().Which.AbsorptionTime.Should().BeNull();
        await HoldsWhatReadsServeAsync(meal);
    }

    [Fact]
    public async Task A_dose_taken_back_by_its_sync_identifier_alone_is_deleted_under_the_id_clients_hold()
    {
        var held = await UploadAsync(Unnamed());
        Forget();

        await Service.CreateTreatmentsAsync([Invalid(Unnamed(), id: null)]);

        _sent.Should().Equal(("delete", held));
        _writeBack.Should().Equal(("delete", held));
        await HoldsWhatReadsServeAsync();
        _v1.Should().BeEmpty();

        Treatment Unnamed()
        {
            var dose = Dose("Correction Bolus", Pump);
            dose.Id = null;
            dose.SyncIdentifier = "sync-1";
            return dose;
        }
    }

    /// <summary>The carbs of the meal are a copy of carbs served apart, so the document of its bolus does not change.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hidden_carbs_of_a_meal_taken_back_leave_the_document_of_its_bolus(bool keyedApart)
    {
        await UploadAsync(Dose("Carb Correction", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id!;
        await UploadAsync(meal);
        if (keyedApart)
        {
            await using var db = await _contexts.CreateAsync();
            await db.CarbIntakes.Where(c => c.LegacyId == key).ExecuteUpdateAsync(s => s.SetProperty(c => c.LegacyId, "carbs-of-their-own"));
            key = "carbs-of-their-own";
        }

        await ReloadAsync();

        await Service.CreateTreatmentsAsync([Invalid(Dose("Carb Correction", OtherPump), key)]);

        _sent.Where(s => s.Action == "delete").Should().HaveCount(keyedApart ? 0 : 1);
        await HoldsWhatReadsServeAsync();
        await HoldsShownRecordsAsync();
        _v1.Should().HaveCount(keyedApart ? 2 : 1);
    }

    /// <summary>The bolus of the meal is a hidden copy, so clients hold its carbs under their own id.</summary>
    [Fact]
    public async Task A_meal_taken_back_whose_bolus_was_hidden_deletes_its_carbs_in_history_too()
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var before = await ServedAsync();
        var since = Now();

        await Service.CreateTreatmentsAsync([Invalid(Meal(OtherPump), key)]);

        await HoldsWhatReadsServeAsync(bolus);
        await HistoryLeavesWhatReadsServeAsync(before, since);
    }

    /// <summary>The write that deletes the dose clients hold stores the one reads show in its place.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dose_stored_in_the_write_that_deletes_its_copy_is_created(bool takenBack)
    {
        var first = Dose("Correction Bolus", OtherPump);
        var key = first.Id;
        await UploadAsync(first);
        if (takenBack)
            await UploadAsync(Dose("Correction Bolus", Relay));
        await HoldsWhatReadsServeAsync();
        var replaced = takenBack ? Dose("Correction Bolus", OtherPump) : Dose("Note", OtherPump);
        if (!takenBack)
            (replaced.Insulin, replaced.Carbs, replaced.Notes) = (null, null, "a note");
        replaced.Id = key;
        replaced.IsValid = takenBack ? false : null;

        await Service.CreateTreatmentsAsync([replaced, Dose("Correction Bolus", Pump)]);

        (await ServedAsync()).Sum(t => t.Insulin ?? 0).Should().Be(2.35);
        await HoldsWhatReadsServeAsync();
        await HoldsShownRecordsAsync();
    }

    /// <summary>The group is served under the id of the copy stored first, which reads hide.</summary>
    [Theory]
    [InlineData(Relay)]
    [InlineData(Pump)]
    [InlineData(OtherPump)]
    public async Task A_group_of_three_that_loses_one_leaves_clients_what_reads_serve(string goes)
    {
        var doses = new[] { Relay, Pump, OtherPump }.Select(source => Dose("Correction Bolus", source)).ToList();
        var key = doses.Single(d => d.DataSource == goes).Id!;
        foreach (var dose in doses)
            await UploadAsync(dose);
        var before = await ServedAsync();
        var since = Now();

        await Service.DeleteFromSourceAsync(goes, new HashSet<string> { key });

        (await ServedAsync()).Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
        await HoldsShownRecordsAsync();
        await HistoryLeavesWhatReadsServeAsync(before, since);
    }

    /// <summary>The copy a replaced row leaves leads its group only until the record that replaces the row is linked.</summary>
    [Fact]
    public async Task A_copy_of_a_replaced_row_that_the_new_row_hides_is_not_shown_to_v4_clients()
    {
        var replaced = Dose("Correction Bolus", Pump);
        var key = replaced.Id!;
        await UploadAsync(replaced);
        await UploadAsync(Dose("Correction Bolus", Relay));
        await HoldsShownRecordsAsync();
        var boluses = new BolusRepository(
            _contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<BolusRepository>.Instance,
            new SubscribersPublisher(new SignalRRecordChangeSubscriber(_broadcast)));

        await boluses.BulkUpsertReplacingAsync(
            [new Bolus { LegacyId = "taken-over", Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime, Insulin = 2.35, DataSource = OtherPump }],
            [new ReplacedRecords([key], "test", WithCopies: false, AsWriter: false, Kept: [])],
            WriteOrigin.Live);

        (await ShownRecordsAsync()).Should().ContainSingle();
        await HoldsShownRecordsAsync();
    }

    /// <summary>The split-off carbs take the row of the meal's carbs over, so their own write deletes it.</summary>
    [Fact]
    public async Task Carbs_split_off_their_meal_replace_the_document_of_the_meal()
    {
        var meal = Meal(Pump);
        var key = meal.Id;
        await UploadAsync(meal);
        await ReloadAsync();

        var split = Resent(Meal(Pump), key);
        split.PreBolus = 15;
        await Service.CreateV1TreatmentsAsync([split]);

        (await ServedAsync()).Should().HaveCount(2);
        await HoldsWhatReadsServeAsync();
        await HoldsShownRecordsAsync();
    }

    /// <summary>A wizard that gave no insulin, which is stored as its calculation alone.</summary>
    private const string UndosedWizard = "Bolus Wizard without insulin";

    [Fact]
    public async Task A_bolus_wizard_is_created_as_one_treatment()
    {
        var id = await UploadAsync(Dose("Bolus Wizard", Pump));

        _sent.Should().Equal(("create", id));
        await HoldsWhatReadsServeAsync(id);
    }

    [Theory]
    [InlineData(Pump, OtherPump)]
    [InlineData(Relay, Pump)]
    public async Task A_bolus_wizard_two_sources_report_counts_its_dose_once(string first, string second)
    {
        await UploadAsync(Dose("Bolus Wizard", first));
        await UploadAsync(Dose("Bolus Wizard", second));

        HoldsOnce(insulin: 2.35, carbs: 24);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>A Combo Bolus as AAPS sends one: all of it extended.</summary>
    private const string ExtendedOnly = "Combo Bolus with nothing at once";

    [Theory]
    [InlineData("Combo Bolus")]
    [InlineData(ExtendedOnly)]
    public async Task A_combo_bolus_is_created_changed_and_taken_back_as_one_treatment(string combo)
    {
        var id = await UploadAsync(Combo(combo));
        _sent.Should().Equal(("create", id));
        await HoldsWhatReadsServeAsync(id);
        Forget();

        var longer = Combo(combo);
        longer.Id = id;
        longer.Duration = 90;
        await Service.UpdateTreatmentAsync(id, longer);
        _sent.Should().Equal(("update", id));
        _writeBack.Should().Equal(("update", id));
        await HoldsWhatReadsServeAsync(id);
        Forget();

        await Service.DeleteTreatmentAsync(id);
        _sent.Should().Equal(("delete", id));
        await HoldsWhatReadsServeAsync();
        await HoldsShownRecordsAsync();
    }

    [Theory]
    [InlineData("Combo Bolus")]
    [InlineData(ExtendedOnly)]
    public async Task A_combo_bolus_two_sources_report_is_served_once(string combo)
    {
        await UploadAsync(Combo(combo));
        await UploadAsync(Combo(combo, OtherPump));

        (await ServedAsync()).Should().ContainSingle().Which.SetRelative.Should().Be(0.8);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>Of a dose two apps report, the one its app takes back goes whole, and the other stays whole.</summary>
    [Theory]
    [InlineData("Combo Bolus", true)]
    [InlineData("Combo Bolus", false)]
    [InlineData(ExtendedOnly, true)]
    [InlineData(ExtendedOnly, false)]
    public async Task A_combo_bolus_its_app_takes_back_leaves_the_copy_of_another_app_whole(string combo, bool shownOne)
    {
        var ids = new[] { Combo(combo), Combo(combo, OtherPump) };
        string[] keys = [ids[0].Id!, ids[1].Id!];
        await UploadAsync(ids[0]);
        await UploadAsync(ids[1]);
        var shown = (await ServedAsync()).Should().ContainSingle().Which.LegacyId;
        var taken = shownOne ? shown! : keys.Single(key => key != shown);

        (await Service.GetUploadedTreatmentAsync(taken))!.SetRelative.Should().Be(0.8, "an upload is read with its extended part");
        await Service.TakeBackTreatmentAsync(taken);

        var left = (await ServedAsync()).Should().ContainSingle().Which;
        left.LegacyId.Should().Be(keys.Single(key => key != taken));
        (left.SetRelative, left.Duration).Should().Be((0.8, 60));
        await HoldsWhatReadsServeAsync();

        await Service.TakeBackTreatmentAsync(left.LegacyId!);
        (await ServedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_combo_bolus_taken_back_leaves_the_extended_part_that_alone_another_app_reports()
    {
        await UploadAsync(Combo(ExtendedOnly, OtherPump));
        var whole = Combo("Combo Bolus");
        var key = whole.Id!;
        await UploadAsync(whole);

        await Service.TakeBackTreatmentAsync(key);

        var left = (await ServedAsync()).Should().ContainSingle().Which;
        (left.SetRelative, left.Insulin).Should().Be((0.8, null));
        await HoldsWhatReadsServeAsync();
    }

    private Treatment Combo(string combo, string source = Pump)
    {
        var treatment = Dose("Combo Bolus", source);
        (treatment.Relative, treatment.Duration) = (0.8, 60);
        if (combo == ExtendedOnly)
            treatment.Insulin = treatment.Carbs = null;
        return treatment;
    }

    /// <summary>The records of the new type are stored in place of the old ones, under ids no client holds.</summary>
    [Theory]
    [InlineData("Meal Bolus", "Carb Correction", false)]
    [InlineData("Meal Bolus", "Correction Bolus", false)]
    [InlineData("Correction Bolus", "Meal Bolus", false)]
    [InlineData("Carb Correction", "Meal Bolus", false)]
    [InlineData("Correction Bolus", "Note", false)]
    [InlineData("Correction Bolus", "Note", true)]
    [InlineData("Note", "Carb Correction", true)]
    [InlineData("Temp Basal", "Note", true)]
    [InlineData("Bolus Wizard", "Meal Bolus", false)]
    [InlineData("Bolus Wizard", "Meal Bolus", true)]
    [InlineData("Meal Bolus", "Bolus Wizard", true)]
    [InlineData("Bolus Wizard", UndosedWizard, false)]
    [InlineData("Bolus Wizard", UndosedWizard, true)]
    [InlineData(UndosedWizard, "Bolus Wizard", false)]
    [InlineData(UndosedWizard, "Bolus Wizard", true)]
    [InlineData("Combo Bolus", "Meal Bolus", false)]
    [InlineData("Combo Bolus", "Meal Bolus", true)]
    [InlineData("Meal Bolus", "Combo Bolus", false)]
    [InlineData("Combo Bolus", ExtendedOnly, true)]
    [InlineData(ExtendedOnly, "Combo Bolus", false)]
    [InlineData(ExtendedOnly, "Combo Bolus", true)]
    [InlineData(ExtendedOnly, "Correction Bolus", true)]
    [InlineData("Carb Correction", ExtendedOnly, false)]
    public async Task A_retyped_treatment_leaves_clients_what_reads_serve(string from, string to, bool edit)
    {
        var stored = Typed(from);
        var key = stored.Id!;
        await UploadAsync(stored);
        await HoldsWhatReadsServeAsync();
        Forget();

        var retyped = Typed(to);
        retyped.Id = key;
        if (edit)
            await Service.UpdateTreatmentAsync(key, retyped);
        else
            await Service.CreateTreatmentsAsync([retyped]);

        _sent.Select(s => s.Id).Should().OnlyHaveUniqueItems();
        _writeBack.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
        await HoldsShownRecordsAsync();

        Treatment Typed(string eventType)
        {
            var treatment = eventType is "Combo Bolus" or ExtendedOnly ? Combo(eventType)
                : Dose(eventType == UndosedWizard ? "Bolus Wizard" : eventType, Pump);
            if (eventType == UndosedWizard)
                treatment.Insulin = null;
            treatment.Notes = eventType == "Temp Basal" ? null : "before lunch";
            if (eventType == "Note")
                treatment.Insulin = treatment.Carbs = null;
            return treatment;
        }
    }

    [Fact]
    public async Task A_note_retyped_to_a_dose_that_takes_a_held_one_over_updates_the_document_held()
    {
        var held = await UploadAsync(Dose("Correction Bolus", Relay));
        var note = Dose("Note", Pump);
        (note.Insulin, note.Carbs, note.Notes) = (null, null, "before lunch");
        var key = note.Id!;
        await UploadAsync(note);
        Forget();

        var retyped = Dose("Correction Bolus", Pump);
        retyped.Id = key;
        await Service.UpdateTreatmentAsync(key, retyped);

        _sent.Should().Contain(("update", held)).And.NotContain(s => s.Action == "create");
        HoldsOnce(insulin: 2.35, carbs: 0);
        await HoldsWhatReadsServeAsync();
    }

    [Fact]
    public async Task A_backfill_that_deletes_a_part_sends_nothing()
    {
        var meal = Meal(Pump);
        var key = meal.Id;
        await UploadAsync(meal);
        var v4 = _v4.ToList();
        Forget();

        await Service.CreateTreatmentsAsync([Resent(Dose("Correction Bolus", Pump), key)], WriteOrigin.Backfill);

        (await ServedAsync()).Should().ContainSingle().Which.Carbs.Should().BeNull();
        _sent.Should().BeEmpty();
        _writeBack.Should().BeEmpty();
        _v4.Should().BeEquivalentTo(v4);
    }

    /// <summary>
    /// The backfill tells no client, so the write it overtook between its store and its link is the one to tell of
    /// the dose, whichever of the two reads show.
    /// </summary>
    [Theory]
    [InlineData("Correction Bolus", Pump, OtherPump)]
    [InlineData("Correction Bolus", Relay, Pump)]
    [InlineData("Carb Correction", Pump, OtherPump)]
    [InlineData("Temp Basal", Pump, OtherPump)]
    [InlineData("Temp Basal", Relay, Pump)]
    [InlineData("Meal Bolus", Pump, OtherPump)]
    [InlineData("Meal Bolus", Relay, Pump)]
    public async Task A_dose_a_backfill_stores_before_the_live_write_links_it_is_created_once(
        string eventType, string backfilled, string live)
    {
        var writer = Writer(new Between(WriteStep.BeforeTheLink, async () =>
        {
            await Service.CreateTreatmentsAsync([Dose(eventType, backfilled)], WriteOrigin.Backfill);
            _sent.Should().BeEmpty();
            _v4.Should().BeEmpty();
        }));

        await writer.CreateTreatmentsAsync([Dose(eventType, live)]);

        _sent.Should().ContainSingle().Which.Action.Should().Be("create");
        await HoldsWhatReadsServeAsync();
        await HoldsShownRecordsAsync();
    }

    /// <summary>A client may have read what a backfill stored before the write began.</summary>
    [Fact]
    public async Task A_dose_backfilled_before_the_live_write_is_not_created_again()
    {
        await Service.CreateTreatmentsAsync([Dose("Correction Bolus", Pump)], WriteOrigin.Backfill);
        await ReloadAsync();

        await UploadAsync(Dose("Correction Bolus", OtherPump));

        _sent.Should().BeEmpty();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>Two live writes stored the dose before the backfill linked it; the first to link tells of it.</summary>
    [Fact]
    public async Task A_dose_two_live_writes_join_after_a_backfill_is_created_once()
    {
        var second = Writer(new Between(WriteStep.BeforeTheLink, () =>
            Service.CreateTreatmentsAsync([Dose("Correction Bolus", Pump)], WriteOrigin.Backfill)));
        var first = Writer(new Between(WriteStep.BeforeTheLink, () =>
            second.CreateTreatmentsAsync([Dose("Correction Bolus", OtherPump)])));

        await first.CreateTreatmentsAsync([Dose("Correction Bolus", ThirdPump)]);

        _sent.Should().ContainSingle(s => s.Action == "create");
        _v1.Should().ContainSingle();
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
        _writeBack.Should().Equal(("update", own));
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
        (await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { duration = 45 })))!.Id.Should().Be(relayed);
        (await Service.UpdateTreatmentAsync(id, Lasting(Dose("Temp Basal", Pump), id, minutes: 60)))!.Id.Should().Be(relayed);

        _sent.Should().Equal(("update", relayed), ("update", relayed));
        _writeBack.Should().Equal([("update", own), ("update", own)], "upstream finds the document of the row the edit wrote");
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
        (await ServedAsync()).Should().BeEmpty();
    }

    /// <summary>Under the id of the group, a client that sends it back would write its dose over the one shown.</summary>
    [Fact]
    public async Task A_hidden_temp_basal_is_read_and_edited_under_its_own_id()
    {
        var shown = await UploadAsync(Dose("Temp Basal", Pump));
        var hidden = await UploadAsync(Dose("Temp Basal", OtherPump));

        (await Service.GetTreatmentByIdAsync(hidden))!.Id.Should().Be(hidden);
        await Service.PatchTreatmentAsync(hidden, JsonSerializer.SerializeToElement(new { duration = 45 }));

        (await Service.GetTreatmentByIdAsync(hidden))!.Duration.Should().Be(45);
        (await Service.GetTreatmentByIdAsync(shown))!.Duration.Should().NotBe(45);
        await HoldsWhatReadsServeAsync(shown);
    }

    /// <summary>The relay's record gives the group its id and is hidden, so a read by its id answers the pump's.</summary>
    [Fact]
    public async Task A_hidden_temp_basal_two_edits_overlap_on_goes_upstream_as_the_later_one_left_it()
    {
        var relayed = await UploadAsync(Dose("Temp Basal", Relay));
        await UploadAsync(Dose("Temp Basal", Pump));
        var writer = Writer(new Between(
            WriteStep.BeforeTheSend, () => UploadAsync(Lasting(Dose("Temp Basal", Relay), relayed, minutes: 5))));

        await writer.CreateTreatmentsAsync([Lasting(Dose("Temp Basal", Relay), relayed, minutes: 60)]);

        _documents[^1].LegacyId.Should().Be(relayed);
        _documents[^1].Duration.Should().Be(5);
    }

    /// <summary>The uploader of the hidden record, which took no group over, holds it under that record's id.</summary>
    [Fact]
    public async Task A_deleted_temp_basal_names_the_id_of_its_hidden_copy()
    {
        var shown = await UploadAsync(Dose("Temp Basal", Pump));
        var hidden = await UploadAsync(Dose("Temp Basal", OtherPump));
        Forget();

        await Service.DeleteTreatmentAsync(shown);

        _sent.Should().Equal(("delete", shown), ("delete", hidden));
    }

    /// <summary>The other source still reports the dose. The row taken back may be the one that gave it its id.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_temp_basal_one_source_takes_back_stays_on_clients_once(bool pumps, bool upload)
    {
        var relayed = await UploadAsync(Dose("Temp Basal", Relay));
        var own = await UploadAsync(Dose("Temp Basal", Pump));
        var (takenBack, left) = pumps ? (own, relayed) : (relayed, own);
        var invalid = Lasting(Dose("Temp Basal", Pump), takenBack, minutes: 30);
        invalid.IsValid = false;
        Forget();

        if (upload)
            await Service.CreateTreatmentsAsync([invalid]);
        else
            await Service.UpdateTreatmentAsync(takenBack, invalid);

        _sent.Where(sent => sent.Action == "delete").Should().Equal(("delete", takenBack));
        await HoldsWhatReadsServeAsync(left);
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

    /// <param name="keyed">Whether the rows of the meal hold its id, as those of an upload do and those entered in Nocturne do not.</param>
    /// <param name="changed">Whether it is sent again with a change of its carbs.</param>
    /// <param name="mealFirst">Whether it comes before the carbs of the better source.</param>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public async Task A_meal_sent_again_in_the_batch_whose_carbs_take_its_own_over_loses_them(bool keyed, bool changed, bool mealFirst)
    {
        await UploadAsync(Meal(Relay));
        if (!keyed)
        {
            await using var db = await _contexts.CreateAsync();
            await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.LegacyId, (string?)null));
            await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.LegacyId, (string?)null));
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        var again = Resent(Meal(Relay), MongoObjectId.FromGuid(Guid.Parse((await ServedAsync()).Single().Id!)));
        if (changed)
            again.AbsorptionTime = 180;
        var better = Dose("Carb Correction", Pump);

        await Service.CreateTreatmentsAsync(mealFirst ? [again, better] : [better, again]);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    private Treatment DoseAs(string eventType, string source)
    {
        var sent = Meal(source);
        (sent.EventType, sent.Notes) = (eventType, "before");
        if (eventType == "BG Check")
            (sent.Glucose, sent.GlucoseType, sent.Units) = (120, "Finger", "mg/dl");
        if (eventType == "Temp Basal")
            (sent.Absolute, sent.Duration) = (1.2, 30);
        return sent;
    }

    /// <summary>Writes a change of <paramref name="fields"/> as a v3 PATCH or as a <c>dbUpdate</c> of the classic socket.</summary>
    private async Task ChangeAsync(bool socket, string id, object fields)
    {
        if (!socket)
        {
            (await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(fields))).Should().NotBeNull();
            return;
        }

        var collection = new TreatmentSocketCollection(
            Service, new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            NullLogger<TreatmentSocketCollection>.Instance);
        var found = await collection.FindAsync(id, CancellationToken.None);
        (await found!.ChangeAsync(JsonSerializer.SerializeToNode(fields)!.AsObject(), [], CancellationToken.None)).Should().BeTrue();
    }

    /// <summary>A dose sent as a fingerstick or a site change is served as two treatments, and a change by the id of either writes both.</summary>
    [Theory]
    [InlineData("BG Check", true, false)]
    [InlineData("BG Check", false, false)]
    [InlineData("Site Change", true, false)]
    [InlineData("Site Change", false, false)]
    [InlineData("BG Check", true, true)]
    [InlineData("BG Check", false, true)]
    [InlineData("Site Change", true, true)]
    [InlineData("Site Change", false, true)]
    [InlineData("Temp Basal", true, false)]
    [InlineData("Temp Basal", false, false)]
    [InlineData("Temp Basal", true, true)]
    [InlineData("Temp Basal", false, true)]
    public async Task A_change_of_a_dose_sent_as_another_event_reaches_clients_whole(string eventType, bool byTheDose, bool socket)
    {
        await UploadAsync(DoseAs(eventType, OtherPump));
        await ReloadAsync();
        var served = await ServedAsync();
        served.Should().HaveCount(2);

        await ChangeAsync(socket, served.Single(t => t.Insulin is not null == byTheDose).Id!, new { notes = "after", insulin = 3 });

        (await ServedAsync()).Single(t => t.EventType == eventType).Notes.Should().Be("after");
        await HoldsWhatReadsServeAsync();
        HoldsOnce(3, 24);
        var upstream = _documents.Should().ContainSingle().Subject;
        (upstream.EventType, upstream.Insulin, upstream.Carbs, upstream.Glucose).Should().Be((eventType, 3, 24, eventType == "BG Check" ? 120 : null));
    }

    /// <summary>A dose sent as another event is served as two treatments, and upstream holds the one document that was sent.</summary>
    [Theory]
    [InlineData("BG Check")]
    [InlineData("Site Change")]
    [InlineData("Temp Basal")]
    public async Task A_dose_sent_as_another_event_is_created_whole(string eventType)
    {
        await UploadAsync(DoseAs(eventType, OtherPump));

        (await ServedAsync()).Should().HaveCount(2);
        _sent.Select(s => s.Action).Should().Equal("create", "create");
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
        _documents.Should().BeEmpty();
        var upstream = _created.Should().ContainSingle().Subject;
        (upstream.EventType, upstream.Insulin, upstream.Carbs, upstream.Glucose, upstream.Notes)
            .Should().Be((eventType, 2.35, 24, eventType == "BG Check" ? 120 : null, "before"));
    }

    /// <summary>Reads show another source's copy of the temp basal, under whose id clients hold it.</summary>
    [Theory]
    [InlineData(Relay)]
    [InlineData(Pump)]
    public async Task A_change_of_a_dose_whose_temp_basal_has_a_copy_tells_of_the_one_shown(string first)
    {
        await UploadAsync(Dose("Temp Basal", first));
        var sent = DoseAs("Temp Basal", OtherPump);
        await UploadAsync(sent);
        await ReloadAsync();

        await ChangeAsync(socket: false, sent.Id!, new { absolute = 0.7, insulin = 3 });

        await HoldsWhatReadsServeAsync();
        HoldsOnce(3, 24);
    }

    /// <summary>A temp basal that does not read back is told of as its row held it, which is without the dose.</summary>
    [Fact]
    public async Task A_dose_sent_with_a_temp_basal_that_does_not_read_back_is_told_of_once()
    {
        var writer = Writer(new Between(WriteStep.BeforeTheEvent, async () =>
        {
            await using var db = await _contexts.CreateAsync();
            await db.TempBasals.ExecuteDeleteAsync();
        }, typeof(TempBasal)));

        await writer.CreateTreatmentsAsync([DoseAs("Temp Basal", OtherPump)]);

        HoldsOnce(2.35, 24);
    }

    [Theory]
    [InlineData("BG Check")]
    [InlineData("Site Change")]
    [InlineData("Temp Basal")]
    public async Task A_dose_sent_again_as_another_event_is_updated_whole(string eventType)
    {
        var sent = DoseAs(eventType, OtherPump);
        var again = Resent(DoseAs(eventType, OtherPump), sent.Id, carbs: 30);
        await UploadAsync(sent);
        Forget();
        again.Notes = "after";

        await UploadAsync(again);

        _sent.Select(s => s.Action).Should().Equal("update", "update");
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 30);
        var upstream = _documents.Should().ContainSingle().Subject;
        (upstream.EventType, upstream.Insulin, upstream.Carbs, upstream.Notes).Should().Be((eventType, 2.35, 30, "after"));
    }

    /// <summary>Clients hold the dose already, and get only the other event as a new document.</summary>
    [Theory]
    [InlineData("BG Check")]
    [InlineData("Site Change")]
    [InlineData("Temp Basal")]
    public async Task A_stored_dose_sent_again_as_another_event_creates_only_that_event(string eventType)
    {
        var sent = Meal(OtherPump);
        var again = DoseAs(eventType, OtherPump);
        (again.Id, again.Mills) = (sent.Id, sent.Mills);
        await UploadAsync(sent);
        Forget();

        await UploadAsync(again);

        _sent.Select(s => s.Action).Should().BeEquivalentTo("update", "create");
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    /// <summary>Clients hold the bolus, which gains carbs and is then served second.</summary>
    [Fact]
    public async Task A_stored_bolus_sent_again_with_carbs_and_a_temp_basal_is_updated()
    {
        var sent = Dose("Correction Bolus", OtherPump);
        var again = DoseAs("Temp Basal", OtherPump);
        (again.Id, again.Mills) = (sent.Id, sent.Mills);
        await UploadAsync(sent);
        Forget();

        await UploadAsync(again);

        _sent.Select(s => s.Action).Should().BeEquivalentTo("update", "create");
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    /// <summary>Reads show another source's copy of the fingerstick, whose text is not that of the document sent.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dose_sent_as_a_fingerstick_that_reads_hide_goes_upstream_with_its_own_text(bool changed)
    {
        var shown = DoseAs("BG Check", Pump);
        (shown.Insulin, shown.Carbs, shown.Notes) = (null, null, "of the other source");
        await UploadAsync(shown);
        var sent = DoseAs("BG Check", OtherPump);
        await UploadAsync(sent);

        if (changed)
        {
            await ReloadAsync();
            _documents.Clear();
            await ChangeAsync(socket: false, sent.Id!, new { insulin = 3 });
        }

        var upstream = changed ? _documents.Should().ContainSingle().Subject : _created.Last();
        (upstream.EventType, upstream.Insulin, upstream.Carbs, upstream.Notes).Should().Be(("BG Check", changed ? 3 : 2.35, 24, "before"));
    }

    /// <summary>Reads show another source's copy of the dose, which clients hold.</summary>
    [Theory]
    [InlineData("BG Check")]
    [InlineData("Site Change")]
    [InlineData("Temp Basal")]
    public async Task A_dose_sent_as_another_event_that_reads_hide_creates_that_event_alone(string eventType)
    {
        await UploadAsync(Meal(Pump));

        await UploadAsync(DoseAs(eventType, Relay));

        (await ServedAsync()).Should().HaveCount(2);
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    [Theory]
    [InlineData("BG Check", true)]
    [InlineData("BG Check", false)]
    [InlineData("Site Change", true)]
    [InlineData("Site Change", false)]
    [InlineData("Temp Basal", true)]
    [InlineData("Temp Basal", false)]
    public async Task A_batch_with_a_dose_sent_as_another_event_sends_each_treatment_once(string eventType, bool first)
    {
        var plain = Dose("Correction Bolus", Pump, At + 3_600_000);
        var dose = DoseAs(eventType, OtherPump);

        await Service.CreateTreatmentsAsync(first ? [dose, plain] : [plain, dose]);

        (await ServedAsync()).Should().HaveCount(3);
        _sent.Select(s => s.Action).Should().Equal("create", "create", "create");
        await HoldsWhatReadsServeAsync();
        _created.Select(t => t.EventType).Should().BeEquivalentTo(eventType, "Correction Bolus");
    }

    /// <summary>Reads show another source's copy of the dose, and the fingerstick it was sent as is still the app's own.</summary>
    [Theory]
    [InlineData(Relay, true, false)]
    [InlineData(Relay, true, true)]
    [InlineData(Relay, false, false)]
    [InlineData(Relay, false, true)]
    [InlineData(OtherPump, false, false)]
    [InlineData(OtherPump, false, true)]
    public async Task A_change_of_a_fingerstick_whose_dose_is_hidden_leaves_both_doses(string source, bool first, bool socket)
    {
        if (first)
            await UploadAsync(DoseAs("BG Check", source));
        await UploadAsync(Meal(Pump));
        if (!first)
            await UploadAsync(DoseAs("BG Check", source));
        await ReloadAsync();
        var id = (await ServedAsync()).Single(t => t.Glucose is not null).Id!;

        await ChangeAsync(socket, id, new { glucose = 130 });

        (await ServedAsync()).Single(t => t.Id == id).Glucose.Should().Be(130);
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
        await using var db = await _contexts.CreateAsync();
        (await db.Boluses.CountAsync(), await db.CarbIntakes.CountAsync(), await db.BGChecks.CountAsync()).Should().Be((2, 2, 1));
    }

    /// <summary>The carbs are deleted while clients are told of the change, before it goes upstream.</summary>
    [Fact]
    public async Task A_change_of_a_dose_sent_as_a_fingerstick_that_a_delete_overlaps_goes_upstream_as_it_is_left()
    {
        var sent = DoseAs("BG Check", OtherPump);
        var key = sent.Id!;
        await UploadAsync(sent);
        await ReloadAsync();
        await using var db = await _contexts.CreateAsync();
        var carbs = (await db.CarbIntakes.AsNoTracking().SingleAsync()).Id;
        var writer = Writer(new Between(WriteStep.OnceClientsHaveIt, async () =>
        {
            var scope = Scope();
            await new CarbIntakeRepository(
                _contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<CarbIntakeRepository>.Instance, V4Publisher(scope, ByTheRoute()))
                .DeleteAsync(carbs, WriteOrigin.Live);
        }));

        await writer.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { insulin = 3 }));

        var upstream = _documents.Last();
        (upstream.EventType, upstream.Insulin, upstream.Carbs, upstream.Glucose).Should().Be(("BG Check", 3, null, 120));
    }

    /// <summary>Reads show another source's copy of one half, and the other is served alone. A change of the text takes neither.</summary>
    [Theory]
    [InlineData("Carb Correction", false)]
    [InlineData("Carb Correction", true)]
    [InlineData("Correction Bolus", false)]
    [InlineData("Correction Bolus", true)]
    public async Task A_change_of_half_a_dose_sent_as_a_fingerstick_leaves_the_half(string shown, bool socket)
    {
        await UploadAsync(DoseAs("BG Check", Relay));
        await UploadAsync(Dose(shown, Pump));
        await ReloadAsync();
        var half = (await ServedAsync()).Single(t => shown == "Carb Correction" ? t.Insulin is not null : t.Carbs is not null);

        await ChangeAsync(socket, half.Id!, new { notes = "after" });

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
        await using var db = await _contexts.CreateAsync();
        (await db.Boluses.CountAsync() + await db.CarbIntakes.CountAsync(), await db.BGChecks.CountAsync()).Should().Be((3, 1));
    }

    /// <summary>The carbs of the meal hold a key of their own, so the fingerstick does not find them by its key.</summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 40)]
    [InlineData(true, 40)]
    public async Task A_change_of_a_fingerstick_beside_carbs_of_another_key_writes_only_what_it_names(bool socket, int? carbs)
    {
        await UploadAsync(DoseAs("BG Check", Pump));
        await KeyCarbsAsync("carbs-of-their-own");
        await ReloadAsync();
        var id = (await ServedAsync()).Single(t => t.Glucose is not null).Id!;

        await ChangeAsync(socket, id, carbs is { } grams ? new { notes = "after", carbs = grams } : new { notes = "after" });

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, carbs ?? 24);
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

    /// <summary>The dose is stored, then taken back and its delete sent, before the event of the write that stored it.</summary>
    [Theory]
    [InlineData("Correction Bolus", nameof(WriteStep.BeforeTheEvent), false)]
    [InlineData("Correction Bolus", nameof(WriteStep.AfterTheReadBack), false)]
    [InlineData("Correction Bolus", nameof(WriteStep.BeforeTheSend), false)]
    [InlineData("Correction Bolus", nameof(WriteStep.BeforeTheSend), true)]
    [InlineData("Carb Correction", nameof(WriteStep.BeforeTheSend), false)]
    [InlineData("Temp Basal", nameof(WriteStep.BeforeTheSend), false)]
    [InlineData("Meal Bolus", nameof(WriteStep.BeforeTheEvent), false)]
    [InlineData("Meal Bolus", nameof(WriteStep.BeforeTheSend), false)]
    [InlineData("Meal Bolus", nameof(WriteStep.BeforeTheSend), true)]
    public async Task A_dose_deleted_before_the_event_of_an_overlapping_write_is_on_no_client(string eventType, string step, bool resent)
    {
        var dose = Dose(eventType, Pump);
        var key = dose.Id!;
        if (resent)
            await UploadAsync(Resent(Dose(eventType, Pump), key));
        var writer = Writer(new Between(
            Enum.Parse<WriteStep>(step), () => Service.DeleteFromSourceAsync(Pump, new HashSet<string> { key }), LastModelOf(eventType)));
        _writeBack.Clear();

        await writer.CreateTreatmentsAsync([Detailed(dose)]);

        (await ServedAsync()).Should().BeEmpty();
        await HoldsWhatReadsServeAsync();
        _writeBack.Should().BeEmpty("the dose was gone before it was sent upstream");
    }

    /// <summary>Reads show the other source's copy in place of the deleted one, whose late event names the document of the deleted one.</summary>
    [Theory]
    [InlineData(Pump, OtherPump)]
    [InlineData(OtherPump, Pump)]
    [InlineData(Relay, Pump)]
    public async Task An_edit_of_a_dose_deleted_meanwhile_leaves_the_copy_reads_show(string first, string second)
    {
        foreach (var taken in new[] { first, second })
        {
            // As in A_copy_that_a_deleted_dose_hid_is_announced.
            var at = At + (taken == first ? 0 : 3_600_000L);
            var doses = new[] { Dose("Correction Bolus", first, at), Dose("Correction Bolus", second, at) };
            var key = doses.Single(d => d.DataSource == taken).Id!;
            foreach (var dose in doses)
                await UploadAsync(dose);
            var writer = Writer(new Between(
                WriteStep.BeforeTheSend, () => Service.DeleteFromSourceAsync(taken, new HashSet<string> { key })));

            await writer.CreateTreatmentsAsync([Detailed(Resent(Dose("Correction Bolus", taken, at), key))]);

            _v1.Should().ContainSingle();
            await HoldsWhatReadsServeAsync();

            foreach (var left in await ServedAsync())
                await Service.DeleteTreatmentAsync(left.Id!);
        }
    }

    /// <summary>The edit was read before the carbs went, so its event still holds them.</summary>
    [Fact]
    public async Task An_edit_of_a_meal_whose_carbs_are_deleted_meanwhile_leaves_its_bolus()
    {
        var meal = Meal(Pump);
        await UploadAsync(meal);
        await KeyCarbsAsync("carbs-of-their-own");
        var writer = Writer(new Between(
            WriteStep.BeforeTheSend, () => Service.CreateTreatmentsAsync([Invalid(Dose("Carb Correction", Pump), "carbs-of-their-own")])));

        await writer.PatchTreatmentAsync(meal.Id!, JsonSerializer.SerializeToElement(new { insulin = 3 }));

        HoldsOnce(insulin: 3, carbs: 0);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The meal was created after the delete of its bolus began, and its carbs are another source's by then.</summary>
    [Fact]
    public async Task Carbs_sent_in_a_meal_after_the_delete_of_its_bolus_began_stay_on_clients()
    {
        var meal = Meal(DataSources.NightscoutConnector);
        var key = meal.Id!;
        var writer = Writer(new Between(WriteStep.BeforeItIsStored, async () =>
        {
            await UploadAsync(meal);
            await using var db = await _contexts.CreateAsync();
            await db.CarbIntakes.ExecuteUpdateAsync(s => s
                .SetProperty(c => c.LegacyId, "carbs-of-their-own").SetProperty(c => c.DataSource, OtherPump)
                .SetProperty(c => c.WriterGrantId, (Guid?)null));
            db.ChangeTracker.Clear();
        }));

        using (NightscoutPull.Begin())
            await writer.CreateTreatmentsAsync([Invalid(Dose("Correction Bolus", DataSources.NightscoutConnector), key)]);

        HoldsOnce(insulin: 0, carbs: 24);
    }

    /// <summary>The key is taken back and stored again in a new row, so reads serve a dose the late event does not know.</summary>
    [Theory]
    [InlineData("Correction Bolus")]
    [InlineData("Carb Correction")]
    [InlineData("Temp Basal")]
    public async Task A_dose_deleted_and_stored_again_before_a_late_event_stays_on_clients(string eventType)
    {
        var dose = Dose(eventType, Pump);
        var key = dose.Id!;
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            await Service.CreateTreatmentsAsync([Invalid(Dose(eventType, Pump), key)]);
            await UploadAsync(Detailed(Resent(Dose(eventType, Pump), key)));
        }));

        await writer.CreateTreatmentsAsync([dose]);

        (await ServedAsync()).Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The re-upload is stored and has told no legacy client yet when the late create finds its row.</summary>
    [Theory]
    [InlineData(nameof(WriteStep.AfterTheReadBack))]
    [InlineData(nameof(WriteStep.BeforeTheSend))]
    public async Task A_temp_basal_stored_again_is_created_once_when_its_own_event_comes_last(string againHeldAt)
    {
        var temp = Dose("Temp Basal", Pump);
        var key = temp.Id!;
        var readBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? again = null;
        var againWriter = Writer(new Between(Enum.Parse<WriteStep>(againHeldAt), () =>
        {
            readBack.SetResult();
            return lateSent.Task;
        }));
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            await Service.CreateTreatmentsAsync([Invalid(Dose("Temp Basal", Pump), key)]);
            again = againWriter.CreateTreatmentsAsync([Resent(Dose("Temp Basal", Pump), key)]);
            await Task.WhenAny(readBack.Task, again);
        }));

        await writer.CreateTreatmentsAsync([temp]);
        lateSent.SetResult();
        await again!;

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The delete is stored and its event is held while the temp basal is uploaded again under its id.</summary>
    [Theory]
    [InlineData(nameof(WriteStep.BeforeTheLink))]
    [InlineData(nameof(WriteStep.BeforeTheEvent))]
    [InlineData(nameof(WriteStep.AfterTheReadBack))]
    [InlineData(nameof(WriteStep.BeforeTheSend))]
    [InlineData(nameof(WriteStep.OnceClientsHaveIt))]
    [InlineData(null)]
    [InlineData(nameof(WriteStep.BeforeTheLink), nameof(WriteStep.OnceClientsHaveIt))]
    [InlineData(nameof(WriteStep.BeforeTheSend), nameof(WriteStep.OnceClientsHaveIt))]
    [InlineData(nameof(WriteStep.OnceClientsHaveIt), nameof(WriteStep.OnceClientsHaveIt))]
    [InlineData(null, nameof(WriteStep.OnceClientsHaveIt))]
    public async Task A_temp_basal_stored_again_before_a_late_delete_stays_on_clients(
        string? againHeldAt, string deleteHeldAt = nameof(WriteStep.BeforeTheSend))
    {
        var temp = Dose("Temp Basal", Pump);
        var key = temp.Id!;
        await UploadAsync(temp);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? again = null;
        var againWriter = Writer(againHeldAt is null
            ? null
            : new Between(Enum.Parse<WriteStep>(againHeldAt), () =>
            {
                held.SetResult();
                return deleteSent.Task;
            }));
        var deleter = Writer(new Between(Enum.Parse<WriteStep>(deleteHeldAt), async () =>
        {
            again = againWriter.CreateTreatmentsAsync([Lasting(Dose("Temp Basal", Pump), key, minutes: 45)]);
            await Task.WhenAny(held.Task, again);
        }));

        await deleter.CreateTreatmentsAsync([Invalid(Dose("Temp Basal", Pump), key)]);
        deleteSent.SetResult();
        await again!;

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync(key);
    }

    /// <summary>The upload of a temp basal is sent and still under way when it is taken back, and sent again or not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_temp_basal_taken_back_while_its_create_is_sent_leaves_clients_what_reads_serve(bool again)
    {
        var temp = Dose("Temp Basal", Pump);
        var key = temp.Id!;
        var writer = Writer(new Between(WriteStep.OnceClientsHaveIt, async () =>
        {
            await Service.CreateTreatmentsAsync([Invalid(Dose("Temp Basal", Pump), key)]);
            if (again)
                await Service.CreateTreatmentsAsync([Lasting(Dose("Temp Basal", Pump), key, minutes: 45)]);
        }));

        await writer.CreateTreatmentsAsync([temp]);

        _v1.Should().HaveCount(again ? 1 : 0);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The late create finds the row of the second upload before that upload has noted it or told a client of it.</summary>
    [Fact]
    public async Task A_late_create_that_finds_a_temp_basal_no_one_noted_does_not_make_a_second_document()
    {
        var key = Dose("Temp Basal", Pump).Id!;
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? again = null;
        var againWriter = Writer(new Between(WriteStep.BeforeTheEvent, () =>
        {
            stored.SetResult();
            return lateSent.Task;
        }));
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            await Service.CreateTreatmentsAsync([Invalid(Dose("Temp Basal", Pump), key)]);
            again = againWriter.CreateTreatmentsAsync([Lasting(Dose("Temp Basal", Pump), key, minutes: 45)]);
            await Task.WhenAny(stored.Task, again);
        }));

        await writer.CreateTreatmentsAsync([Lasting(Dose("Temp Basal", Pump), key, minutes: 30)]);
        _v1.Should().ContainSingle();
        lateSent.SetResult();
        await again!;

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync(key);
    }

    /// <summary>The V4 repositories tell no legacy client, so the late event is the one to tell of what is left.</summary>
    [Theory]
    [InlineData("Meal Bolus", true)]
    [InlineData("Meal Bolus", false)]
    [InlineData("Correction Bolus", true)]
    [InlineData("Bolus Wizard", true)]
    public async Task A_part_deleted_through_v4_before_a_late_event_leaves_the_others_on_clients(string eventType, bool bolusGoes)
    {
        var dose = Dose(eventType, Pump);
        if (eventType != "Meal Bolus")
            dose.Notes = "lunch";
        var key = dose.Id!;
        await UploadAsync(dose);
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            var parts = await ShownRecordsAsync();
            if (bolusGoes)
                await V4Boluses().DeleteAsync(parts.OfType<Bolus>().Single().Id, WriteOrigin.Live);
            else
                await V4Carbs().DeleteAsync(parts.OfType<CarbIntake>().Single().Id, WriteOrigin.Live);
        }));

        await writer.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { insulin = 3 }));

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <param name="told">
    /// Whether legacy clients are told of the V4 records. They are not of what a sync stores for a time long past, and the
    /// carbs then stay counted in the document they are held in.
    /// </param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carbs_that_v4_makes_part_of_a_meal_before_a_late_event_are_counted_once(bool told)
    {
        var telling = told ? null : ByTheRoute();
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            var carbs = (await ShownRecordsAsync()).OfType<CarbIntake>().Single();
            carbs.CorrelationId = Guid.CreateVersion7();
            // The correlation alone is no change that a write notes.
            carbs.AbsorptionTime = 180;
            await V4Boluses(telling: telling).CreateAsync(
                new Bolus { Timestamp = carbs.Timestamp, CorrelationId = carbs.CorrelationId, Insulin = 2.35, DataSource = OtherPump },
                WriteOrigin.Live);
            await V4Carbs(telling: telling).UpdateAsync(carbs.Id, carbs, WriteOrigin.Live);
        }));

        await writer.CreateTreatmentsAsync([Dose("Carb Correction", Pump)]);

        (await ServedAsync()).Should().ContainSingle().Which.CarbsRecordId.Should().NotBeNull();
        HoldsOnce(insulin: told ? 2.35 : 0, carbs: 24);
        if (told)
            await HoldsWhatReadsServeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carbs_whose_copy_in_a_v4_meal_takes_them_over_before_a_late_event_are_counted_once(bool told)
    {
        var telling = told ? null : ByTheRoute();
        var carbs = Dose("Carb Correction", Relay);
        var key = carbs.Id;
        await UploadAsync(carbs);
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            var meal = Guid.CreateVersion7();
            await V4Boluses(telling: telling).CreateAsync(V4Bolus(meal), WriteOrigin.Live);
            await V4Carbs(telling: telling).CreateAsync(V4CarbIntake(meal), WriteOrigin.Live);
        }));

        await writer.CreateTreatmentsAsync([Detailed(Resent(Dose("Carb Correction", Relay), key))]);

        (await ShownRecordsAsync()).OfType<CarbIntake>().Should().ContainSingle().Which.DataSource.Should().Be(Pump);
        HoldsOnce(insulin: told ? 2.35 : 0, carbs: 24);
        if (told)
            await HoldsWhatReadsServeAsync();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_calculation_that_v4_gives_a_dose_before_a_late_event_counts_its_carbs_once(bool byACopy, bool told)
    {
        var telling = told ? null : ByTheRoute();
        var wizard = Dose("Bolus Wizard", Relay);
        wizard.Insulin = null;
        var key = wizard.Id;
        await UploadAsync(wizard);
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            var calculations = V4Calculations(telling: telling);
            var stored = (await ShownRecordsAsync()).OfType<BolusCalculation>().Single();
            var meal = byACopy ? Guid.CreateVersion7() : stored.CorrelationId;
            meal.Should().NotBeNull();
            if (byACopy)
                await calculations.CreateAsync(
                    new BolusCalculation
                    {
                        Timestamp = stored.Timestamp,
                        CarbInput = stored.CarbInput,
                        BloodGlucoseInput = stored.BloodGlucoseInput,
                        InsulinRecommendation = stored.InsulinRecommendation,
                        DataSource = Pump,
                        CorrelationId = meal,
                    },
                    WriteOrigin.Live);
            else
            {
                stored.InsulinOnBoard = 2;
                await calculations.UpdateAsync(stored.Id, stored, WriteOrigin.Live);
            }

            await V4Boluses(telling: telling).CreateAsync(V4Bolus(meal), WriteOrigin.Live);
            await V4Carbs(telling: telling).CreateAsync(V4CarbIntake(meal), WriteOrigin.Live);
        }));
        var again = Resent(Dose("Bolus Wizard", Relay), key);
        again.Insulin = null;
        again.InsulinOnBoard = 1.5;

        await writer.CreateTreatmentsAsync([again]);

        (await ShownRecordsAsync()).OfType<BolusCalculation>().Should().ContainSingle()
            .Which.DataSource.Should().Be(byACopy ? Pump : Relay);
        HoldsOnce(insulin: told ? 2.35 : 0, carbs: 24);
        if (told)
            await HoldsWhatReadsServeAsync();
    }

    /// <summary>The other carbs lead a duplicate group, which clients hold under the id of the relay's copy.</summary>
    [Fact]
    public async Task Carbs_of_a_group_that_a_v4_write_makes_the_meals_before_a_late_event_are_deleted_under_the_id_clients_hold()
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        await UploadAsync(meal);
        var first = (await ShownRecordsAsync()).OfType<CarbIntake>().Single();
        var relayed = Dose("Carb Correction", Relay);
        relayed.Carbs = 12;
        await UploadAsync(relayed);
        var other = await AddCarbsAsync(12, Pump);
        await ReloadAsync();
        var held = (await ServedAsync()).Single(t => t.Insulin is null).Id!;
        held.Should().NotBe(other.ToString());
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            first.Carbs = 6;
            await V4Carbs().UpdateAsync(first.Id, first, WriteOrigin.Live);
        }));

        await writer.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { insulin = 3 }));

        (await ServedAsync()).Single(t => t.Insulin is not null).CarbsRecordId.Should().Be(other);
        // Each of the two writes finds that the document is gone, and tells of it.
        _sent.Where(s => s.Action == "delete").Select(s => s.Id).Distinct().Should().Equal(held);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>Clients hold the other carbs of the meal in a document of their own, until they become the meal's.</summary>
    [Theory]
    [InlineData("edit")]
    [InlineData("delete")]
    [InlineData("announced delete")]
    public async Task Carbs_that_a_v4_write_makes_the_meals_before_a_late_event_are_counted_once(string write)
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        await UploadAsync(meal);
        var first = (await ShownRecordsAsync()).OfType<CarbIntake>().Single();
        var other = await AddCarbsAsync(12, Pump);
        await ReloadAsync();
        var writer = Writer(new Between(WriteStep.BeforeTheSend, () => write switch
        {
            "edit" => LowerAsync(),
            "delete" => DeleteAsync(),
            _ => Service.AnnouncingRowsAsync(
                typeof(CarbIntake), () => Task.FromResult<IReadOnlyCollection<Guid>>([first.Id]),
                async () =>
                {
                    await DeleteAsync(ByTheRoute());
                    return true;
                }),
        }));

        await writer.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { insulin = 3 }));

        (await ServedAsync()).Single(t => t.Insulin is not null).CarbsRecordId.Should().Be(other);
        await HoldsWhatReadsServeAsync();

        Task DeleteAsync(TreatmentTelling? telling = null) => V4Carbs(telling: telling).DeleteAsync(first.Id, WriteOrigin.Live);

        Task LowerAsync()
        {
            first.Carbs = 6;
            return V4Carbs().UpdateAsync(first.Id, first, WriteOrigin.Live);
        }
    }

    /// <summary>
    /// The other write lowers the carbs of the meal, and so deletes the document of the others and sends them in the
    /// meal, which clients hold and no write created. The late event is of those others.
    /// </summary>
    /// <param name="write">The other write.</param>
    /// <param name="late">The write whose event is late: an update of the others on every client, or a create.</param>
    /// <param name="copied">Whether the others are a duplicate group, which clients hold under the id of the relay's copy.</param>
    /// <param name="step">When the other write runs.</param>
    [Theory]
    [InlineData("sent again", "edit", false, nameof(WriteStep.BeforeTheSend))]
    [InlineData("patch", "edit", false, nameof(WriteStep.BeforeTheSend))]
    [InlineData("patch", "edit", true, nameof(WriteStep.BeforeTheSend))]
    [InlineData("announced delete", "edit", false, nameof(WriteStep.BeforeTheSend))]
    [InlineData("patch", "restore", false, nameof(WriteStep.BeforeTheSend))]
    [InlineData("patch", "restore", true, nameof(WriteStep.BeforeTheSend))]
    [InlineData("patch", "sent again", false, nameof(WriteStep.BeforeTheSend))]
    [InlineData("patch", "sent again", false, nameof(WriteStep.AfterTheReadBack))]
    public async Task Carbs_that_a_legacy_write_makes_the_meals_before_their_late_event_are_counted_once(
        string write, string late, bool copied, string step)
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        await UploadAsync(meal);
        var first = (await ShownRecordsAsync()).OfType<CarbIntake>().Single();
        if (copied)
        {
            var relayed = Dose("Carb Correction", Relay);
            relayed.Carbs = 12;
            await UploadAsync(relayed);
        }

        var other = await AddCarbsAsync(12, Pump);
        if (late == "restore")
            await V4Carbs().DeleteAsync(other, WriteOrigin.Live);
        await ReloadAsync();
        var overlapped = false;
        var writer = Writer(new Between(Enum.Parse<WriteStep>(step), async () =>
        {
            overlapped = true;
            switch (write)
            {
                case "sent again":
                    await UploadAsync(Resent(Meal(Pump), key, 6));
                    break;
                case "patch":
                    await Service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { carbs = 6 }));
                    break;
                default:
                    await Service.AnnouncingRowsAsync(
                        typeof(CarbIntake), () => Task.FromResult<IReadOnlyCollection<Guid>>([first.Id]),
                        async () =>
                        {
                            await V4Carbs(telling: ByTheRoute()).DeleteAsync(first.Id, WriteOrigin.Live);
                            return true;
                        });
                    break;
            }
        }));

        switch (late)
        {
            case "edit":
                await writer.PatchTreatmentAsync(
                    MongoObjectId.FromGuid(other), JsonSerializer.SerializeToElement(new { absorptionTime = 180 }));
                break;
            case "restore":
                await writer.AnnouncingRowsAsync(
                    typeof(CarbIntake), () => Task.FromResult<IReadOnlyCollection<Guid>>([other]),
                    async () =>
                    {
                        await V4Carbs(telling: ByTheRoute()).RestoreAsync(other, WriteOrigin.Live);
                        return true;
                    });
                break;
            default:
                var again = Detailed(Resent(Dose("Carb Correction", Pump), MongoObjectId.FromGuid(other), 12));
                await writer.CreateTreatmentsAsync([again]);
                break;
        }

        overlapped.Should().BeTrue();
        (await ServedAsync()).Single(t => t.Insulin is not null).CarbsRecordId.Should().Be(other);
        HoldsOnce(insulin: 2.35, carbs: write == "announced delete" ? 12 : 18);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>
    /// A v1 client drops the edit of a meal it was not told of, so the carbs stay in their own document there. A v3 client
    /// counts them twice until its next read.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carbs_of_a_v4_meal_that_a_legacy_write_edits_before_their_late_event_are_counted_once_on_a_v1_client(bool told)
    {
        var telling = told ? null : ByTheRoute();
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            var carbs = (await ShownRecordsAsync()).OfType<CarbIntake>().Single();
            carbs.CorrelationId = Guid.CreateVersion7();
            var bolus = V4Bolus(carbs.CorrelationId);
            bolus.DataSource = OtherPump;
            bolus = await V4Boluses(telling: telling).CreateAsync(bolus, WriteOrigin.Live);
            await V4Carbs(telling: telling).UpdateAsync(carbs.Id, carbs, WriteOrigin.Live);
            await Service.PatchTreatmentAsync(
                MongoObjectId.FromGuid(bolus.Id), JsonSerializer.SerializeToElement(new { insulin = 3 }));
        }));

        await writer.CreateTreatmentsAsync([Dose("Carb Correction", Pump)]);

        var meal = (await ServedAsync()).Should().ContainSingle().Which;
        (meal.Insulin, meal.Carbs).Should().Be((3, 24));
        _v1.Sum(d => JsonSerializer.Deserialize<Treatment>(d.Json)!.Carbs ?? 0).Should().Be(24);
        if (told)
            await HoldsWhatReadsServeAsync();
    }

    /// <summary>V4 stores the meal and other carbs beside it, and a legacy write then makes those the meal's.</summary>
    [Fact]
    public async Task Carbs_that_a_legacy_write_puts_in_a_v4_meal_before_their_late_event_are_counted_once()
    {
        var correlation = Guid.CreateVersion7();
        var other = V4CarbIntake(correlation);
        other.Carbs = 12;
        other = await V4Carbs().CreateAsync(other, WriteOrigin.Live);
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            var bolus = await V4Boluses().CreateAsync(V4Bolus(correlation), WriteOrigin.Live);
            await V4Carbs().CreateAsync(V4CarbIntake(correlation), WriteOrigin.Live);
            await Service.PatchTreatmentAsync(MongoObjectId.FromGuid(bolus.Id), JsonSerializer.SerializeToElement(new { carbs = 6 }));
        }));

        await writer.PatchTreatmentAsync(MongoObjectId.FromGuid(other.Id), JsonSerializer.SerializeToElement(new { absorptionTime = 180 }));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(insulin: 2.35, carbs: 18);
    }

    /// <summary>
    /// The calculation of a wizard without insulin has a document of its own, until its source sends the insulin too.
    /// The bolus joins the one of another source, which clients hold, so no write creates the document it is in.
    /// </summary>
    [Fact]
    public async Task A_calculation_that_a_legacy_write_gives_a_held_dose_before_its_late_event_counts_its_carbs_once()
    {
        await UploadAsync(Dose("Correction Bolus", Relay));
        var wizard = Dose("Bolus Wizard", Pump);
        wizard.Insulin = null;
        var key = wizard.Id;
        await UploadAsync(wizard);
        await HoldsWhatReadsServeAsync();
        var writer = Writer(new Between(
            WriteStep.BeforeTheSend, () => UploadAsync(Resent(Dose("Bolus Wizard", Pump), key))));
        var again = Resent(Dose("Bolus Wizard", Pump), key);
        again.Insulin = null;
        again.InsulinOnBoard = 1.5;

        await writer.CreateTreatmentsAsync([again]);

        _v1.Should().ContainSingle();
        HoldsOnce(insulin: 2.35, carbs: 24);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>An extended bolus with nothing at once has a document of its own too, until the dose given at once joins it.</summary>
    [Fact]
    public async Task An_extended_part_that_a_legacy_write_gives_a_held_dose_before_its_late_event_counts_once()
    {
        await UploadAsync(Dose("Correction Bolus", Relay));
        var extended = Combo(ExtendedOnly);
        var key = extended.Id;
        await UploadAsync(extended);
        await HoldsWhatReadsServeAsync();
        var writer = Writer(new Between(
            WriteStep.BeforeTheSend, () => UploadAsync(Resent(Combo("Combo Bolus"), key))));
        var again = Resent(Combo(ExtendedOnly), key);
        again.Duration = 90;

        await writer.CreateTreatmentsAsync([again]);

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>
    /// The carbs that take the place of the deleted ones look exactly like them, and the bolus was changed last, so the
    /// meal reads the same after the delete. Clients held the others in a document of their own.
    /// </summary>
    [Fact]
    public async Task Carbs_that_look_like_those_whose_place_they_take_before_a_late_event_are_counted_once()
    {
        var meal = Meal(Pump);
        await UploadAsync(meal);
        var first = (await ShownRecordsAsync()).OfType<CarbIntake>().Single();
        var other = await AddCarbsAsync(24, Pump);
        await ReloadAsync();
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            await using (var db = await _contexts.CreateAsync())
            {
                await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.AbsorptionTime, 180));
                await db.Boluses.ExecuteUpdateAsync(s => s
                    .SetProperty(b => b.SysUpdatedAt, DateTime.UtcNow.AddMinutes(1)));
                db.ChangeTracker.Clear();
            }

            var before = Wire((await ServedAsync()).Single(t => t.Insulin is not null));
            await DeleteThroughV4Async(typeof(CarbIntake), first.Id);
            Wire((await ServedAsync()).Single()).Should().Be(before);
        }));

        await writer.PatchTreatmentAsync(MongoObjectId.FromGuid(other), JsonSerializer.SerializeToElement(new { absorptionTime = 180 }));

        HoldsOnce(insulin: 2.35, carbs: 24);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>Each of two calculations of one correlation has a document of its own, until a dose joins them. Reads serve one with it.</summary>
    /// <param name="first">Whether the late event is of the calculation reads serve with the dose.</param>
    /// <param name="held">Whether clients hold the dose already, as the report of another source.</param>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Two_calculations_that_a_dose_joins_before_a_late_event_of_one_are_in_no_document_of_their_own(bool first, bool held)
    {
        if (held)
            await UploadAsync(Dose("Correction Bolus", Relay));
        var correlation = Guid.CreateVersion7();
        List<BolusCalculation> stored = [];
        for (var i = 0; i < 2; i++)
            stored.Add(await V4Calculations().CreateAsync(
                new BolusCalculation
                {
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
                    CorrelationId = correlation,
                    CarbInput = 24 + i,
                    BloodGlucoseInput = 120,
                    DataSource = Pump,
                },
                WriteOrigin.Live));
        _v1.Should().HaveCount(held ? 3 : 2);
        var late = stored.OrderBy(c => c.Id).ElementAt(first ? 0 : 1);
        var writer = Writer(new Between(WriteStep.BeforeTheSend, () =>
            V4Boluses().CreateAsync(V4Bolus(correlation), WriteOrigin.Live)));

        await writer.PatchTreatmentAsync(MongoObjectId.FromGuid(late.Id), JsonSerializer.SerializeToElement(new { notes = "lunch" }));

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The dose shows another calculation already, so it reads the same with the moved one, which is in no document any more.</summary>
    [Fact]
    public async Task A_calculation_moved_to_a_dose_that_shows_another_before_its_late_event_is_in_no_document_of_its_own()
    {
        var dose = Guid.CreateVersion7();
        var bolus = await V4Boluses().CreateAsync(V4Bolus(dose), WriteOrigin.Live);
        await V4Calculations().CreateAsync(Calculation(dose), WriteOrigin.Live);
        var moved = await V4Calculations().CreateAsync(Calculation(Guid.CreateVersion7()), WriteOrigin.Live);
        await using (var db = await _contexts.CreateAsync())
        {
            await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.SysUpdatedAt, DateTime.UtcNow.AddMinutes(1)));
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        _v1.Should().HaveCount(2);
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            var before = Wire((await ServedAsync()).Single(t => t.RecordId == bolus.Id));
            var stored = (await ShownRecordsAsync()).OfType<BolusCalculation>().Single(c => c.Id == moved.Id);
            stored.CorrelationId = dose;
            var scope = Scope();
            await Writer(scope: scope).AnnouncingRowsAsync(
                typeof(BolusCalculation), () => Task.FromResult<IReadOnlyCollection<Guid>>([moved.Id]),
                async () =>
                {
                    await V4Calculations(scope, ByTheRoute()).UpdateAsync(moved.Id, stored, WriteOrigin.Live);
                    return true;
                }, joins: dose);
            Wire((await ServedAsync()).Single()).Should().Be(before);
        }));

        await writer.PatchTreatmentAsync(MongoObjectId.FromGuid(moved.Id), JsonSerializer.SerializeToElement(new { notes = "lunch" }));

        await HoldsWhatReadsServeAsync();

        static BolusCalculation Calculation(Guid correlation) => new()
        {
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
            CorrelationId = correlation,
            CarbInput = 24,
            DataSource = Pump,
        };
    }

    /// <summary>Clients hold the carbs on their own since the bolus of their meal was deleted.</summary>
    [Theory]
    [InlineData(nameof(WriteStep.BeforeTheLink), true)]
    [InlineData(nameof(WriteStep.BeforeTheLink), false)]
    [InlineData(nameof(WriteStep.BeforeTheEvent), true)]
    [InlineData(nameof(WriteStep.BeforeTheEvent), false)]
    [InlineData(nameof(WriteStep.AfterTheReadBack), true)]
    [InlineData(nameof(WriteStep.AfterTheReadBack), false)]
    [InlineData(nameof(WriteStep.BeforeTheSend), true)]
    [InlineData(nameof(WriteStep.BeforeTheSend), false)]
    [InlineData(nameof(WriteStep.OnceClientsHaveIt), true)]
    [InlineData(nameof(WriteStep.OnceClientsHaveIt), false)]
    public async Task A_meal_sent_again_after_its_bolus_was_deleted_while_its_carbs_are_deleted_leaves_what_reads_serve(
        string step, bool byTheRoute)
    {
        var meal = Meal(Pump);
        var key = meal.Id;
        await UploadAsync(meal);
        await DeleteThroughV4Async(await BolusOfAsync(Pump));
        await HoldsWhatReadsServeAsync();
        HoldsOnce(insulin: 0, carbs: 24);
        var carbs = (await ShownRecordsAsync()).OfType<CarbIntake>().Single().Id;
        var overlapped = false;

        await Writer(new Between(Enum.Parse<WriteStep>(step), () =>
        {
            overlapped = true;
            return byTheRoute
                ? DeleteThroughV4Async(typeof(CarbIntake), carbs)
                : V4Carbs().DeleteAsync(carbs, WriteOrigin.Live);
        })).CreateTreatmentsAsync([Resent(Meal(Pump), key, carbs: 34)]);

        overlapped.Should().BeTrue();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The carbs are a duplicate group, which clients hold under the id of the relay's copy, and both copies go.</summary>
    [Theory]
    [InlineData(nameof(WriteStep.BeforeTheLink))]
    [InlineData(nameof(WriteStep.AfterTheReadBack))]
    public async Task A_meal_sent_again_while_both_copies_of_its_carbs_are_deleted_leaves_what_reads_serve(string step)
    {
        await UploadAsync(Dose("Carb Correction", Relay));
        var held = _v1.Single().Id;
        var meal = Meal(Pump);
        var key = meal.Id;
        await UploadAsync(meal);
        await DeleteThroughV4Async(await BolusOfAsync(Pump));
        await HoldsWhatReadsServeAsync(only: held);
        Guid[] copies;
        await using (var db = _db.CreateContext(TenantId))
            copies = await db.CarbIntakes.OrderByDescending(c => c.DataSource == Pump).Select(c => c.Id).ToArrayAsync();
        copies.Should().HaveCount(2);

        await Writer(new Between(Enum.Parse<WriteStep>(step), async () =>
        {
            await using var db = _db.CreateContext(TenantId);
            foreach (var copy in copies)
            {
                // The upload has replaced the carbs of the pump at the later step.
                if (await db.CarbIntakes.AnyAsync(c => c.Id == copy))
                    await V4Carbs().DeleteAsync(copy, WriteOrigin.Live);
            }
        })).CreateTreatmentsAsync([Resent(Meal(Pump), key, carbs: 34)]);

        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The relay withdraws its copy first, so clients hold the carbs under the id of the pump's.</summary>
    [Fact]
    public async Task A_meal_sent_again_while_the_last_copy_of_its_carbs_is_deleted_leaves_what_reads_serve()
    {
        await UploadAsync(Dose("Carb Correction", Relay));
        var meal = Meal(Pump);
        var key = meal.Id;
        await UploadAsync(meal);
        Guid relayed, own;
        await using (var db = _db.CreateContext(TenantId))
        {
            relayed = (await db.CarbIntakes.SingleAsync(c => c.DataSource == Relay)).Id;
            own = (await db.CarbIntakes.SingleAsync(c => c.DataSource == Pump)).Id;
        }

        await V4Carbs().InvalidateAsync([], [relayed], WriteOrigin.Live);
        await DeleteThroughV4Async(await BolusOfAsync(Pump));
        await HoldsWhatReadsServeAsync(only: own.ToString());

        await Writer(new Between(WriteStep.BeforeTheLink, () => V4Carbs().DeleteAsync(own, WriteOrigin.Live)))
            .CreateTreatmentsAsync([Resent(Meal(Pump), key, carbs: 34)]);

        await HoldsWhatReadsServeAsync();
    }

    /// <summary>
    /// The stored carbs of the meal go, and the copy of another source is then served in the document of both. The delete
    /// read the carbs in the meal, so it creates that document again, and a v1 client counts it twice until its next read.
    /// </summary>
    [Fact]
    public async Task Carbs_whose_copy_outside_the_meal_takes_them_over_while_it_is_sent_again_stay_on_clients()
    {
        await UploadAsync(Dose("Carb Correction", Relay));
        var held = _v1.Single().Id;
        var meal = Meal(Pump);
        var key = meal.Id;
        await UploadAsync(meal);
        await DeleteThroughV4Async(await BolusOfAsync(Pump));
        await HoldsWhatReadsServeAsync(only: held);
        Guid stored;
        await using (var db = _db.CreateContext(TenantId))
            stored = (await db.CarbIntakes.SingleAsync(c => c.DataSource == Pump)).Id;

        await Writer(new Between(
            WriteStep.BeforeTheLink, () => V4Carbs().InvalidateAsync([], [stored], WriteOrigin.Live)))
            .CreateTreatmentsAsync([Resent(Meal(Pump), key, carbs: 34)]);

        _v1.Where(d => d.Id == held).Should().HaveCount(2);
        _v3.Values.Should().BeEquivalentTo((await Service.GetTreatmentsAsync(find: null, count: 100)).Select(Wire));
    }

    /// <summary>The correction read other carbs of the meal as deleted, and they are restored before it sends.</summary>
    [Fact]
    public async Task Carbs_restored_while_a_write_corrects_their_meal_stay_on_clients()
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        await UploadAsync(meal);
        var other = await AddCarbsAsync(12, Pump);
        await ReloadAsync();
        var restored = false;
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            await DeleteThroughV4Async(typeof(CarbIntake), other);
            await Service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { notes = "lunch" }));
        })
        {
            Next = new Between(WriteStep.AfterTheCorrectionRead, async () =>
            {
                restored = true;
                await Service.AnnouncingRowsAsync(
                    typeof(CarbIntake), () => Task.FromResult<IReadOnlyCollection<Guid>>([other]),
                    async () =>
                    {
                        await V4Carbs(telling: ByTheRoute()).RestoreAsync(other, WriteOrigin.Live);
                        return true;
                    });
            }),
        });

        await writer.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { insulin = 3 }));

        restored.Should().BeTrue();
        await HoldsWhatReadsServeAsync();
        HoldsOnce(insulin: 3, carbs: 36);
    }

    [Fact]
    public async Task Carbs_deleted_before_two_writes_that_overlap_are_not_deleted_again()
    {
        var meal = Meal(Pump);
        var key = meal.Id!;
        await UploadAsync(meal);
        var other = await AddCarbsAsync(12, Pump);
        await DeleteThroughV4Async(typeof(CarbIntake), other);
        await ReloadAsync();
        var writer = Writer(new Between(
            WriteStep.BeforeTheSend, () => Service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { notes = "lunch" }))));

        await writer.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { insulin = 3 }));

        _sent.Should().HaveCount(3).And.NotContain(s => s.Action == "delete");
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>Clients hold the calculation of a wizard without insulin on its own, until the wizard is sent with its insulin.</summary>
    [Theory]
    [InlineData(nameof(WriteStep.BeforeTheLink))]
    [InlineData(nameof(WriteStep.BeforeTheEvent))]
    [InlineData(nameof(WriteStep.AfterTheReadBack))]
    [InlineData(nameof(WriteStep.BeforeTheSend))]
    public async Task A_wizard_sent_again_with_its_insulin_while_its_calculation_is_deleted_leaves_what_reads_serve(string step)
    {
        var wizard = Dose("Bolus Wizard", Pump);
        wizard.Insulin = null;
        var key = wizard.Id;
        await UploadAsync(wizard);
        var calculation = (await ShownRecordsAsync()).OfType<BolusCalculation>().Single().Id;

        await Writer(new Between(
                Enum.Parse<WriteStep>(step), () => V4Calculations().DeleteAsync(calculation, WriteOrigin.Live)))
            .CreateTreatmentsAsync([Resent(Dose("Bolus Wizard", Pump), key)]);

        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The meal is served without the half a V4 copy took over, and the carbs apart.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_meal_half_that_a_v4_copy_takes_over_before_a_late_event_leaves_the_carbs_on_clients(bool bolus)
    {
        var meal = Meal(Relay);
        var key = meal.Id;
        await UploadAsync(meal);
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            if (bolus)
                await V4Boluses().CreateAsync(V4Bolus(null), WriteOrigin.Live);
            else
                await V4Carbs().CreateAsync(V4CarbIntake(null), WriteOrigin.Live);
        }));

        await writer.CreateTreatmentsAsync([Detailed(Resent(Meal(Relay), key))]);

        _v1.Should().HaveCount(2);
        HoldsOnce(insulin: 2.35, carbs: 24);
        await HoldsWhatReadsServeAsync();
    }

    private static Bolus V4Bolus(Guid? meal) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
        Insulin = 2.35,
        DataSource = Pump,
        CorrelationId = meal,
    };

    private static CarbIntake V4CarbIntake(Guid? meal) => new()
    {
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
        Carbs = 24,
        DataSource = Pump,
        CorrelationId = meal,
    };

    /// <summary>Two copies stored in one write are served under the id of the pump's, which goes.</summary>
    [Fact]
    public async Task A_copy_deleted_before_the_event_of_the_write_of_both_leaves_the_other()
    {
        var pumps = Dose("Correction Bolus", Pump);
        var key = pumps.Id!;
        var writer = Writer(new Between(
            WriteStep.BeforeTheSend, () => Service.DeleteFromSourceAsync(Pump, new HashSet<string> { key })));

        await writer.CreateTreatmentsAsync([Dose("Correction Bolus", Relay), pumps]);

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>Both copies the document was created for go, and the one left has an id no client holds.</summary>
    [Fact]
    public async Task A_third_copy_left_by_v4_withdrawals_before_a_late_event_is_created()
    {
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            await using (var db = await _contexts.CreateAsync())
                await db.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.SyncIdentifier, "sync"));
            var third = V4Bolus(null);
            third.DataSource = ThirdPump;
            await V4Boluses().CreateAsync(third, WriteOrigin.Live);
            await V4Boluses().WithdrawBySyncIdentifierAsync(Relay, "sync", WriteOrigin.Live);
            await V4Boluses().WithdrawBySyncIdentifierAsync(Pump, "sync", WriteOrigin.Live);
        }));

        await writer.CreateTreatmentsAsync([Dose("Correction Bolus", Relay), Dose("Correction Bolus", Pump)]);

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The moved temp basal is sent under its own id, while clients hold its group under the id of the relay's.</summary>
    [Fact]
    public async Task A_moved_temp_basal_deleted_before_its_event_leaves_the_document_clients_hold()
    {
        await UploadAsync(Dose("Temp Basal", Relay));
        var pumps = Dose("Temp Basal", Pump);
        var key = pumps.Id!;
        await UploadAsync(pumps);
        var writer = Writer(new Between(
            WriteStep.BeforeTheSend, () => Service.DeleteFromSourceAsync(Pump, new HashSet<string> { key })));

        await writer.CreateTreatmentsAsync([Resent(Dose("Temp Basal", Pump, At + 20 * 60_000), key)]);

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The V4 repositories tell no legacy client, so the late event is the one to create the copy reads show.</summary>
    [Fact]
    public async Task A_copy_shown_after_a_v4_withdrawal_overlaps_an_edit_is_created()
    {
        var first = Dose("Correction Bolus", Pump);
        var key = first.Id!;
        await UploadAsync(first);
        await UploadAsync(Dose("Correction Bolus", OtherPump));
        await using (var db = await _contexts.CreateAsync())
            await db.Boluses.Where(b => b.LegacyId == key).ExecuteUpdateAsync(s => s.SetProperty(b => b.SyncIdentifier, "sync"));
        var writer = Writer(new Between(WriteStep.BeforeTheSend, () => V4Boluses().WithdrawBySyncIdentifierAsync(Pump, "sync", WriteOrigin.Live)));

        await writer.CreateTreatmentsAsync([Detailed(Resent(Dose("Correction Bolus", Pump), key))]);

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The V4 delete tells legacy clients too, before the late event or after it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_copy_shown_after_an_announced_v4_delete_that_overlaps_an_edit_is_created_once(bool deleteIsLate)
    {
        var first = Dose("Correction Bolus", Pump);
        var key = first.Id!;
        await UploadAsync(first);
        await UploadAsync(Dose("Correction Bolus", OtherPump));
        var row = (await ShownRecordsAsync()).OfType<Bolus>().Single().Id;
        await using (var db = await _contexts.CreateAsync())
            await db.Boluses.Where(b => b.Id == row).ExecuteUpdateAsync(s => s.SetProperty(b => b.SyncIdentifier, "sync"));
        Task Edit(ITreatmentService service) =>
            service.CreateTreatmentsAsync([Detailed(Resent(Dose("Correction Bolus", Pump), key))]);
        Task Delete(ITreatmentService service) => service.AnnouncingRowsAsync(
            typeof(Bolus), () => Task.FromResult<IReadOnlyCollection<Guid>>([row]),
            () => V4Boluses(telling: ByTheRoute()).WithdrawBySyncIdentifierAsync(Pump, "sync", WriteOrigin.Live));

        if (deleteIsLate)
            await Delete(Writer(new Between(WriteStep.BeforeTheSend, () => Edit(Service))));
        else
            await Edit(Writer(new Between(WriteStep.BeforeTheSend, () => Delete(Service))));

        _v1.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The delete is stored, and its event comes after that of the restore.</summary>
    [Theory]
    [MemberData(nameof(Doses))]
    public async Task A_dose_restored_before_the_event_of_its_delete_stays_on_clients(string eventType)
    {
        var id = await UploadAsync(Dose(eventType, Pump));
        var row = (await ShownRecordsAsync()).Single().Id;
        var model = eventType == "Carb Correction" ? typeof(CarbIntake) : typeof(Bolus);
        var writer = Writer(new Between(WriteStep.BeforeTheSend, () => Service.AnnouncingRowsAsync(
            model, () => Task.FromResult<IReadOnlyCollection<Guid>>([row]),
            async () => model == typeof(Bolus)
                ? (object)await V4Boluses(telling: ByTheRoute()).RestoreAsync(row, WriteOrigin.Live)
                : await V4Carbs(telling: ByTheRoute()).RestoreAsync(row, WriteOrigin.Live))));

        await writer.DeleteTreatmentAsync(id);

        await HoldsWhatReadsServeAsync(id);
    }

    /// <summary>The restore is sent whole while the event of the delete, which leaves the carbs apart, is on its way.</summary>
    [Fact]
    public async Task A_meal_whose_bolus_is_restored_before_the_event_of_its_delete_stays_whole_on_clients()
    {
        await UploadAsync(Meal(Pump));
        var bolus = await BolusOfAsync(Pump);
        var scope = Scope();
        var restore = new Between(WriteStep.BeforeTheSend, () => Writer(scope: scope).AnnouncingRowsAsync(
            typeof(Bolus), () => Task.FromResult<IReadOnlyCollection<Guid>>([bolus]),
            () => V4Boluses(scope, ByTheRoute()).RestoreAsync(bolus, WriteOrigin.Live)));

        await DeleteThroughV4Async(bolus, restore);

        HoldsOnce(insulin: 2.35, carbs: 24);
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>Another write makes the dose a part of a meal, or the Note a part of a dose, and removes its document.</summary>
    [Theory]
    [InlineData("Carb Correction", "Meal Bolus")]
    [InlineData("Note", "Correction Bolus")]
    [InlineData("Meal Bolus", "Correction Bolus")]
    [InlineData("Correction Bolus", "Carb Correction")]
    [InlineData(UndosedWizard, "Bolus Wizard")]
    [InlineData("Bolus Wizard", UndosedWizard)]
    public async Task A_treatment_retyped_before_its_event_leaves_what_reads_serve(string from, string to)
    {
        var first = Noted(from);
        var key = first.Id!;
        var writer = Writer(new Between(WriteStep.BeforeTheSend, () => UploadAsync(Resent(Noted(to), key))));

        await writer.CreateTreatmentsAsync([first]);

        await HoldsWhatReadsServeAsync();

        Treatment Noted(string eventType)
        {
            var treatment = Dose(eventType == UndosedWizard ? "Bolus Wizard" : eventType, Pump);
            if (eventType == UndosedWizard)
                treatment.Insulin = null;
            treatment.Notes = "lunch";
            if (treatment.EventType == "Note")
                (treatment.Insulin, treatment.Carbs) = (null, null);
            return treatment;
        }
    }

    public enum Overlap
    {
        /// <summary>The delete is made and told while the other write has sent no treatment event.</summary>
        DeleteInWrite,

        /// <summary>The other write is made and told while the delete is at its send.</summary>
        WriteInDelete,
    }

    public static TheoryData<Overlap, string, string?> DeletesThroughTheV4Api
    {
        get
        {
            var data = new TheoryData<Overlap, string, string?>();
            foreach (var overlap in Enum.GetValues<Overlap>())
            {
                data.Add(overlap, Pump, null);
                data.Add(overlap, Pump, OtherPump);
                data.Add(overlap, OtherPump, Pump);
                data.Add(overlap, Relay, Pump);
            }

            return data;
        }
    }

    /// <summary>The V4 API tells legacy clients of its deletes (<see cref="ServedRowChanges"/>), and so does the edit.</summary>
    [Theory]
    [MemberData(nameof(DeletesThroughTheV4Api))]
    public async Task A_v4_delete_that_overlaps_an_edit_of_the_dose_leaves_what_reads_serve(Overlap overlap, string source, string? copy)
    {
        var dose = Dose("Correction Bolus", source);
        var key = dose.Id!;
        await UploadAsync(dose);
        if (copy is not null)
            await UploadAsync(Dose("Correction Bolus", copy));
        var row = await BolusOfAsync(source);

        await OverlapAsync(overlap, row, writer => writer.CreateTreatmentsAsync([Detailed(Resent(Dose("Correction Bolus", source), key))]));

        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The upload joins the group of the dose that goes, so both tell of the document it leaves or takes over.</summary>
    [Theory]
    [InlineData(Overlap.DeleteInWrite, Pump, ThirdPump)]
    [InlineData(Overlap.DeleteInWrite, Pump, OtherPump)]
    [InlineData(Overlap.DeleteInWrite, OtherPump, Pump)]
    [InlineData(Overlap.WriteInDelete, Pump, ThirdPump)]
    [InlineData(Overlap.WriteInDelete, Pump, OtherPump)]
    [InlineData(Overlap.WriteInDelete, OtherPump, Pump)]
    [InlineData(Overlap.WriteInDelete, Relay, Pump)]
    public async Task A_v4_delete_that_overlaps_the_upload_of_a_copy_leaves_what_reads_serve(Overlap overlap, string source, string copy)
    {
        await UploadAsync(Dose("Correction Bolus", source));
        var row = await BolusOfAsync(source);

        await OverlapAsync(overlap, row, writer => writer.CreateTreatmentsAsync([Dose("Correction Bolus", copy)]), WriteStep.AfterTheReadBack);

        await HoldsWhatReadsServeAsync();
    }

    [Theory]
    [InlineData(Overlap.DeleteInWrite)]
    [InlineData(Overlap.WriteInDelete)]
    public async Task A_v4_delete_of_the_bolus_of_a_meal_that_an_edit_overlaps_leaves_its_carbs(Overlap overlap)
    {
        var meal = Meal(Pump);
        await UploadAsync(meal);
        var row = await BolusOfAsync(Pump);

        await OverlapAsync(overlap, row, writer => writer.PatchTreatmentAsync(meal.Id!, JsonSerializer.SerializeToElement(new { notes = "lunch" })));

        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The meal is read back with its bolus, and the carbs the delete left are found on their own after it.</summary>
    [Theory]
    [InlineData(nameof(WriteStep.BeforeTheEvent))]
    [InlineData(nameof(WriteStep.AfterTheReadBack))]
    public async Task Carbs_sent_again_while_the_bolus_of_their_meal_is_deleted_are_held_once(string step)
    {
        var meal = Meal(Pump);
        var key = meal.Id;
        await UploadAsync(meal);
        Guid bolus;
        await using (var db = _db.CreateContext(TenantId))
            bolus = await db.Boluses.Select(b => b.Id).SingleAsync();

        await OverlapAsync(
            Overlap.DeleteInWrite, bolus, writer => writer.CreateTreatmentsAsync([Resent(Meal(Pump), key, carbs: 34)]), Enum.Parse<WriteStep>(step));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(insulin: 0, carbs: 34);
    }

    /// <summary>
    /// A v4 client is told of a row before v1 clients are told of its treatment, so a person can delete the carbs of a meal
    /// that v1 clients do not hold yet. The delete reads the meal, and ends after the upload.
    /// </summary>
    [Theory]
    [InlineData(nameof(WriteStep.AfterTheReadBack), true)]
    [InlineData(nameof(WriteStep.AfterTheReadBack), false)]
    [InlineData(nameof(WriteStep.BeforeTheSend), true)]
    [InlineData(nameof(WriteStep.BeforeTheSend), false)]
    public async Task A_meal_whose_carbs_are_deleted_before_it_is_told_reaches_clients(string step, bool committed)
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? delete = null;

        await Writer(new Between(Enum.Parse<WriteStep>(step), () =>
        {
            delete = DeleteCarbsAsync();
            return Task.WhenAny(paused.Task, delete);
        })).CreateTreatmentsAsync([Meal(Pump)]);
        release.SetResult();
        await delete!;

        await HoldsWhatReadsServeAsync();
        HoldsOnce(insulin: 2.35, carbs: 0);

        async Task DeleteCarbsAsync()
        {
            Guid carbs;
            await using (var db = _db.CreateContext(TenantId))
                carbs = await db.CarbIntakes.Select(c => c.Id).SingleAsync();
            var scope = Scope();
            var repository = new CarbIntakeRepository(
                _contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<CarbIntakeRepository>.Instance, V4Publisher(scope, ByTheRoute()));
            await Writer(scope: scope).AnnouncingRowsAsync(
                typeof(CarbIntake),
                () => Task.FromResult<IReadOnlyCollection<Guid>>([carbs]),
                async () =>
                {
                    if (committed)
                        await repository.DeleteAsync(carbs, WriteOrigin.Live);
                    paused.SetResult();
                    await release.Task;
                    if (!committed)
                        await repository.DeleteAsync(carbs, WriteOrigin.Live);
                    return true;
                });
        }
    }

    private async Task OverlapAsync(
        Overlap overlap, Guid bolus, Func<ITreatmentService, Task> write, WriteStep step = WriteStep.BeforeTheSend)
    {
        var overlapped = false;
        if (overlap == Overlap.DeleteInWrite)
            await write(Writer(new Between(step, () => Overlapping(DeleteThroughV4Async(bolus)))));
        else
            await DeleteThroughV4Async(bolus, new Between(WriteStep.BeforeTheSend, () => Overlapping(write(Service))));

        overlapped.Should().BeTrue();

        Task Overlapping(Task other)
        {
            overlapped = true;
            return other;
        }
    }

    /// <summary>What a V4 delete route does in its request.</summary>
    private Task<bool> DeleteThroughV4Async(Guid bolus, Between? between = null) => DeleteThroughV4Async(typeof(Bolus), bolus, between);

    private Task<bool> DeleteThroughV4Async(Type model, Guid row, Between? between = null)
    {
        var scope = Scope();
        return Writer(between, scope).AnnouncingRowsAsync(
            model,
            () => Task.FromResult<IReadOnlyCollection<Guid>>([row]),
            async () =>
            {
                if (model == typeof(Bolus))
                    await V4Boluses(scope, ByTheRoute()).DeleteAsync(row, WriteOrigin.Live);
                else
                    await V4Carbs(scope, ByTheRoute()).DeleteAsync(row, WriteOrigin.Live);
                return true;
            });
    }

    private async Task<Guid> BolusOfAsync(string source)
    {
        await using var db = _db.CreateContext(TenantId);
        return (await db.Boluses.AsNoTracking().SingleAsync(b => b.DataSource == source)).Id;
    }

    private BolusRepository V4Boluses(OverlappingWrites? scope = null, TreatmentTelling? telling = null) => new(
        _contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<BolusRepository>.Instance, V4Publisher(scope, telling));

    private CarbIntakeRepository V4Carbs(OverlappingWrites? scope = null, TreatmentTelling? telling = null) => new(
        _contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<CarbIntakeRepository>.Instance, V4Publisher(scope, telling));

    private BolusCalculationRepository V4Calculations(OverlappingWrites? scope = null, TreatmentTelling? telling = null) => new(
        _contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<BolusCalculationRepository>.Instance,
        V4Publisher(scope, telling));

    /// <summary>What a V4 request publishes to: legacy clients are told of each write, unless <paramref name="telling"/> says who does.</summary>
    private SubscribersPublisher V4Publisher(OverlappingWrites? scope = null, TreatmentTelling? telling = null)
    {
        var overlapping = scope ?? Scope();
        telling ??= new TreatmentTelling(overlapping);
        var projection = new V4ToLegacyProjectionService(
            TestLegacyRepositories.Of(
                boluses: new BolusRepository(_contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<BolusRepository>.Instance),
                carbIntakes: new CarbIntakeRepository(_contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<CarbIntakeRepository>.Instance),
                bolusCalculations: new BolusCalculationRepository(
                    _contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<BolusCalculationRepository>.Instance)),
            _foods, _contexts, NullLogger<V4ToLegacyProjectionService>.Instance);
        var rows = new ServedRowChanges(
            projection, _events, Mock.Of<IServiceProvider>(), NullLogger<ServedRowChanges>.Instance, overlapping, telling);
        return new(
            new SignalRRecordChangeSubscriber(_broadcast, new StoredRecordCorrections(overlapping, Scope(), _contexts)),
            new TreatmentRecordAnnouncer(
                Mock.Of<IServiceProvider>(services => services.GetService(typeof(ServedRowChanges)) == rows), telling, TimeProvider.System,
                NullLogger<TreatmentRecordAnnouncer>.Instance));
    }

    /// <summary>Who tells of a write that a V4 route announces by its rows.</summary>
    private static TreatmentTelling ByTheRoute()
    {
        var telling = new TreatmentTelling();
        telling.ByTheWriter();
        return telling;
    }

    private static Type? LastModelOf(string eventType) => eventType == "Meal Bolus" ? typeof(CarbIntake) : null;

    /// <summary>
    /// A storage delete makes AAPS invalidate the dose it uploaded itself, so one is right only for carbs that no read
    /// serves on their own any more: here those the relay sent, which are in the meal of the pump since.
    /// </summary>
    [Fact]
    public async Task No_write_that_hides_a_copy_sends_a_delete()
    {
        var relayed = await UploadAsync(Dose("Carb Correction", Relay));
        await UploadAsync(Dose("Correction Bolus", Relay));
        await UploadAsync(Meal(Pump));
        await UploadAsync(Meal(OtherPump));

        _sent.Where(s => s.Action == "delete").Should().Equal(("delete", relayed));
        await HoldsWhatReadsServeAsync();
    }

    /// <param name="relays">How many copies of the carbs relays stored; clients hold them under the id of the first.</param>
    /// <param name="inABatch">Whether the meal is sent together with treatments it has nothing to do with.</param>
    /// <param name="bolusToo">Whether the relay stored the bolus too, whose document the meal is then served in.</param>
    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    [InlineData(2, false, false)]
    [InlineData(2, true, true)]
    public async Task Carbs_that_a_better_source_reports_in_a_meal_leave_their_own_document(int relays, bool inABatch, bool bolusToo)
    {
        var relayed = await UploadAsync(Dose("Carb Correction", Relay));
        if (relays == 2)
            await UploadAsync(Dose("Carb Correction", OtherRelay));
        if (bolusToo)
            await UploadAsync(Dose("Correction Bolus", Relay));
        var before = await ServedAsync();
        var since = Now();
        Forget();
        var meal = Meal(Pump);
        var key = meal.Id;

        Treatment[] sent = inABatch
            ? [Dose("Carb Correction", Pump, At - 3_600_000), meal, Dose("Correction Bolus", Pump, At + 3_600_000)]
            : [meal];
        await Service.CreateTreatmentsAsync(sent);

        _sent.Where(s => s.Action == "delete").Should().Equal(("delete", relayed));
        _writeBack.Should().NotContain(w => w.Action == "delete").And.HaveCount(sent.Length);
        await HoldsWhatReadsServeAsync();
        HoldsOnce(inABatch ? 4.7 : 2.35, inABatch ? 48 : 24);
        await HistoryLeavesWhatReadsServeAsync(before, since);
        Forget();

        await UploadAsync(Detailed(Resent(Meal(Pump), key)));

        _sent.Should().ContainSingle().Which.Action.Should().Be("update");
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The copy that names the group is only written over, so the write replaces nothing that was shown.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carbs_sent_again_after_a_meal_took_them_over_send_no_second_delete(bool changed)
    {
        var relayed = Dose("Carb Correction", Relay);
        var key = relayed.Id;
        await UploadAsync(relayed);
        await UploadAsync(Meal(Pump));
        Forget();

        var again = Resent(Dose("Carb Correction", Relay), key);
        await UploadAsync(changed ? Detailed(again) : again);

        _sent.Should().NotContain(s => s.Action == "delete");
        await HoldsWhatReadsServeAsync();
    }

    [Fact]
    public async Task Carbs_and_the_meal_that_takes_them_over_in_one_batch_leave_one_document()
    {
        var relayed = Dose("Carb Correction", Relay);
        var key = relayed.Id;
        var held = await UploadAsync(relayed);
        Forget();

        await Service.CreateTreatmentsAsync([Detailed(Resent(Dose("Carb Correction", Relay), key)), Meal(Pump)]);

        _sent.Where(s => s.Action == "delete").Should().Equal(("delete", held));
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    [Theory]
    [InlineData(Pump, OtherPump)]
    [InlineData(OtherPump, Pump)]
    public async Task Carbs_that_stay_a_treatment_of_their_own_are_not_deleted(string first, string second)
    {
        await UploadAsync(Dose("Carb Correction", first));
        Forget();

        await UploadAsync(Meal(second));

        _sent.Should().NotContain(s => s.Action == "delete");
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    /// <summary>Clients hold the carbs of the relay in the document of its meal, and never held one of the carbs alone.</summary>
    [Fact]
    public async Task Carbs_of_a_meal_that_a_better_source_takes_over_are_not_deleted()
    {
        await UploadAsync(Meal(Relay));
        Forget();

        await UploadAsync(Meal(Pump));

        _sent.Should().NotContain(s => s.Action == "delete");
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The smaller carbs beside the meal of the relay were a treatment of their own, though they share its correlation.</summary>
    [Fact]
    public async Task Carbs_beside_a_meal_that_a_better_source_takes_into_its_own_leave_their_document()
    {
        await UploadAsync(Meal(Relay));
        await AddCarbsAsync(12, Relay);
        await ReloadAsync();
        var apart = (await ServedAsync()).Single(t => t.Insulin is null).Id!;
        var meal = Dose("Meal Bolus", Pump);
        (meal.Insulin, meal.Carbs) = (9, 12);

        await UploadAsync(meal);

        _sent.Where(s => s.Action == "delete").Should().Equal(("delete", apart));
        await HoldsWhatReadsServeAsync();
    }

    [Fact]
    public async Task A_meal_that_takes_over_a_bolus_alone_sends_no_delete_of_its_new_carbs()
    {
        var relayed = await UploadAsync(Dose("Correction Bolus", Relay));
        Forget();

        await UploadAsync(Meal(Pump));

        _sent.Should().Equal(("update", relayed));
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>The relay sends its carbs again with a bolus they did not have, in the batch whose meal takes them over.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carbs_that_get_a_bolus_in_the_batch_whose_meal_takes_them_over_leave_their_own_document(bool relayFirst)
    {
        var relayed = Dose("Carb Correction", Relay);
        var key = relayed.Id;
        var held = await UploadAsync(relayed);
        Forget();
        var asAMeal = Resent(Meal(Relay), key);
        asAMeal.Insulin = 9;

        await Service.CreateTreatmentsAsync(relayFirst ? [asAMeal, Meal(Pump)] : [Meal(Pump), asAMeal]);

        _sent.Where(s => s.Action == "delete").Should().Equal(("delete", held));
        await HoldsWhatReadsServeAsync();
        HoldsOnce(11.35, 24);
    }

    /// <summary>
    /// The bolus of the second meal is a hidden copy, so its carbs are served apart, until the third bolus joins by the
    /// wide window and the earliest copy is shown.
    /// </summary>
    [Fact]
    public async Task Carbs_whose_bolus_a_hidden_copy_promotes_leave_their_own_document()
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        await UploadAsync(Dose("Meal Bolus", OtherPump, At - 20_000));
        var apart = (await ServedAsync()).Single(t => t.Insulin is null).Id!;
        Forget();

        await UploadAsync(Dose("Correction Bolus", ThirdPump, At + 300_000));

        _sent.Where(s => s.Action == "delete").Should().Equal(("delete", apart));
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carbs_of_a_meal_taken_back_that_had_taken_them_over_are_a_document_again(bool inOneScope)
    {
        var relayed = await UploadAsync(Dose("Carb Correction", Relay));
        var scope = inOneScope ? Scope() : null;
        var meal = Meal(Pump);
        var key = meal.Id;
        await Writer(scope: scope).CreateTreatmentsAsync([meal]);

        await Writer(scope: scope).CreateTreatmentsAsync([Invalid(Meal(Pump), key)]);

        await HoldsWhatReadsServeAsync(relayed);
        HoldsOnce(0, 24);
    }

    /// <summary>The event of the carbs comes when the meal, and the delete of their document, were sent.</summary>
    [Theory]
    [InlineData(nameof(WriteStep.AfterTheReadBack), false, false)]
    [InlineData(nameof(WriteStep.BeforeTheSend), false, false)]
    [InlineData(nameof(WriteStep.AfterTheReadBack), true, false)]
    [InlineData(nameof(WriteStep.BeforeTheSend), true, false)]
    [InlineData(nameof(WriteStep.AfterTheReadBack), false, true)]
    [InlineData(nameof(WriteStep.BeforeTheSend), false, true)]
    [InlineData(nameof(WriteStep.AfterTheReadBack), true, true)]
    [InlineData(nameof(WriteStep.BeforeTheSend), true, true)]
    public async Task A_late_event_of_carbs_a_meal_took_over_does_not_bring_them_back(string step, bool resent, bool bolusHeld)
    {
        if (bolusHeld)
            await UploadAsync(Dose("Correction Bolus", Relay));
        var carbs = Dose("Carb Correction", Relay);
        var key = carbs.Id;
        if (resent)
        {
            await UploadAsync(carbs);
            carbs = Detailed(Resent(Dose("Carb Correction", Relay), key));
        }

        var writer = Writer(new Between(Enum.Parse<WriteStep>(step), () => UploadAsync(Meal(Pump))));

        await writer.CreateTreatmentsAsync([carbs]);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    /// <summary>The meal is stored, and its event comes when the carbs were sent again or the meal is gone.</summary>
    [Theory]
    [InlineData("sent again", 2.35, 24)]
    [InlineData("taken back", 0, 24)]
    [InlineData("deleted", 0, 0)]
    public async Task A_late_event_of_the_meal_that_took_carbs_over_leaves_what_reads_serve(string meanwhile, double insulin, double carbs)
    {
        var relayed = Dose("Carb Correction", Relay);
        var key = relayed.Id;
        await UploadAsync(relayed);
        var meal = Meal(Pump);
        var mealKey = meal.Id!;
        var writer = Writer(new Between(WriteStep.BeforeTheSend, async () =>
        {
            if (meanwhile == "deleted")
                await Service.DeleteTreatmentAsync(mealKey);
            else if (meanwhile == "taken back")
                await UploadAsync(Invalid(Meal(Pump), mealKey));
            else
                await UploadAsync(Detailed(Resent(Dose("Carb Correction", Relay), key)));
        }));

        await writer.CreateTreatmentsAsync([meal]);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(insulin, carbs);
    }

    /// <summary>The carbs are of another source, 15 minutes after the bolus, and are served in its meal.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_bolus_sent_again_keeps_carbs_of_another_time(bool inABatch)
    {
        var bolus = Dose("Correction Bolus", Pump);
        var key = bolus.Id;
        var id = await UploadAsync(bolus);
        var carbs = await AddCarbsAsync(24, OtherPump);
        await using (var db = await _contexts.CreateAsync())
        {
            await db.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.Timestamp, DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime.AddMinutes(15)));
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();
        var before = await ServedAsync();
        var since = Now();
        var again = Detailed(Resent(Dose("Correction Bolus", Pump), key));

        await Service.CreateTreatmentsAsync(inABatch
            ? [Dose("Correction Bolus", Pump, At - 3_600_000), again, Dose("Carb Correction", Pump, At + 3_600_000)]
            : [again]);

        _sent.Should().Contain(("update", id)).And.HaveCount(inABatch ? 3 : 1);
        await HoldsWhatReadsServeAsync();
        HoldsOnce(inABatch ? 4.7 : 2.35, inABatch ? 48 : 24);
        await HistoryLeavesWhatReadsServeAsync(before, since);
        _documents.Should().ContainSingle("upstream holds the carbs in a document of their own")
            .Which.Should().Match<Treatment>(t => t.Id == id && t.Insulin == 2.35 && t.Carbs == null && t.InsulinType == "Novorapid");
        (await ServedAsync()).Should().ContainSingle(t => t.CarbsRecordId == carbs);
    }

    /// <summary>The relay's carbs are in the correlation of the bolus, and hidden by those of a better source, served apart.</summary>
    [Fact]
    public async Task A_bolus_sent_again_does_not_take_in_carbs_that_reads_hide()
    {
        var key = await UploadBolusWithHiddenCarbsAsync();

        await UploadAsync(Detailed(Resent(Dose("Correction Bolus", OtherPump), key)));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    [Fact]
    public async Task An_edit_of_carbs_that_reads_hide_creates_no_second_document_of_those_they_show()
    {
        await UploadBolusWithHiddenCarbsAsync();

        await Service.PatchTreatmentAsync("relayed", JsonSerializer.SerializeToElement(new { carbs = 30 }));

        _sent.Should().NotContain(s => s.Action == "create");
    }

    /// <summary>
    /// A bolus whose correlation holds the carbs of a relay, 15 minutes later, which are a hidden copy of those of a
    /// better source.
    /// </summary>
    private async Task<string> UploadBolusWithHiddenCarbsAsync()
    {
        await UploadAsync(Dose("Carb Correction", Pump, At + 900_000));
        var bolus = Dose("Correction Bolus", OtherPump);
        var key = bolus.Id!;
        await UploadAsync(bolus);
        await using (var db = await _contexts.CreateAsync())
        {
            var group = (await db.Boluses.AsNoTracking().SingleAsync()).CorrelationId;
            await new CarbIntakeRepository(
                _contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<CarbIntakeRepository>.Instance)
                .CreateAsync(new CarbIntake
                {
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime.AddMinutes(15),
                    CorrelationId = group,
                    Carbs = 24,
                    DataSource = Relay,
                    LegacyId = "relayed",
                }, WriteOrigin.Live);
            (await db.CarbIntakes.CountAsync(c => c.IsDuplicate)).Should().Be(1);
        }

        await ReloadAsync();
        return key;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carbs_that_an_edit_of_a_bolus_takes_from_another_meal_leave_it(bool patch)
    {
        var relayed = Meal(Relay);
        relayed.Insulin = 9;
        await UploadAsync(relayed);
        var id = await UploadAsync(Dose("Correction Bolus", Pump));

        if (patch)
            await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { carbs = 24 }));
        else
            await Service.UpdateTreatmentAsync(id, Meal(Pump));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(11.35, 24);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carbs_that_an_edit_of_a_bolus_takes_over_leave_their_own_document(bool patch)
    {
        var relayed = await UploadAsync(Dose("Carb Correction", Relay));
        var id = await UploadAsync(Dose("Correction Bolus", Pump));
        Forget();

        if (patch)
            await Service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { carbs = 24 }));
        else
            await Service.UpdateTreatmentAsync(id, Meal(Pump));

        _sent.Should().Equal(("delete", relayed), ("update", id));
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 24);
    }

    private static Treatment Invalid(Treatment treatment, string? id)
    {
        treatment.Id = id;
        treatment.IsValid = false;
        return treatment;
    }

    /// <summary>The time, once it has passed: a read of what changed since it leaves out a write in the same millisecond.</summary>
    private static long Now()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        SpinWait.SpinUntil(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > now);
        return now;
    }

    private async Task<List<Treatment>> ServedAsync() => [.. await Service.GetTreatmentsAsync(find: null, count: 100)];

    /// <summary>Stores carbs of <paramref name="source"/> beside the one stored bolus, under a key of their own.</summary>
    private async Task<Guid> AddCarbsAsync(double grams, string source)
    {
        await using var db = await _contexts.CreateAsync();
        var bolus = await db.Boluses.AsNoTracking().SingleAsync();
        var carbs = new CarbIntakeRepository(
            _contexts, DeduplicationModules.Linker(_contexts), new AuditContext(), NullLogger<CarbIntakeRepository>.Instance);
        return (await carbs.CreateAsync(new CarbIntake
        {
            Timestamp = bolus.Timestamp,
            CorrelationId = bolus.CorrelationId,
            Carbs = grams,
            DataSource = source,
            LegacyId = "entered-beside",
        }, WriteOrigin.Live)).Id;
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

    /// <summary>A member's note in the group of a dose is a treatment of its own to a client, so a copy of the dose changes nothing of it.</summary>
    [Fact]
    public async Task A_copy_that_takes_the_place_of_a_dose_tells_nothing_of_the_note_a_member_entered_with_the_dose()
    {
        await UploadAsync(Dose("Correction Bolus", Relay));
        var note = Guid.CreateVersion7();
        await using (var db = await _contexts.CreateAsync())
        {
            db.Notes.Add(new NoteEntity
            {
                Id = note,
                TenantId = TenantId,
                Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime,
                Text = "pizza",
                CorrelationId = await db.Boluses.Select(b => b.CorrelationId).SingleAsync(),
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        await ReloadAsync();

        await UploadAsync(Dose("Correction Bolus", Pump));

        _sent.Should().NotBeEmpty().And.NotContain(s => s.Id == note.ToString());
        _writeBack.Should().NotContain(w => w.Id == note.ToString());
        await HoldsWhatReadsServeAsync();
    }

    private async Task<string> UploadAsync(Treatment treatment) =>
        (await Service.CreateTreatmentsAsync([treatment])).Single().Id!;

    /// <summary>Stores the one carb intake under <paramref name="legacyId"/>, as written with the uploads' credential.</summary>
    private async Task KeyCarbsAsync(string? legacyId)
    {
        await using var db = await _contexts.CreateAsync();
        (await db.CarbIntakes.ExecuteUpdateAsync(s => s
            .SetProperty(c => c.LegacyId, legacyId)
            .SetProperty(c => c.WriterGrantId, Credential))).Should().Be(1);
        db.ChangeTracker.Clear();
    }

    /// <summary>Clients read everything anew, as after a write no event of which reaches a legacy client.</summary>
    private async Task ReloadAsync()
    {
        var documents = (await Service.GetTreatmentsAsync(find: null, count: 100)).ToList();
        _v1.Clear();
        _v3.Clear();
        foreach (var document in documents)
        {
            _v1.Add((document.Id!, Wire(document)));
            _v3[document.Id!] = Wire(document);
        }

        _v4.Clear();
        foreach (var record in await ShownRecordsAsync())
            _v4[record.Id] = record;
        Forget();
    }

    /// <summary>
    /// A client that held <paramref name="before"/> and reads only the changes since <paramref name="since"/> holds
    /// what a read serves: by history, or by a <c>srvModified</c> search, which serves no deleted treatment.
    /// </summary>
    private async Task HistoryLeavesWhatReadsServeAsync(IReadOnlyList<Treatment> before, long since)
    {
        var history = (await Service.GetTreatmentsModifiedSinceAsync(since, 500)).ToList();
        var search = await Service.QueryTreatmentsAsync(new TreatmentQuery
        {
            Find = $"find[srvModified][$gt]={since}",
            Count = 100,
            SortField = ReadSortField.SrvModified,
            ReverseResults = true,
            IncludesDeletedWhenNamed = false,
        });
        var served = (await Service.GetTreatmentsAsync(find: null, count: 100)).ToDictionary(t => t.Id!, t => (t.Insulin, t.Carbs));
        foreach (var changed in new[] { history, [.. search] })
        {
            var held = before.Where(t => changed == history || served.ContainsKey(t.Id!)).ToDictionary(t => t.Id!, t => (t.Insulin, t.Carbs));
            foreach (var treatment in changed)
            {
                if (treatment.IsValid == false)
                    held.Remove(treatment.Id!);
                else
                    held[treatment.Id!] = (treatment.Insulin, treatment.Carbs);
            }

            held.Should().BeEquivalentTo(served);
        }
    }

    private void Forget()
    {
        _sent.Clear();
        _writeBack.Clear();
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
        var shown = await ShownRecordsAsync();
        _v4.Keys.Should().BeEquivalentTo(shown.Select(record => record.Id), "a V4 list applied each event");
        _v4.Values.Select(DosesOf).Should().BeEquivalentTo(shown.Select(DosesOf));
    }

    private async Task<IReadOnlyList<IV4Record>> ShownRecordsAsync()
    {
        await using var db = _db.CreateContext(TenantId);
        return
        [
            .. (await db.Boluses.AsNoTracking().Where(e => !e.IsDuplicate).ToListAsync()).Select(BolusMapper.ToDomainModel),
            .. (await db.CarbIntakes.AsNoTracking().Where(e => !e.IsDuplicate).ToListAsync()).Select(CarbIntakeMapper.ToDomainModel),
            .. (await db.TempBasals.AsNoTracking().Where(e => !e.IsDuplicate).ToListAsync()).Select(TempBasalMapper.ToDomainModel),
            .. (await db.Notes.AsNoTracking().Where(e => !e.IsDuplicate).ToListAsync()).Select(NoteMapper.ToDomainModel),
            .. (await db.BolusCalculations.AsNoTracking().Where(e => !e.IsDuplicate).ToListAsync()).Select(BolusCalculationMapper.ToDomainModel),
        ];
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
            IReadOnlyList<Treatment> created, IReadOnlyList<Treatment> updated, IReadOnlyList<Treatment> removed,
            CancellationToken ct = default)
        {
            await between.ReachedAsync(WriteStep.BeforeTheSend);
            await sink.OnServedChangedAsync(created, updated, removed, ct);
            await between.ReachedAsync(WriteStep.OnceClientsHaveIt);
        }

        public Task OnCreatedAsync(IReadOnlyList<Treatment> items, CancellationToken ct = default) => sink.OnCreatedAsync(items, ct);

        public Task OnUpdatedAsync(Treatment item, CancellationToken ct = default) => sink.OnUpdatedAsync(item, ct);

        public Task OnDeletedAsync(Treatment? item, CancellationToken ct = default) => sink.OnDeletedAsync(item, ct);
    }
}
