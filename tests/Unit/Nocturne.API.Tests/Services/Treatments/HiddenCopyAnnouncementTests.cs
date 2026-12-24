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

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly List<(string Action, string Id)> _sent = [];
    private readonly List<(string Action, string Id)> _writeBack = [];
    private readonly List<Treatment> _documents = [];
    private readonly List<(string Id, string Json)> _v1 = [];
    private readonly Dictionary<string, string> _v3 = [];
    private readonly HashSet<Guid> _v4 = [];
    private readonly INocturneDbContextFactory _contexts;
    private readonly ITreatmentFoodService _foods;
    private readonly IDataEventSink<Treatment> _events;
    private readonly ISignalRBroadcastService _broadcast;
    private readonly ITreatmentService _service;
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
            .Callback<string, object>((_, payload) => _v4.Add(V4Id(payload))).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageUpdateAsync(RealtimeCategories.Care, It.IsAny<object>()))
            .Callback<string, object>((_, payload) => _v4.Add(V4Id(payload))).Returns(Task.CompletedTask);
        broadcast.Setup(b => b.BroadcastStorageDeleteAsync(RealtimeCategories.Care, It.IsAny<object>()))
            .Callback<string, object>((_, payload) => _v4.Remove(V4Id(payload))).Returns(Task.CompletedTask);
        _broadcast = broadcast.Object;

        var writeBack = new Mock<IDataEventSink<Treatment>>();
        writeBack.Setup(s => s.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Treatment>, CancellationToken>((items, _) => _writeBack.AddRange(items.Select(t => ("create", t.Id!))))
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
        _service = Writer();
    }

    /// <summary>A request's treatment service, in which <paramref name="between"/> runs once at the step it names.</summary>
    private ITreatmentService Writer(Between? between = null)
    {
        var contexts = _contexts;
        var linker = new InterruptedLinker(DeduplicationModules.Linker(contexts), between);
        var audit = new AuditContext { AuthType = nameof(AuthType.ApiKey), TokenId = Credential };
        var hiddenCopies = new HiddenTreatmentCopies();
        var changes = new SubscribersPublisher(
            hiddenCopies, new SignalRRecordChangeSubscriber(_broadcast), new InterruptedAnnouncement(between));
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
            _events, hiddenCopies);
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
        await _service.CreateTreatmentsAsync([Dose(eventType, Pump), Detailed(Dose(eventType, OtherPump))]);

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

        await _service.CreateTreatmentsAsync([Resent(Meal(Relay), key), Dose("Carb Correction", Pump)]);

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

        await _service.CreateTreatmentsAsync(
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
        await HoldsWhatV4ReadsShowAsync();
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
            await _service.CreateTreatmentsAsync([Invalid(Meal(DataSources.NightscoutConnector), key)]);

        var gone = before.Where(t => t.Id != stays.ToString()).Select(t => ("delete", t.Id!));
        _sent.Should().BeEquivalentTo(others > 24 ? gone.Append(("create", stays.ToString())) : gone);
        _writeBack.Should().Equal(("delete", before.Single(t => t.Insulin is not null).Id!));
        await HoldsWhatReadsServeAsync(stays.ToString());
        await HoldsWhatV4ReadsShowAsync();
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
        await _service.CreateTreatmentsAsync([Invalid(Dose("Correction Bolus", Pump), key)]);
        await HoldsWhatReadsServeAsync(stays.ToString());

        var meal = Dose(carbs is null ? "Correction Bolus" : "Meal Bolus", Pump);
        await UploadAsync(Resent(meal, key, carbs));

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, held);
        await HoldsWhatV4ReadsShowAsync();
    }

    /// <summary>An app that posted the carbs keeps the id of their record, which names them and not the meal.</summary>
    [Fact]
    public async Task Carbs_taken_back_by_the_id_of_their_record_leave_clients_the_bolus()
    {
        await UploadAsync(Dose("Correction Bolus", Pump));
        var carbs = await AddCarbsAsync(24, OtherPump);
        await ReloadAsync();

        await _service.CreateTreatmentsAsync([Invalid(Dose("Carb Correction", OtherPump), MongoObjectId.FromGuid(carbs))]);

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

        await _service.CreateTreatmentsAsync([Invalid(Dose("Carb Correction", Pump), "carbs-of-their-own")]);

        _sent.Should().Equal(("update", meal));
        await HoldsWhatReadsServeAsync(meal);
        await HoldsWhatV4ReadsShowAsync();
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
                await _service.UpdateTreatmentAsync(served, Resent(Meal(Pump), served, changed));
                break;
            case "meal patched":
                await _service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { carbs = changed }));
                break;
            case "others sent again":
                await UploadAsync(Resent(Dose("Carb Correction", OtherPump), other, changed));
                break;
            case "others edited":
                await _service.UpdateTreatmentAsync(other, Resent(Dose("Carb Correction", OtherPump), other, changed));
                break;
            default:
                await _service.PatchTreatmentAsync(other, JsonSerializer.SerializeToElement(new { carbs = changed }));
                break;
        }

        _writeBack.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, write.StartsWith("meal", StringComparison.Ordinal) ? changed + others : sent + changed);
        await HoldsWhatV4ReadsShowAsync();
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
            await _service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { carbs = changed }));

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
                Id = Guid.CreateVersion7(), TenantId = TenantId, CorrelationId = stored.CorrelationId, Insulin = 1,
                Timestamp = stored.Timestamp, DataSource = OtherPump, LegacyId = "another-bolus",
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
                await _service.UpdateTreatmentAsync(carbs, sent);
                break;
            case "socket":
                var socket = new TreatmentSocketCollection(
                    _service, new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
                    NullLogger<TreatmentSocketCollection>.Instance);
                (await (await socket.FindAsync(carbs, default))!.ChangeAsync(new JsonObject { ["carbs"] = 40 }, [], default)).Should().BeTrue();
                break;
            case "take back":
                await _service.UpdateTreatmentAsync(carbs, Invalid(sent, carbs));
                break;
            case "delete":
                await _service.DeleteTreatmentAsync(carbs);
                break;
            case "insulin sent again":
                sent.Insulin = 3;
                await UploadAsync(sent);
                break;
            default:
                sent.Insulin = write == "insulin" ? 3 : 1;
                await _service.UpdateTreatmentAsync(carbs, sent);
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

    private async Task WriteCarbsByAsync(string write, string id)
    {
        var sent = Resent(Dose("Carb Correction", Relay), id, 20);
        switch (write)
        {
            case "edit":
                await _service.UpdateTreatmentAsync(id, sent);
                break;
            case "send again":
                await UploadAsync(sent);
                break;
            case "patch":
                await _service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { carbs = 20 }));
                break;
            case "take back":
                await _service.UpdateTreatmentAsync(id, Invalid(sent, id));
                break;
            case "send invalid":
                await _service.CreateTreatmentsAsync([Invalid(sent, id)]);
                break;
            default:
                await _service.DeleteTreatmentAsync(id);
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
                await _service.PatchTreatmentAsync(id, write == "patch"
                    ? JsonSerializer.SerializeToElement(new { carbs = 20 })
                    : JsonSerializer.SerializeToElement(new { notes = "synthetic text" }));
            else if (write.StartsWith("send", StringComparison.Ordinal))
                await UploadAsync(sent);
            else
                await _service.UpdateTreatmentAsync(id, sent);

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
            await _service.DeleteTreatmentAsync(id);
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
        await _service.UpdateTreatmentAsync(id, Resent(Dose("Correction Bolus", Pump), id));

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

        await _service.CreateTreatmentsAsync(mealFirst ? [again, carbs] : [carbs, again]);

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
            await _service.UpdateTreatmentAsync(id, sent);
        else if (write == "patch")
            await _service.PatchTreatmentAsync(id, JsonSerializer.SerializeToElement(new { carbs = 40 }));
        else
            await UploadAsync(sent);

        await HoldsWhatReadsServeAsync();
        HoldsOnce(2.35, 40);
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
                Id = Guid.CreateVersion7(), TenantId = TenantId, CorrelationId = shown.CorrelationId, Insulin = 1, Timestamp = shown.Timestamp,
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
        await _service.UpdateTreatmentAsync("entered-beside", sent);
        Forget();

        await _service.DeleteTreatmentAsync("entered-beside");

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
                await _service.UpdateTreatmentAsync(key, Resent(again, key));
                break;
            case "patch":
                await _service.PatchTreatmentAsync(key, JsonSerializer.SerializeToElement(new { duration = 45 }));
                break;
        }

        await HoldsWhatReadsServeAsync();
        var served = (await ServedAsync()).Should().ContainSingle().Subject;
        served.Notes.Should().Be(write is "create" or "patch" ? "first text" : "second text");
        Wire((await _service.GetTreatmentByIdAsync(served.Id!))!).Should().Be(Wire(served));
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
            var at = At + eventType.Length * 3_600_000L;
            foreach (var taken in new[] { first, second })
            {
                var doses = new[] { Dose(eventType, first, at), Detailed(Dose(eventType, second, at)) };
                var key = doses.Single(d => d.DataSource == taken).Id!;
                foreach (var dose in doses)
                    await UploadAsync(dose);
                await HoldsWhatReadsServeAsync();
                Forget();

                if (by == "source")
                    await _service.DeleteFromSourceAsync(taken, new HashSet<string> { key });
                else if (by == "edit")
                    await _service.UpdateTreatmentAsync(key, Invalid(Dose(eventType, taken, at), key));
                else
                    await _service.CreateTreatmentsAsync([Invalid(Dose(eventType, taken, at), key)]);

                _sent.Select(s => s.Id).Should().OnlyHaveUniqueItems();
                await HoldsWhatReadsServeAsync();
                await HoldsWhatV4ReadsShowAsync();
                (await ServedAsync()).Should().ContainSingle(t => t.Mills == at);

                foreach (var left in await ServedAsync())
                    await _service.DeleteTreatmentAsync(left.Id!);
                await HoldsWhatReadsServeAsync();
                _v1.Should().BeEmpty();
            }
        }
    }

    [Fact]
    public async Task A_hidden_copy_taken_back_sends_nothing()
    {
        var shown = await UploadAsync(Dose("Correction Bolus", Pump));
        var copy = Dose("Correction Bolus", OtherPump);
        var key = copy.Id!;
        await UploadAsync(copy);
        Forget();

        await _service.DeleteFromSourceAsync(OtherPump, new HashSet<string> { key });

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

        await _service.DeleteFromSourceAsync(OtherPump, new HashSet<string> { key });

        _sent.Should().Equal(("update", meal));
        (await ServedAsync()).Should().ContainSingle().Which.AbsorptionTime.Should().BeNull();
        await HoldsWhatReadsServeAsync(meal);
    }

    [Fact]
    public async Task A_dose_taken_back_by_its_sync_identifier_alone_is_deleted_under_the_id_clients_hold()
    {
        var held = await UploadAsync(Unnamed());
        Forget();

        await _service.CreateTreatmentsAsync([Invalid(Unnamed(), id: null)]);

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

        await _service.CreateTreatmentsAsync([Invalid(Dose("Carb Correction", OtherPump), key)]);

        _sent.Where(s => s.Action == "delete").Should().HaveCount(keyedApart ? 0 : 1);
        await HoldsWhatReadsServeAsync();
        await HoldsWhatV4ReadsShowAsync();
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

        await _service.CreateTreatmentsAsync([Invalid(Meal(OtherPump), key)]);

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

        await _service.CreateTreatmentsAsync([replaced, Dose("Correction Bolus", Pump)]);

        (await ServedAsync()).Sum(t => t.Insulin ?? 0).Should().Be(2.35);
        await HoldsWhatReadsServeAsync();
        await HoldsWhatV4ReadsShowAsync();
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

        await _service.DeleteFromSourceAsync(goes, new HashSet<string> { key });

        (await ServedAsync()).Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
        await HoldsWhatV4ReadsShowAsync();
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
        await HoldsWhatV4ReadsShowAsync();
        var boluses = new BolusRepository(
            _contexts, DeduplicationModules.Linker(_contexts), new TestAuditActor(), NullLogger<BolusRepository>.Instance,
            new SubscribersPublisher(new SignalRRecordChangeSubscriber(_broadcast)));

        await boluses.BulkUpsertReplacingAsync(
            [new Bolus { LegacyId = "taken-over", Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime, Insulin = 2.35, DataSource = OtherPump }],
            [new ReplacedRecords([key], "test", WithCopies: false, AsWriter: false, Kept: [])],
            WriteOrigin.Live);

        (await ShownRowsAsync()).Should().ContainSingle();
        await HoldsWhatV4ReadsShowAsync();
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
        await _service.CreateV1TreatmentsAsync([split]);

        (await ServedAsync()).Should().HaveCount(2);
        await HoldsWhatReadsServeAsync();
        await HoldsWhatV4ReadsShowAsync();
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
            await _service.UpdateTreatmentAsync(key, retyped);
        else
            await _service.CreateTreatmentsAsync([retyped]);

        _sent.Select(s => s.Id).Should().OnlyHaveUniqueItems();
        _writeBack.Should().ContainSingle();
        await HoldsWhatReadsServeAsync();
        await HoldsWhatV4ReadsShowAsync();

        Treatment Typed(string eventType)
        {
            var treatment = Dose(eventType == UndosedWizard ? "Bolus Wizard" : eventType, Pump);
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
        await _service.UpdateTreatmentAsync(key, retyped);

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

        await _service.CreateTreatmentsAsync([Resent(Dose("Correction Bolus", Pump), key)], WriteOrigin.Backfill);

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
        var writer = Writer(new Between(Step.BeforeTheLink, async () =>
        {
            await _service.CreateTreatmentsAsync([Dose(eventType, backfilled)], WriteOrigin.Backfill);
            _sent.Should().BeEmpty();
            _v4.Should().BeEmpty();
        }));

        await writer.CreateTreatmentsAsync([Dose(eventType, live)]);

        _sent.Should().ContainSingle().Which.Action.Should().Be("create");
        await HoldsWhatReadsServeAsync();
        await HoldsWhatV4ReadsShowAsync();
    }

    /// <summary>A client may have read what a backfill stored before the write began.</summary>
    [Fact]
    public async Task A_dose_backfilled_before_the_live_write_is_not_created_again()
    {
        await _service.CreateTreatmentsAsync([Dose("Correction Bolus", Pump)], WriteOrigin.Backfill);
        await ReloadAsync();

        await UploadAsync(Dose("Correction Bolus", OtherPump));

        _sent.Should().BeEmpty();
        await HoldsWhatReadsServeAsync();
    }

    /// <summary>Two live writes stored the dose before the backfill linked it; the first to link tells of it.</summary>
    [Fact]
    public async Task A_dose_two_live_writes_join_after_a_backfill_is_created_once()
    {
        var second = Writer(new Between(Step.BeforeTheLink, () =>
            _service.CreateTreatmentsAsync([Dose("Correction Bolus", Pump)], WriteOrigin.Backfill)));
        var first = Writer(new Between(Step.BeforeTheLink, () =>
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
        var writer = Writer(new Between(Step.BeforeTheEvent, () => UploadAsync(Dose(eventType, Pump))));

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
            Step.BeforeTheLink, async () => announced = await UploadAsync(Dose("Correction Bolus", Pump))));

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
        var writer = Writer(new Between(Step.BeforeTheLink, async () => announced = await UploadAsync(Meal(linkedFirst))));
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
            Step.BeforeTheLink, async () => announced = await UploadAsync(Dose("Correction Bolus", Relay))));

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
            await _service.PatchTreatmentAsync(relayed, JsonSerializer.SerializeToElement(
                new { duration = 60, created_at = start.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") }));
        else
            await _service.UpdateTreatmentAsync(
                relayed, Lasting(Dose("Temp Basal", Pump, start.ToUnixTimeMilliseconds()), relayed, minutes: 60));

        _sent.Should().Equal(("update", relayed));
        _writeBack.Should().Equal(("update", own));
        await HoldsWhatReadsServeAsync(relayed);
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

        var answered = (await _service.CreateTreatmentsAsync(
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

    private async Task<List<Treatment>> ServedAsync() => [.. await _service.GetTreatmentsAsync(find: null, count: 100)];

    /// <summary>Stores carbs of <paramref name="source"/> beside the one stored bolus, under a key of their own.</summary>
    private async Task<Guid> AddCarbsAsync(double grams, string source)
    {
        await using var db = await _contexts.CreateAsync();
        var bolus = await db.Boluses.AsNoTracking().SingleAsync();
        var carbs = new CarbIntakeRepository(
            _contexts, DeduplicationModules.Linker(_contexts), new TestAuditActor(), NullLogger<CarbIntakeRepository>.Instance);
        return (await carbs.CreateAsync(new CarbIntake
        {
            Timestamp = bolus.Timestamp, CorrelationId = bolus.CorrelationId, Carbs = grams, DataSource = source, LegacyId = "entered-beside",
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

    private async Task<string> UploadAsync(Treatment treatment) =>
        (await _service.CreateTreatmentsAsync([treatment])).Single().Id!;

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
        var documents = (await _service.GetTreatmentsAsync(find: null, count: 100)).ToList();
        _v1.Clear();
        _v3.Clear();
        foreach (var document in documents)
        {
            _v1.Add((document.Id!, Wire(document)));
            _v3[document.Id!] = Wire(document);
        }

        _v4.Clear();
        _v4.UnionWith(await ShownRowsAsync());
        Forget();
    }

    private static Guid V4Id(object payload)
    {
        var json = JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web);
        return (json.TryGetProperty("id", out var id) ? id : json.GetProperty("doc").GetProperty("id")).GetGuid();
    }

    private async Task<List<Guid>> ShownRowsAsync()
    {
        await using var db = await _contexts.CreateAsync();
        return
        [
            .. await db.Boluses.AsNoTracking().Where(r => !r.IsDuplicate).Select(r => r.Id).ToListAsync(),
            .. await db.CarbIntakes.AsNoTracking().Where(r => !r.IsDuplicate).Select(r => r.Id).ToListAsync(),
            .. await db.Notes.AsNoTracking().Where(r => !r.IsDuplicate).Select(r => r.Id).ToListAsync(),
            .. await db.TempBasals.AsNoTracking().Where(r => !r.IsDuplicate).Select(r => r.Id).ToListAsync(),
            .. await db.BolusCalculations.AsNoTracking().Where(r => !r.IsDuplicate).Select(r => r.Id).ToListAsync(),
        ];
    }

    private async Task HoldsWhatV4ReadsShowAsync() =>
        _v4.Should().BeEquivalentTo(await ShownRowsAsync(), "a v4 list applied each event");

    /// <summary>
    /// A client that held <paramref name="before"/> and reads only the changes since <paramref name="since"/> holds
    /// what a read serves: by history, or by a <c>srvModified</c> search, which serves no deleted treatment.
    /// </summary>
    private async Task HistoryLeavesWhatReadsServeAsync(IReadOnlyList<Treatment> before, long since)
    {
        var history = (await _service.GetTreatmentsModifiedSinceAsync(since, 500)).ToList();
        var search = await _service.QueryTreatmentsAsync(new TreatmentQuery
        {
            Find = $"find[srvModified][$gt]={since}", Count = 100, SortField = ReadSortField.SrvModified,
            ReverseResults = true, IncludesDeletedWhenNamed = false,
        });
        var served = (await _service.GetTreatmentsAsync(find: null, count: 100)).ToDictionary(t => t.Id!, t => (t.Insulin, t.Carbs));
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
        var served = (await _service.GetTreatmentsAsync(find: null, count: 100)).ToList();
        if (only is not null)
            served.Should().ContainSingle().Which.Id.Should().Be(only);

        var documents = served.Select(Wire).ToList();
        _v1.Select(d => d.Json).Should().BeEquivalentTo(documents, "a v1 client applied each delta");
        _v3.Values.Should().BeEquivalentTo(documents, "a v3 client applied each storage event");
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

    private enum Step { BeforeTheLink, BeforeTheEvent }

    /// <summary>What another request does while a write is at <paramref name="Step"/>, once.</summary>
    private sealed record Between(Step Step, Func<Task> Act)
    {
        private bool _done;

        public async Task ReachedAsync(Step step)
        {
            if (step != Step || _done)
                return;
            _done = true;
            Task act;
            // Another request holds none of this one's ambient state.
            using (ExecutionContext.SuppressFlow())
                act = Task.Run(Act);
            await act;
        }
    }

    /// <summary>Stands between a write's commit and its links.</summary>
    private sealed class InterruptedLinker(IDuplicateLinker linker, Between? between) : IDuplicateLinker
    {
        public async Task<DeduplicationBatchResult> DeduplicateBatchAsync(
            RecordType recordType, IReadOnlyList<DeduplicationInput> records, CancellationToken ct = default)
        {
            if (between is not null)
                await between.ReachedAsync(Step.BeforeTheLink);
            return await linker.DeduplicateBatchAsync(recordType, records, ct);
        }
    }

    /// <summary>Stands between a write's links and its treatment events.</summary>
    private sealed class InterruptedAnnouncement(Between? between) : IRecordChangeSubscriber
    {
        public RecordChangeStage Stage => RecordChangeStage.Announce;

        public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct) =>
            between is not null && batch.Changes.Any(change => change.Created.Count > 0)
                ? between.ReachedAsync(Step.BeforeTheEvent)
                : Task.CompletedTask;
    }
}
