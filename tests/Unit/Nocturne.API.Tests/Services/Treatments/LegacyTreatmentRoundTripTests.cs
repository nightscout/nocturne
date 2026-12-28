using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.V4;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Configuration;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A legacy treatment through the v1/v3 service path, decomposed into V4 records and read back:
/// one document per upload, under the event type it was uploaded with, as Nightscout serves it.
/// </summary>
[Trait("Category", "Unit")]
public class LegacyTreatmentRoundTripTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string At = "2026-01-01T12:00:00.000Z";

    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TreatmentReadService _store;
    private readonly TreatmentService _service;
    private readonly BolusRepository _bolusRepo;
    private readonly NoteRepository _noteRepo;
    private readonly BolusCalculationRepository _calculations;

    public LegacyTreatmentRoundTripTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();

        IAuditContext caller = new AuditContext
        {
            SubjectId = Guid.Parse("00000000-0000-0000-0000-0000000000aa"),
            SubjectName = "uploader",
            AuthType = "ApiSecret",
            Endpoint = "POST /api/v1/treatments",
        };

        var dedup = new Mock<IDuplicateLinker>().Object;
        var ctxFactory = new TestNocturneDbContextFactory(_context);
        var bolusRepo = _bolusRepo = new BolusRepository(ctxFactory, dedup, caller, NullLogger<BolusRepository>.Instance);
        var carbRepo = new CarbIntakeRepository(ctxFactory, dedup, caller, NullLogger<CarbIntakeRepository>.Instance);
        var bgCheckRepo = new BGCheckRepository(ctxFactory, dedup, caller, NullLogger<BGCheckRepository>.Instance);
        var noteRepo = _noteRepo = new NoteRepository(ctxFactory, dedup, caller, NullLogger<NoteRepository>.Instance);
        var deviceEventRepo = new DeviceEventRepository(ctxFactory, dedup, caller, NullLogger<DeviceEventRepository>.Instance);
        var bolusCalcRepo = _calculations = new BolusCalculationRepository(ctxFactory, dedup, caller, NullLogger<BolusCalculationRepository>.Instance);

        var tempBasalRepo = new TempBasalRepository(ctxFactory, dedup, caller, NullLogger<TempBasalRepository>.Instance);

        var foods = new Mock<ITreatmentFoodService>();
        foods
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var devices = new Mock<IDeviceService>().AnswersBatchFormsPerRecord();
        devices
            .Setup(s => s.ResolveAsync(
                It.IsAny<V4Models.DeviceCategory>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid?)null);

        var decomposer = TreatmentDecomposerDoubles.Build(
            _context.AsFactory(),
            bolus: bolusRepo, tempBasal: tempBasalRepo,
            carbIntake: carbRepo, bgCheck: bgCheckRepo, note: noteRepo, deviceEvent: deviceEventRepo, bolusCalculation: bolusCalcRepo,
            foods: foods.Object,
            devices: devices.Object,
            audit: caller);

        var projection = new V4ToLegacyProjectionService(
            TestLegacyRepositories.Of(
                boluses: bolusRepo,
                carbIntakes: carbRepo,
                bgChecks: bgCheckRepo,
                notes: noteRepo,
                deviceEvents: deviceEventRepo,
                tempBasals: tempBasalRepo,
                bolusCalculations: bolusCalcRepo,
                profileActivations: ProfileActivationTestDeps.Repository(_context)),
            foods.Object,
            _context.AsFactory(),
            NullLogger<V4ToLegacyProjectionService>.Instance);


        _store = new TreatmentReadService(
            projection,
            decomposer,
            TestLegacyRepositories.Of(
                tempBasals: tempBasalRepo,
                boluses: bolusRepo,
                carbIntakes: carbRepo,
                bgChecks: bgCheckRepo,
                notes: noteRepo,
                deviceEvents: deviceEventRepo,
                bolusCalculations: bolusCalcRepo,
                profileActivations: ProfileActivationTestDeps.Repository(_context)),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            NullLogger<TreatmentReadService>.Instance);

        _service = new TreatmentService(
            _store, decomposer, Mock.Of<ITreatmentCache>(), Mock.Of<IDataEventSink<Treatment>>(),
            NullLogger<TreatmentService>.Instance, Processing);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task<Treatment> UploadAsync(string json) =>
        (await _service.CreateTreatmentsAsync([JsonSerializer.Deserialize<Treatment>(json)!])).Single();

    private async Task<List<Treatment>> ReadAsync(string? find = null) =>
        (await _service.GetTreatmentsAsync(find, count: 100)).ToList();

    private static string Upload(
        string eventType, double? insulin = null, double? carbs = null, string? notes = null,
        double? glucose = null, string at = At) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["eventType"] = eventType,
            ["created_at"] = at,
            ["insulin"] = insulin,
            ["carbs"] = carbs,
            ["glucose"] = glucose,
            ["notes"] = notes,
        }.Where(kv => kv.Value is not null).ToDictionary());

    #region Every other top-level field is served as it was uploaded

    private static JsonElement Served(Treatment treatment) => JsonSerializer.SerializeToElement(treatment);

    private static string UploadWith(string eventType, string own, string extra) =>
        $$"""{"eventType":"{{eventType}}","created_at":"{{At}}",{{own}},{{extra}}}""";

    public static TheoryData<string, string, string> Leftovers
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            (string EventType, string Own)[] kinds =
            [
                ("Correction Bolus", "\"insulin\":1.5"), ("Meal Bolus", "\"insulin\":1.5,\"carbs\":20"), ("Carb Correction", "\"carbs\":20"),
                ("BG Check", "\"glucose\":120"), ("Note", "\"notes\":\"x\""), ("Site Change", "\"notes\":\"x\""),
                ("Bolus Wizard", "\"bloodGlucoseInput\":120"), ("Temp Basal", "\"absolute\":0.8,\"duration\":30"),
                ("Profile Switch", "\"profile\":\"Day\",\"duration\":0"),
            ];
            foreach (var (eventType, own) in kinds)
            {
                foreach (var extra in (string[])["\"remoteAddress\":\"caregiver\"", "\"madeUp\":{\"a\":[1,2.5,\"b\"]}", "\"fpuID\":\"group-1\"",
                    "\"userEnteredAt\":\"2026-01-01T11:59:00Z\"", "\"bolusCalculatorResult\":\"{}\"", "\"insulinType\":\"Fiasp\"", "\"automatic\":true", "\"type\":\"NORMAL\""])
                    data.Add(eventType, own, extra);
            }

            data.Add("Correction Bolus", "\"insulin\":1.5", "\"programmed\":2");
            data.Add("Correction Bolus", "\"insulin\":1.5", "\"unabsorbed\":0.4");
            data.Add("Correction Bolus", "\"insulin\":1.5", "\"isSMB\":true");
            data.Add("Correction Bolus", "\"insulin\":1.5", "\"isSMB\":false");
            data.Add("Correction Bolus", "\"insulin\":1.5", "\"insulinInjections\":\"[1.5]\"");
            data.Add("Meal Bolus", "\"insulin\":1.5,\"carbs\":20", "\"programmed\":2");
            data.Add("Temp Basal", "\"absolute\":0.8,\"duration\":30", "\"rawRate\":0.8");
            data.Add("Temp Basal", "\"absolute\":0.8,\"duration\":30", "\"rawDuration\":30");
            data.Add("Temp Basal", "\"percent\":50,\"duration\":30", "\"extendedEmulated\":{\"enteredinsulin\":0.4}");
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Leftovers))]
    public async Task AField_NoColumnHolds_IsServedAsUploaded_AndSurvivesAPatchOfAnother(string eventType, string own, string extra)
    {
        using var sent = JsonDocument.Parse("{" + extra + "}");
        var field = sent.RootElement.EnumerateObject().Single();
        await UploadAsync(UploadWith(eventType, own, extra));

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        Served(served).GetProperty(field.Name).GetRawText().Should().Be(field.Value.GetRawText());

        await _service.PatchTreatmentAsync(served.Id!, JsonDocument.Parse("""{"enteredBy":"someone"}""").RootElement);

        var patched = (await ReadAsync()).Should().ContainSingle().Subject;
        patched.EnteredBy.Should().Be("someone");
        Served(patched).GetProperty(field.Name).GetRawText().Should().Be(field.Value.GetRawText());
    }

    /// <summary>v1 serves the parts of a recommendation and has no field for the whole of it.</summary>
    [Theory]
    [InlineData("tconnectsync-connector", 3.14, 0.64, """{"notes":"x"}""", 3.14, 0.64)]
    [InlineData("tconnectsync-connector", 3.14, null, """{"notes":"x"}""", 3.14, null)]
    [InlineData(null, 2.0, null, """{"notes":"x"}""", 2.0, null)]
    [InlineData("tconnectsync-connector", 3.14, 0.64, """{"insulinRecommendationForCorrection":1}""", 3.5, 1.0)]
    [InlineData(null, 5.0, null, """{"insulinRecommendationForCorrection":1}""", 3.5, 1.0)]
    [InlineData(null, 5.0, 1.0, """{"insulinRecommendationForCorrection":null}""", null, null)]
    public async Task ARecommendation_SurvivesAPatchThatLeavesItsPartsAsServed(
        string? source, double recommended, double? forCorrection, string patch, double? keptRecommended, double? keptForCorrection)
    {
        await _calculations.CreateAsync(new V4Models.BolusCalculation
        {
            LegacyId = "6a0000000000000000000001",
            Timestamp = DateTime.Parse(At, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime(),
            DataSource = source,
            InsulinRecommendation = recommended,
            InsulinRecommendationForCarbs = 2.5,
            InsulinRecommendationForCorrection = forCorrection,
        }, WriteOrigin.Live);
        var id = (await ReadAsync()).Should().ContainSingle().Subject.Id!;

        await _service.PatchTreatmentAsync(id, JsonDocument.Parse(patch).RootElement);

        var stored = _context.BolusCalculations.AsNoTracking().Single();
        (stored.InsulinRecommendation, stored.InsulinRecommendationForCorrection, stored.InsulinRecommendationForCarbs)
            .Should().Be((keptRecommended, keptForCorrection, 2.5));
    }

    /// <summary>A record a v4 client wrote has no legacy id, so v1 names it by its row.</summary>
    [Fact]
    public async Task TheWholeRecommendationOfAV4Client_IsNotServedAsACorrection_AndSurvivesAPatchOfAnotherField()
    {
        await _calculations.CreateAsync(new V4Models.BolusCalculation
        {
            Timestamp = DateTime.Parse(At, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime(),
            InsulinRecommendation = 5,
        }, WriteOrigin.Live);
        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        served.InsulinRecommendationForCorrection.Should().BeNull();

        await _service.PatchTreatmentAsync(served.Id!, JsonDocument.Parse("""{"notes":"x"}""").RootElement);

        var stored = _context.BolusCalculations.AsNoTracking().Where(c => c.DeletedAt == null).ToList().Should().ContainSingle().Subject;
        (stored.InsulinRecommendation, stored.InsulinRecommendationForCorrection).Should().Be((5, null));
        MongoObjectId.IsStoredRowId(stored.LegacyId).Should().BeTrue("the migration knows an edited record of a client by it");
    }

    /// <summary>A bolus and its calculation are one treatment in v1.</summary>
    [Fact]
    public async Task ARecommendation_ServedWithItsBolus_SurvivesAPatchOfAnotherField()
    {
        var at = DateTime.Parse(At, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime();
        var group = Guid.CreateVersion7();
        await _bolusRepo.CreateAsync(new V4Models.Bolus
        {
            LegacyId = "tandem_bolus_7",
            SyncIdentifier = "tandem_bolus_7",
            DataSource = "tconnectsync-connector",
            Timestamp = at,
            CorrelationId = group,
            Insulin = 3.14,
        }, WriteOrigin.Live);
        await _calculations.CreateAsync(new V4Models.BolusCalculation
        {
            LegacyId = "tandem_boluscalc_7",
            DataSource = "tconnectsync-connector",
            Timestamp = at,
            CorrelationId = group,
            InsulinRecommendation = 3.14,
            InsulinRecommendationForCarbs = 2.5,
            InsulinRecommendationForCorrection = 0.64,
        }, WriteOrigin.Live);
        var served = (await ReadAsync()).Single(t => t.InsulinRecommendationForCarbs is not null);
        served.InsulinRecommendationForCorrection.Should().Be(0.64);

        await _service.PatchTreatmentAsync(served.Id!, JsonDocument.Parse("""{"notes":"x"}""").RootElement);

        _context.BolusCalculations.AsNoTracking().Where(c => c.DeletedAt == null).ToList()
            .Should().ContainSingle().Which.Should().Match<Nocturne.Infrastructure.Data.Entities.V4.BolusCalculationEntity>(c =>
                c.InsulinRecommendation == 3.14 && c.InsulinRecommendationForCorrection == 0.64 && c.InsulinRecommendationForCarbs == 2.5);
    }

    /// <summary>Left as it was, the field would say the dose the edit replaced.</summary>
    [Theory]
    [InlineData("Correction Bolus", "\"insulin\":1.5", "insulinInjections", "\"[1.5]\"", """{"insulin":2}""")]
    [InlineData("Temp Basal", "\"absolute\":0.8,\"duration\":30", "rawRate", "0.8", """{"absolute":1.1,"rate":1.1}""")]
    [InlineData("Temp Basal", "\"absolute\":0.8,\"duration\":30", "rawRate", "0.8", """{"absolute":1.1}""")]
    [InlineData("Temp Basal", "\"absolute\":0.8,\"duration\":30", "rawDuration", "30", """{"duration":10}""")]
    [InlineData("Correction Bolus", "\"insulin\":1.5", "isSMB", "true", """{"automatic":false}""")]
    public async Task AFieldThatRestatesTheDose_GoesWhenAnEditChangesIt(
        string eventType, string own, string name, string value, string patch)
    {
        await UploadAsync(UploadWith(eventType, own, $"\"{name}\":{value}"));
        var id = (await ReadAsync()).Single().Id!;

        await _service.PatchTreatmentAsync(id, JsonDocument.Parse(patch).RootElement);

        Served((await ReadAsync()).Should().ContainSingle().Subject).TryGetProperty(name, out _).Should().BeFalse();
    }

    /// <summary>Served, any of them would make the bolus automatic again when a client sends it back.</summary>
    [Theory]
    [InlineData("SMB", "\"insulin\":1.5", "\"madeUp\":1", "Correction Bolus")]
    [InlineData("SMB ", "\"insulin\":1.5", "\"madeUp\":1", "Correction Bolus")]
    [InlineData("Automatic Bolus", "\"insulin\":1.5", "\"madeUp\":1", "Correction Bolus")]
    [InlineData("SMB", "\"insulin\":1.5,\"carbs\":20", "\"madeUp\":1", "Meal Bolus")]
    [InlineData("Correction Bolus", "\"insulin\":1.5", "\"type\":\"SMB\"", "Correction Bolus")]
    [InlineData("Correction Bolus", "\"insulin\":1.5", "\"type\":\"SMB\",\"app\":\"AAPS\"", "Correction Bolus")]
    [InlineData("Correction Bolus", "\"insulin\":1.5", "\"isBasalInsulin\":true", "Correction Bolus")]
    public async Task ABolusMadeManualThroughTheV4Record_IsNoLongerServedAsAnSmb_AndSurvivesAPatchOfAnotherField(
        string eventType, string own, string extra, string servedAs)
    {
        await UploadAsync(UploadWith(eventType, own, extra));
        var before = (await ReadAsync()).Should().ContainSingle().Subject;
        (before.EventType, before.Automatic).Should().Be((eventType, true));
        await using (var ctx = _db.CreateContext())
        {
            var bolus = await ctx.Boluses.SingleAsync();
            (bolus.Automatic, bolus.BolusKind) = (false, nameof(V4Models.BolusKind.Manual));
            await ctx.SaveChangesAsync();
        }

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.EventType, served.Automatic, served.BolusType).Should().Be((servedAs, false, null));

        await _service.PatchTreatmentAsync(served.Id!, JsonDocument.Parse("""{"enteredBy":"someone"}""").RootElement);

        var patched = (await ReadAsync()).Should().ContainSingle().Subject;
        (patched.EnteredBy, patched.Automatic).Should().Be(("someone", false));
    }

    [Fact]
    public async Task ADoseEditedThroughTheV4Record_LeavesNoFieldThatRestatesTheOldOne()
    {
        await UploadAsync(UploadWith("Correction Bolus", "\"insulin\":1.5", "\"insulinInjections\":\"[1.5]\",\"madeUp\":1"));
        await using (var ctx = _db.CreateContext())
        {
            (await ctx.Boluses.SingleAsync()).Insulin = 3;
            await ctx.SaveChangesAsync();
        }

        var served = Served((await ReadAsync()).Should().ContainSingle().Subject);
        served.TryGetProperty("insulinInjections", out _).Should().BeFalse();
        served.GetProperty("madeUp").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task AResendWithoutTheField_DropsIt()
    {
        const string id = "65a1b2c3d4e5f60718293a4b";
        await UploadAsync(UploadWith("Correction Bolus", $"\"_id\":\"{id}\",\"insulin\":1.5", "\"madeUp\":1"));
        await UploadAsync(UploadWith("Correction Bolus", $"\"_id\":\"{id}\",\"insulin\":1.5", "\"other\":2"));

        var served = Served((await ReadAsync()).Should().ContainSingle().Subject);
        served.TryGetProperty("madeUp", out _).Should().BeFalse();
        served.GetProperty("other").GetInt32().Should().Be(2);
    }

    #endregion

    #region Notes are served on the treatment they were uploaded with (#2308)

    [Theory]
    [InlineData("Correction Bolus", 2.0, null)]
    [InlineData("Meal Bolus", 3.5, 40.0)]
    [InlineData("Carb Correction", null, 20.0)]
    public async Task RecordWithNotes_ReadsBackAsOneTreatmentCarryingItsNotes(
        string eventType, double? insulin, double? carbs)
    {
        await UploadAsync(Upload(eventType, insulin, carbs, notes: "after the walk"));

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        served.EventType.Should().Be(eventType);
        served.Insulin.Should().Be(insulin);
        served.Carbs.Should().Be(carbs);
        served.Notes.Should().Be("after the walk");
    }

    [Fact]
    public async Task BgCheckWithNotes_ReadsBackAsOneTreatmentCarryingItsNotes()
    {
        await UploadAsync(Upload("BG Check", glucose: 120, notes: "finger stick"));

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        served.EventType.Should().Be("BG Check");
        served.Notes.Should().Be("finger stick");
    }

    [Fact]
    public async Task NoteTreatment_StillReadsBackAsItsOwnTreatment()
    {
        await UploadAsync(Upload("Note", notes: "site sore"));

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.EventType, served.Notes).Should().Be(("Note", "site sore"));
    }

    [Fact]
    public async Task RecordWithNotes_KeepsItsV4Note()
    {
        await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "after the walk"));

        await using var ctx = _db.CreateContext();
        var bolus = ctx.Boluses.Single();
        var note = ctx.Notes.Should().ContainSingle().Subject;
        (note.Text, note.CorrelationId).Should().Be(("after the walk", bolus.CorrelationId));
    }

    [Fact]
    public async Task RecordsWithNotes_CountAsOneTreatmentEach()
    {
        await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "one"));
        await UploadAsync(Upload("Carb Correction", carbs: 30, notes: "two", at: "2026-01-01T11:00:00.000Z"));
        await UploadAsync(Upload("Note", notes: "three", at: "2026-01-01T10:00:00.000Z"));

        (await _store.CountAsync()).Should().Be(3);
        (await _store.CountAsync("find[notes][$exists]=true")).Should().Be(3);
    }

    [Fact]
    public async Task RecordWithNotes_HistoryServesOneTreatmentCarryingItsNotes()
    {
        await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "after the walk"));

        var history = (await _service.GetTreatmentsModifiedSinceAsync(0)).ToList();
        var served = history.Where(t => t.IsValid != false).Should().ContainSingle().Subject;
        (served.EventType, served.Insulin, served.Notes).Should().Be(("Correction Bolus", 2.0, "after the walk"));
    }

    /// <summary>
    /// A client that synced before notes were served on their record holds the Note as a treatment
    /// of its own; history tombstones it whenever it moves.
    /// </summary>
    [Fact]
    public async Task RecordWithNotes_HistoryTombstonesTheNoteUnderItsOwnId()
    {
        await UploadAsync(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["eventType"] = "Correction Bolus",
            ["created_at"] = At,
            ["insulin"] = 2.0,
            ["notes"] = "after the walk",
            ["syncIdentifier"] = "loop-sync-1",
        }));

        var history = (await _service.GetTreatmentsModifiedSinceAsync(0)).ToList();

        var tombstone = history.Where(t => t.IsValid == false).Should().ContainSingle().Subject;
        tombstone.Id.Should().Be((await NoteIdAsync()).ToString());
        (tombstone.EventType, tombstone.SyncIdentifier, tombstone.Insulin, tombstone.Notes)
            .Should().Be(("Note", (string?)null, (double?)null, (string?)null));
    }

    [Fact]
    public async Task DeviceEventWithNotes_KeepsThemOnItselfAlone()
    {
        await UploadAsync(Upload("Site Change", notes: "left arm"));

        await using (var ctx = _db.CreateContext())
            ctx.Notes.IgnoreQueryFilters().Should().BeEmpty();
        (await ReadAsync()).Should().ContainSingle().Which.Notes.Should().Be("left arm");
    }

    private async Task<Guid> NoteIdAsync()
    {
        await using var ctx = _db.CreateContext();
        return ctx.Notes.IgnoreQueryFilters().Single().Id;
    }

    private static long Stamp(IEnumerable<Treatment> treatments) =>
        treatments.Where(t => t.IsValid != false).Should().ContainSingle().Subject.SrvModified!.Value;

    [Fact]
    public async Task NotesEditedAlone_MovesTheTreatmentsStampOnEveryRead()
    {
        var created = await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "before"));
        var searched = Stamp(await ReadAsync());
        await Task.Delay(5);

        await _service.UpdateTreatmentAsync(
            created.Id!, JsonSerializer.Deserialize<Treatment>(Upload("Correction Bolus", insulin: 2.0, notes: "after"))!);

        Stamp(await ReadAsync()).Should().BeGreaterThan(searched);
        (await _service.GetTreatmentByIdAsync(created.Id!))!.SrvModified.Should().BeGreaterThan(searched);
        Stamp(await ReadAsync()).Should().Be(Stamp(await _service.GetTreatmentsModifiedSinceAsync(0)));
    }

    [Fact]
    public async Task NotesCleared_MovesTheTreatmentsStamp()
    {
        var created = await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "before"));
        var searched = Stamp(await ReadAsync());
        await Task.Delay(5);

        await _service.UpdateTreatmentAsync(
            created.Id!, JsonSerializer.Deserialize<Treatment>(Upload("Correction Bolus", insulin: 2.0))!);

        Stamp(await ReadAsync()).Should().BeGreaterThan(searched);
    }

    [Fact]
    public async Task NoteEditedInV4_IsServedOnItsTreatmentWithAMovedStamp()
    {
        await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "left arm"));
        var searched = Stamp(await ReadAsync());
        await Task.Delay(5);

        var note = (await _noteRepo.GetByIdAsync(await NoteIdAsync()))!;
        note.Text = "right arm";
        await _noteRepo.UpdateAsync(note.Id, note, WriteOrigin.Live);

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.EventType, served.Notes).Should().Be(("Correction Bolus", "right arm"));
        served.SrvModified.Should().BeGreaterThan(searched);
    }

    [Fact]
    public async Task NoteDeletedInV4_LeavesItsTreatmentWithoutNotes()
    {
        await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "after the walk"));

        await _noteRepo.DeleteAsync(await NoteIdAsync(), WriteOrigin.Live);

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.Insulin, served.Notes).Should().Be((2.0, null));
        (await _store.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task RecordDeletedInV4_LeavesItsNoteServedApart_InSearchAndHistory()
    {
        var created = await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "after the walk"));
        var cursor = (await _service.GetTreatmentsModifiedSinceAsync(0)).Max(t => t.SrvModified!.Value);
        await Task.Delay(5);

        await _bolusRepo.DeleteAsync(Guid.Parse(created.Id!), WriteOrigin.Live);

        var noteId = (await NoteIdAsync()).ToString();
        var searched = (await ReadAsync()).Should().ContainSingle().Subject;
        (searched.Id, searched.Notes).Should().Be((noteId, "after the walk"));
        (await _store.CountAsync()).Should().Be(1);

        var history = (await _service.GetTreatmentsModifiedSinceAsync(cursor)).ToList();
        history.Select(t => (t.Id, t.IsValid)).Should().BeEquivalentTo(new[]
        {
            (created.Id, (bool?)false),
            (noteId, (bool?)null),
        });
        history.Should().OnlyContain(t => t.SrvModified > cursor, "a client resumes from the last stamp it was sent");
    }

    [Theory]
    [InlineData("Site Change", "Site Change")]
    [InlineData("Bolus Wizard", "Bolus Wizard")]
    public async Task OtherRecordsWithNotes_ServeThemWithoutANoteApart(string eventType, string served)
    {
        await UploadAsync(Upload(eventType, insulin: eventType == "Bolus Wizard" ? 2.0 : null, notes: "with notes"));

        var read = await ReadAsync();
        read.Should().Contain(t => t.EventType == served)
            .And.OnlyContain(t => t.Notes == "with notes");
        (await _store.CountAsync()).Should().Be(read.Count);
    }

    [Fact]
    public async Task TempBasalWithNotes_ServesThemWithoutANoteApart()
    {
        await UploadAsync(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["eventType"] = "Temp Basal",
            ["created_at"] = At,
            ["duration"] = 30,
            ["absolute"] = 0.5,
            ["notes"] = "exercise",
        }));

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.EventType, served.Notes).Should().Be(("Temp Basal", "exercise"));
    }

    [Theory]
    [InlineData("4.962561716636022", "4.962561716636022")]
    [InlineData("30", "30")]
    [InlineData("30.0", "30")]
    public async Task ATempBasalPostedThroughV1_IsServedWithTheDurationItWasUploadedWith(string uploaded, string served)
    {
        await UploadAsync(
            $$"""{"eventType":"Temp Basal","created_at":"{{At}}","duration":{{uploaded}},"absolute":0.5}""");

        var read = (await ReadAsync()).Should().ContainSingle().Subject;

        JsonDocument.Parse(JsonSerializer.Serialize(read, NightscoutJsonOptions.Create()))
            .RootElement.GetProperty("duration").GetRawText().Should().Be(served);
    }

    [Theory]
    [InlineData("Temp Basal", """{"notes":"walk"}""", "4.962561716636022")]
    [InlineData("Temp Basal", """{"duration":10}""", "10")]
    public async Task APatchThatNamesNoDuration_LeavesTheUploadedDuration(string eventType, string patch, string served)
    {
        var created = await UploadAsync(
            $$"""{"eventType":"{{eventType}}","created_at":"{{At}}","duration":4.962561716636022,"absolute":0.5,"targetTop":120,"targetBottom":100}""");

        await _service.PatchTreatmentAsync(created.Id!, JsonDocument.Parse(patch).RootElement);

        var read = (await ReadAsync()).Should().ContainSingle().Subject;
        JsonDocument.Parse(JsonSerializer.Serialize(read, NightscoutJsonOptions.Create()))
            .RootElement.GetProperty("duration").GetRawText().Should().Be(served);
    }

    [Fact]
    public async Task APatchOfCreatedAtAlone_MovesTheTreatmentToThatTime()
    {
        var uploadedAt = DateTimeOffset.Parse(At).ToUnixTimeMilliseconds();
        var movedTo = uploadedAt + 3_600_000;
        var created = await UploadAsync(Upload("Note", notes: "walk"));

        await _service.PatchTreatmentAsync(
            created.Id!, JsonDocument.Parse("""{"created_at":"2026-01-01T13:00:00.000Z"}""").RootElement);

        (await _service.GetTreatmentsByRangeAsync(uploadedAt, uploadedAt)).Should().BeEmpty();
        var moved = (await _service.GetTreatmentsByRangeAsync(movedTo, movedTo)).Should().ContainSingle().Subject;
        (moved.Mills, moved.Created_at, moved.Notes).Should().Be((movedTo, "2026-01-01T13:00:00.000Z", "walk"));
    }

    [Theory]
    [InlineData("""{"date":1767272400000}""", 1767268800000)]
    [InlineData("""{"mills":1767272400000}""", 1767268800000)]
    [InlineData("""{"created_at":"2026-01-01T13:00:00.000Z","mills":1767276000000}""", 1767272400000)]
    public async Task APatch_IsReadAtTheTimeItsCreatedAtGives_AndAMillsItSendsGivesNone(string patch, long mills)
    {
        var created = await UploadAsync(Upload("Note", notes: "walk"));

        await _service.PatchTreatmentAsync(created.Id!, JsonDocument.Parse(patch).RootElement);

        (await ReadAsync()).Should().ContainSingle().Which.Mills.Should().Be(mills);
    }

    [Theory]
    [InlineData("""{"created_at":null}""")]
    [InlineData("""{"created_at":""}""")]
    [InlineData("""{"created_at":"not a time"}""")]
    public async Task APatchOfCreatedAtThatGivesNoTime_IsRefused_AndTheTreatmentKeepsItsTime(string patch)
    {
        var created = await UploadAsync(Upload("Note", notes: "walk"));

        var patching = () => _service.PatchTreatmentAsync(created.Id!, JsonDocument.Parse(patch).RootElement);

        await patching.Should().ThrowAsync<UnreadablePatchException>();
        (await ReadAsync()).Should().ContainSingle().Which.Mills.Should().Be(DateTimeOffset.Parse(At).ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task APatchOfCreatedAtWithAnOffset_IsStoredInUtc_WithThatOffset()
    {
        var created = await UploadAsync(Upload("Note", notes: "walk"));

        await _service.PatchTreatmentAsync(
            created.Id!, JsonDocument.Parse("""{"created_at":"2026-01-01T15:00:00+02:00"}""").RootElement);

        var moved = (await ReadAsync()).Should().ContainSingle().Subject;
        (moved.Mills, moved.Created_at, moved.UtcOffset).Should().Be((1767272400000, "2026-01-01T13:00:00.000Z", (int?)120));
    }

    [Theory]
    [InlineData("""{"reason":"walk"}""", 4.962561716636022)]
    [InlineData("""{"duration":10}""", 10)]
    public void AMergedPatch_KeepsAnUploadedDurationItDoesNotName(string patch, double merged)
    {
        var stored = new Treatment
        {
            EventType = "Temporary Target",
            Mills = 1700000000000,
            Duration = 4.962561716636022,
            DurationIsUploaded = true,
        };

        TreatmentService.ApplyJsonPatch(stored, JsonDocument.Parse(patch).RootElement, Processing);

        stored.Duration.Should().Be(merged);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    public void APatchThatIsNotAnObject_IsRefusedAsUnreadable(string patch)
    {
        var stored = new Treatment { EventType = "Note", Mills = 1700000000000 };

        var apply = () => TreatmentService.ApplyJsonPatch(stored, JsonDocument.Parse(patch).RootElement, Processing);

        apply.Should().Throw<UnreadablePatchException>();
    }

    [Fact]
    public void AMergedPatch_LeavesAComputedDurationWhole()
    {
        var stored = new Treatment { EventType = "Temp Basal", Mills = 1700000000000, Duration = 4.962561716636022 };

        TreatmentService.ApplyJsonPatch(stored, JsonDocument.Parse("""{"notes":"walk"}""").RootElement, Processing);

        stored.DurationOnWire.Should().Be(5);
        stored.DurationIsUploaded.Should().BeFalse();
        TempBasalUploadedFields.UploadedDuration(TempBasalUploadedFields.Keep(null, stored)).Should().BeNull();
    }

    [Fact]
    public async Task NotesEditedAlone_HistoryResendsTheTreatmentWithTheNewNotes()
    {
        var created = await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "before"));
        var cursor = (await _service.GetTreatmentsModifiedSinceAsync(0)).Max(t => t.SrvModified!.Value);
        await Task.Delay(5);

        await _service.UpdateTreatmentAsync(
            created.Id!, JsonSerializer.Deserialize<Treatment>(Upload("Correction Bolus", insulin: 2.0, notes: "after"))!);

        var resent = (await _service.GetTreatmentsModifiedSinceAsync(cursor))
            .Where(t => t.IsValid != false).Should().ContainSingle().Subject;
        (resent.Id, resent.Notes, resent.IsValid).Should().Be((created.Id, "after", (bool?)null));
    }

    [Fact]
    public async Task NotesCleared_ReadsBackWithoutNotes()
    {
        var created = await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "before"));

        await _service.UpdateTreatmentAsync(
            created.Id!, JsonSerializer.Deserialize<Treatment>(Upload("Correction Bolus", insulin: 2.0))!);

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.Id, served.Notes).Should().Be((created.Id, null));
        (await _service.GetTreatmentsModifiedSinceAsync(0)).Where(t => t.IsValid != false)
            .Should().ContainSingle().Which.Notes.Should().BeNull();
    }

    [Fact]
    public async Task IdOfTheNoteServedBeforeTheFix_ResolvesToTheTreatment()
    {
        var created = await UploadAsync(Upload("Correction Bolus", insulin: 2.0, notes: "after the walk"));
        Guid noteId;
        await using (var ctx = _db.CreateContext())
            noteId = ctx.Notes.Single().Id;

        var served = await _service.GetTreatmentByIdAsync(MongoObjectId.FromGuid(noteId));

        served.Should().NotBeNull();
        served!.Id.Should().Be(created.Id);
    }

    [Fact]
    public async Task RecordWithNotes_DeletedById_LeavesNothingServed()
    {
        var created = await UploadAsync(Upload("Meal Bolus", insulin: 3.0, carbs: 30, notes: "lunch"));

        (await _service.DeleteTreatmentAsync(created.Id!)).Should().BeTrue();

        (await ReadAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Correction Bolus", "\"insulin\":2", "\"notes\":\"after lunch\"")]
    [InlineData("Bolus Wizard", "\"insulin\":1.1,\"carbs\":10", "\"CR\":9")]
    public async Task ADeletedTreatment_IsListedOnce_WithItsDoseNotesAndRatio(string eventType, string own, string extra)
    {
        var created = await UploadAsync(UploadWith(eventType, own, extra));
        var before = (await ReadAsync()).Should().ContainSingle().Subject;

        (await _service.DeleteTreatmentAsync(created.Id!)).Should().BeTrue();

        var deleted = (await ReadAsync("find[isValid]=false")).Should().ContainSingle().Subject;
        (deleted.Id, deleted.Mills, deleted.EventType, deleted.Insulin, deleted.Carbs, deleted.Notes, deleted.CR)
            .Should().Be((before.Id, before.Mills, eventType, before.Insulin, before.Carbs, before.Notes, before.CR));
    }

    #endregion

    /// <summary>Of a document from the v3 API or another server. A v1 upload takes its eventTime as its created_at first.</summary>
    [Fact]
    public async Task ATreatmentWithACreatedAtAndAnEventTime_IsStoredAtItsCreatedAt()
    {
        await UploadAsync(UploadWith("Correction Bolus", "\"insulin\":2", "\"eventTime\":\"2026-01-01T10:00:00.000Z\""));

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        served.Mills.Should().Be(DateTimeOffset.Parse(At).ToUnixTimeMilliseconds());
    }

    #region The uploaded event type is served back (#2309)

    [Theory]
    [InlineData("Meal Bolus", 5.0, null)]
    [InlineData("Snack Bolus", 1.0, null)]
    [InlineData("Bolus", 1.0, null)]
    [InlineData("Meal Bolus", null, 30.0)]
    [InlineData("Correction Bolus", 2.0, 15.0)]
    [InlineData("Snack Bolus", 1.0, 15.0)]
    [InlineData("Carb Correction", 1.5, null)]
    [InlineData("Correction Bolus", null, 20.0)]
    [InlineData("correction bolus", 1.5, null)]
    [InlineData("carb correction", null, 20.0)]
    public async Task UploadedEventType_IsServedBack(string eventType, double? insulin, double? carbs)
    {
        await UploadAsync(Upload(eventType, insulin, carbs));

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.EventType, served.Insulin, served.Carbs).Should().Be((eventType, insulin, carbs));
    }

    [Fact]
    public async Task InsulinOnlyMealBolus_IsFoundByItsEventType()
    {
        await UploadAsync(Upload("Correction Bolus", insulin: 2.0));
        await UploadAsync(Upload("Meal Bolus", insulin: 5.0, at: "2026-01-01T11:00:00.000Z"));

        (await ReadAsync("find[eventType]=Meal%20Bolus")).Should().ContainSingle().Which.Insulin.Should().Be(5.0);
        (await ReadAsync("find[eventType]=Correction%20Bolus")).Should().ContainSingle().Which.Insulin.Should().Be(2.0);
    }

    [Fact]
    public async Task InsulinOnlyMealBolus_HistoryServesItsEventType()
    {
        await UploadAsync(Upload("Meal Bolus", insulin: 5.0));

        (await _service.GetTreatmentsModifiedSinceAsync(0)).Should().ContainSingle()
            .Which.EventType.Should().Be("Meal Bolus");
    }

    [Fact]
    public async Task BgCheckWithInsulinAndCarbs_KeepsItsEventTypeOnTheBgCheckAlone()
    {
        await UploadAsync(Upload("BG Check", insulin: 2.0, carbs: 20, glucose: 120));

        (await ReadAsync()).Select(t => t.EventType).Should().BeEquivalentTo("BG Check", "Meal Bolus");
    }

    [Fact]
    public async Task BolusWizard_IsServedWithItsBolus()
    {
        await UploadAsync(Upload("Bolus Wizard", insulin: 2.0));

        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.EventType, served.Insulin).Should().Be(("Bolus Wizard", 2.0));
    }

    #endregion
}
