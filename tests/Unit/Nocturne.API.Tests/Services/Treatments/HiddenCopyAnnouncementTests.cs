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
using Nocturne.Core.Models.Authorization;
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
    private readonly List<(string Id, string Json)> _v1 = [];
    private readonly Dictionary<string, string> _v3 = [];
    private readonly INocturneDbContextFactory _contexts;
    private readonly ITreatmentFoodService _foods;
    private readonly IDataEventSink<Treatment> _events;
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
            .Callback(() => _sent.Add(("delete", ""))).Returns(Task.CompletedTask);

        var writeBack = new Mock<IDataEventSink<Treatment>>();
        writeBack.Setup(s => s.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Treatment>, CancellationToken>((items, _) => _writeBack.AddRange(items.Select(t => ("create", t.Id!))))
            .Returns(Task.CompletedTask);
        writeBack.Setup(s => s.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()))
            .Callback<Treatment, CancellationToken>((item, _) => _writeBack.Add(("update", item.Id!)))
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
        var audit = new TestAuditActor { AuthType = nameof(AuthType.ApiKey), TokenId = Credential };
        var hiddenCopies = new HiddenTreatmentCopies();
        var changes = new SubscribersPublisher(hiddenCopies, new InterruptedAnnouncement(between));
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
    /// <param name="keyed">Whether the carbs are stored under the meal's id, under one of their own, or under none.</param>
    [Theory]
    [InlineData("meal")]
    [InlineData("own")]
    [InlineData("none")]
    public async Task A_resent_meal_without_its_carbs_sends_no_second_dose(string keyed)
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var held = _v1.Select(d => d.Id).ToList();
        var carbs = held.Single(id => id != bolus);
        if (keyed != "meal")
            await KeyCarbsAsync(keyed == "own" ? "carbs-of-their-own" : null);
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

        (await _service.GetTreatmentsAsync(find: null, count: 100)).Should().ContainSingle().Which.Id.Should().Be(bolus);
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
            await Act();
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

        public Task<DeduplicationBatchResult> RelinkAsync(
            RecordType recordType, IReadOnlyList<DeduplicationInput> records, CancellationToken ct = default) =>
            linker.RelinkAsync(recordType, records, ct);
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
