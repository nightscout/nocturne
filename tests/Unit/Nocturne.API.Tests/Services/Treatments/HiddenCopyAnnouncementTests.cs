using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Data.Repositories.V4;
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
    private readonly List<(string Id, string Json)> _v1 = [];
    private readonly Dictionary<string, string> _v3 = [];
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

        var contexts = _db.CreateContext(TenantId).AsFactory();
        var linker = DeduplicationModules.Linker(contexts);
        var audit = new TestAuditActor();
        var hiddenCopies = new HiddenTreatmentCopies();
        var changes = new SubscribersPublisher(hiddenCopies);
        var boluses = new BolusRepository(contexts, linker, audit, NullLogger<BolusRepository>.Instance, changes);
        var carbs = new CarbIntakeRepository(contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance, changes);
        var checks = new BGCheckRepository(contexts, linker, audit, NullLogger<BGCheckRepository>.Instance, changes);
        var notes = new NoteRepository(contexts, linker, audit, NullLogger<NoteRepository>.Instance, changes);
        var events = new DeviceEventRepository(contexts, linker, audit, NullLogger<DeviceEventRepository>.Instance, changes);
        var tempBasals = new TempBasalRepository(contexts, linker, audit, NullLogger<TempBasalRepository>.Instance, changes);
        var calculations = new BolusCalculationRepository(contexts, linker, audit, NullLogger<BolusCalculationRepository>.Instance, changes);
        var decomposer = TreatmentDecomposerDoubles.Build(
            contexts, bolus: boluses, tempBasal: tempBasals, carbIntake: carbs, bgCheck: checks, note: notes,
            deviceEvent: events, bolusCalculation: calculations, foods: foods.Object, audit: audit);
        _service = WritingTreatmentService.Over(
            decomposer, tempBasals, boluses, carbs, checks, notes, events, calculations, contexts, foods.Object,
            new CompositeDataEventSink<Treatment>([new SignalRTreatmentEventSink(broadcast.Object), writeBack.Object]),
            hiddenCopies);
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

    /// <summary>
    /// The insulin stays counted once. The carbs a client holds apart stay until its next read, since no write
    /// that hides a copy sends a delete.
    /// </summary>
    [Fact]
    public async Task A_resent_meal_without_its_carbs_sends_no_second_dose()
    {
        var bolus = await UploadAsync(Dose("Correction Bolus", Pump));
        var meal = Meal(OtherPump);
        var key = meal.Id;
        await UploadAsync(meal);
        var held = _v1.Select(d => d.Id).ToList();
        Forget();

        await UploadAsync(Resent(Dose("Correction Bolus", OtherPump), key));

        _sent.Should().NotContain(s => s.Action != "update" || s.Id != bolus);
        _v1.Select(d => d.Id).Should().Equal(held);
        _v3.Keys.Should().BeEquivalentTo(held);
        (await _service.GetTreatmentsAsync(find: null, count: 100)).Should().ContainSingle().Which.Id.Should().Be(bolus);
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

    private Treatment Dose(string eventType, string source, long? at = null) => new()
    {
        Id = $"65f0a1b2c3d4e5f6{++_uploads:x8}",
        EventType = eventType,
        Mills = at ?? At,
        Insulin = eventType == "Carb Correction" ? null : 2.35,
        Carbs = eventType == "Correction Bolus" ? null : 24,
        DataSource = source,
    };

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

    private void Forget()
    {
        _sent.Clear();
        _writeBack.Clear();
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
}
