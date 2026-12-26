using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A meal posted to v1 with a preBolus is stored as Nightscout's POST stores it: the bolus at its own
/// time with its preBolus, and its carbs as a treatment of their own at created_at + preBolus.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentServicePreBolusSplitTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime At = new(2026, 9, 30, 10, 0, 0, DateTimeKind.Utc);

    private const string NoInsulinMeal =
        """{"eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","timestamp":"2026-09-30T10:00:00Z","carbs":30,"preBolus":15,"notes":"x"}""";

    private const string Repro =
        """{"eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15}""";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TreatmentService _service;
    private readonly TreatmentsController _controller;
    private readonly Mock<IDataEventSink<Treatment>> _events = new();

    public TreatmentServicePreBolusSplitTests()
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
        var factory = new TestNocturneDbContextFactory(_context);
        var bolusRepo = new BolusRepository(factory, dedup, caller, NullLogger<BolusRepository>.Instance);
        var carbRepo = new CarbIntakeRepository(factory, dedup, caller, NullLogger<CarbIntakeRepository>.Instance);
        var bgCheckRepo = new BGCheckRepository(factory, dedup, caller, NullLogger<BGCheckRepository>.Instance);
        var noteRepo = new NoteRepository(factory, dedup, caller, NullLogger<NoteRepository>.Instance);
        var deviceEventRepo = new DeviceEventRepository(factory, dedup, caller, NullLogger<DeviceEventRepository>.Instance);
        var bolusCalcRepo = new BolusCalculationRepository(factory, dedup, caller, NullLogger<BolusCalculationRepository>.Instance);
        var tempBasalRepo = new TempBasalRepository(factory, dedup, caller, NullLogger<TempBasalRepository>.Instance);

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


        var store = new TreatmentReadService(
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
            store, decomposer, Mock.Of<ITreatmentCache>(), _events.Object,
            NullLogger<TreatmentService>.Instance,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));

        _controller = new TreatmentsController(
            _service,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            TimeProvider.System,
            NullLogger<TreatmentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static Treatment Parse(string json) => JsonSerializer.Deserialize<Treatment>(json)!;

    private async Task<List<Treatment>> PostAsync(params string[] documents) =>
        [.. await _service.CreateV1TreatmentsAsync(documents.Select(Parse))];

    private async Task<Treatment> PutAsync(string json) =>
        OkValue<Treatment>((await _controller.SaveTreatments(JsonDocument.Parse(json).RootElement)).Result);

    private async Task<Treatment> PutAsync(string id, string json) =>
        OkValue<Treatment>((await _controller.UpdateTreatment(id, Parse(json))).Result);

    private async Task<Treatment[]> PostToV1Async(string json) =>
        OkValue<Treatment[]>((await _controller.CreateTreatments(JsonDocument.Parse(json).RootElement)).Result);

    private static T OkValue<T>(IActionResult? result) =>
        result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<T>().Subject;

    private async Task OneSplitMealAsync(string? legacyId = null)
    {
        var (boluses, carbs) = await LiveRowsAsync();
        var bolus = boluses.Should().ContainSingle().Subject;
        (bolus.Timestamp, bolus.Insulin).Should().Be((At, 2.0));
        var carb = carbs.Should().ContainSingle("one meal holds one carb intake").Subject;
        (carb.Timestamp, carb.Carbs).Should().Be((At.AddMinutes(15), 30.0));
        carb.LegacyId.Should().Be(PreBolusSplit.CarbsId(bolus.LegacyId!));
        if (legacyId is not null)
            bolus.LegacyId.Should().Be(legacyId);
    }

    private async Task<List<Treatment>> ReadAsync() =>
        [.. (await _service.GetTreatmentsAsync(count: 100)).OrderBy(t => t.Mills)];

    private static long Mills(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();

    private async Task<(List<V4Models.Bolus> Boluses, List<V4Models.CarbIntake> Carbs)> LiveRowsAsync()
    {
        await using var ctx = _db.CreateContext();
        var boluses = await ctx.Boluses.AsNoTracking().ToListAsync();
        var carbs = await ctx.CarbIntakes.AsNoTracking().ToListAsync();
        return (
            [.. boluses.Select(Nocturne.Infrastructure.Data.Mappers.V4.BolusMapper.ToDomainModel)],
            [.. carbs.Select(Nocturne.Infrastructure.Data.Mappers.V4.CarbIntakeMapper.ToDomainModel)]);
    }

    [Fact]
    public async Task A_meal_with_a_preBolus_stores_the_bolus_at_its_time_and_the_carbs_at_the_offset()
    {
        var posted = await PostAsync(Repro);

        var (boluses, carbs) = await LiveRowsAsync();
        var bolus = boluses.Should().ContainSingle().Subject;
        (bolus.Timestamp, bolus.Insulin).Should().Be((At, 2.0));
        var carb = carbs.Should().ContainSingle().Subject;
        (carb.Timestamp, carb.Carbs).Should().Be((At.AddMinutes(15), 30.0));
        carb.CorrelationId.Should().NotBe(bolus.CorrelationId!.Value);

        posted.Should().HaveCount(2);
        (posted[0].Id, posted[0].Mills, posted[0].Insulin, posted[0].Carbs, posted[0].PreBolus)
            .Should().Be((bolus.Id.ToString(), Mills(At), 2.0, (double?)null, 15.0));
        (posted[1].Id, posted[1].Mills, posted[1].EventType, posted[1].Carbs)
            .Should().Be((carb.Id.ToString(), Mills(At.AddMinutes(15)), "Meal Bolus", 30.0));
    }

    [Fact]
    public async Task A_v1_read_serves_the_bolus_with_its_preBolus_and_the_carbs_as_their_own_treatment()
    {
        await PostAsync(
            """{"eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15,"notes":"pasta"}""");

        var served = await ReadAsync();

        served.Should().HaveCount(2);
        var bolus = served[0];
        (bolus.EventType, bolus.Mills, bolus.Insulin, bolus.Carbs, bolus.PreBolus, bolus.Notes)
            .Should().Be(("Meal Bolus", Mills(At), 2.0, (double?)null, 15.0, (string?)null));
        var carbs = served[1];
        (carbs.EventType, carbs.Mills, carbs.Insulin, carbs.Carbs, carbs.PreBolus, carbs.Notes)
            .Should().Be(("Meal Bolus", Mills(At.AddMinutes(15)), (double?)null, 30.0, (double?)null, "pasta"));
    }

    [Theory]
    [InlineData("""{"eventType":"Meal Bolus ","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15}""")]
    [InlineData("""{"_id":"6a1f000000000000000000aa","eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15}""")]
    [InlineData(Repro)]
    public async Task Re_sending_the_same_meal_upserts_both_halves(string document)
    {
        var first = await PostAsync(document);
        var second = await PostAsync(document);

        second.Select(t => t.Id).Should().Equal(first.Select(t => t.Id));
        await using var ctx = _db.CreateContext();
        ctx.Boluses.IgnoreQueryFilters().Should().ContainSingle().Which.DeletedAt.Should().BeNull();
        ctx.CarbIntakes.IgnoreQueryFilters().Should().ContainSingle()
            .Which.DeletedAt.Should().BeNull("a re-send updates the carbs under their derived id rather than replacing them");
        (await ReadAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task Re_sending_a_meal_stored_before_the_split_moves_its_carbs_rather_than_doubling_them()
    {
        const string document =
            """{"_id":"6a1f000000000000000000bb","eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15}""";
        await _service.CreateTreatmentsAsync([Parse(document)]);

        await PostAsync(document);

        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().ContainSingle().Which.Timestamp.Should().Be(At);
        var carb = carbs.Should().ContainSingle(
            "the bolus half re-sent under the meal's id drops the carbs the meal wrote under it").Subject;
        (carb.Timestamp, carb.Carbs).Should().Be((At.AddMinutes(15), 30.0));
    }

    [Fact]
    public async Task A_negative_preBolus_puts_the_carbs_before_the_bolus()
    {
        await PostAsync(
            """{"eventType":"Snack Bolus","created_at":"2026-09-30T10:00:00Z","carbs":12,"insulin":1,"preBolus":-20}""");

        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().ContainSingle().Which.Timestamp.Should().Be(At);
        carbs.Should().ContainSingle().Which.Timestamp.Should().Be(At.AddMinutes(-20));
    }

    [Theory]
    [InlineData("""{"eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":0}""")]
    [InlineData("""{"eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2}""")]
    [InlineData("""{"eventType":"Combo Bolus","created_at":"2026-09-30T10:00:00Z","carbs":0,"insulin":2,"preBolus":15}""")]
    [InlineData("""{"eventType":"Carb Correction","created_at":"2026-09-30T10:00:00Z","carbs":30,"preBolus":15}""")]
    public async Task A_treatment_with_nothing_to_split_stays_one_record(string document)
    {
        (await PostAsync(document)).Should().ContainSingle();

        (await ReadAsync()).Should().ContainSingle().Which.Mills.Should().Be(Mills(At));
        var (_, carbs) = await LiveRowsAsync();
        carbs.Should().OnlyContain(c => c.Timestamp == At);
    }

    [Fact]
    public async Task Every_meal_of_an_array_is_split()
    {
        var posted = await PostAsync(
            """{"eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15}""",
            """{"eventType":"Combo Bolus","created_at":"2026-09-30T13:00:00Z","carbs":50,"insulin":4,"preBolus":10}""");

        posted.Select(t => (t.Mills, t.Carbs)).Should().Equal(
            (Mills(At), null),
            (Mills(At.AddMinutes(15)), 30.0),
            (Mills(At.AddHours(3)), null),
            (Mills(At.AddHours(3).AddMinutes(10)), 50.0));
        var (boluses, carbs) = await LiveRowsAsync();
        (boluses.Count, carbs.Count).Should().Be((2, 2));
    }

    [Fact]
    public async Task A_create_outside_v1_keeps_the_carbs_with_the_bolus()
    {
        (await _service.CreateTreatmentsAsync([Parse(Repro)])).Should().ContainSingle();

        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().ContainSingle().Which.Timestamp.Should().Be(At);
        carbs.Should().ContainSingle().Which.Timestamp.Should().Be(At);
        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.Carbs, served.Insulin, served.PreBolus).Should().Be((30.0, 2.0, 15.0));
    }

    [Fact]
    public async Task A_split_meal_holds_one_note_on_its_carbs()
    {
        await PostAsync(
            """{"eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15,"notes":"pasta"}""");

        await using (var ctx = _db.CreateContext())
            ctx.Notes.IgnoreQueryFilters().Should().ContainSingle().Which.Text.Should().Be("pasta");
        var served = await ReadAsync();
        served.Single(t => t.Carbs is not null).Notes.Should().Be("pasta");
        served.Single(t => t.Insulin is not null).Notes.Should().BeNull();
    }

    [Fact]
    public async Task A_meal_the_user_deleted_stays_deleted_when_re_sent()
    {
        const string document =
            """{"_id":"6a1f000000000000000000cc","eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15}""";
        var stored = (await _service.CreateTreatmentsAsync([Parse(document)])).Single();
        (await _service.DeleteTreatmentAsync(stored.Id!)).Should().BeTrue();

        await PostAsync(document);

        (await ReadAsync()).Should().BeEmpty();
        var (boluses, carbs) = await LiveRowsAsync();
        (boluses.Count, carbs.Count).Should().Be((0, 0));
    }

    [Fact]
    public async Task A_meal_with_no_insulin_moves_its_carbs_to_the_offset_as_one_record()
    {
        var posted = await PostAsync(NoInsulinMeal);

        posted.Should().ContainSingle();
        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().BeEmpty();
        var carb = carbs.Should().ContainSingle().Subject;
        (carb.Timestamp, carb.Carbs).Should().Be((At.AddMinutes(15), 30.0));
        await using (var ctx = _db.CreateContext())
            ctx.Notes.Should().ContainSingle().Which.Text.Should().Be("x");
        var served = (await ReadAsync()).Should().ContainSingle().Subject;
        (served.EventType, served.Mills, served.Carbs, served.PreBolus, served.Notes)
            .Should().Be(("Meal Bolus", Mills(At.AddMinutes(15)), 30.0, (double?)null, "x"));
        (served.Created_at, served.Timestamp)
            .Should().Be(("2026-09-30T10:15:00.000Z", "2026-09-30T10:15:00.000Z"));
    }

    [Fact]
    public async Task A_no_insulin_meal_read_and_posted_back_keeps_its_carbs_at_the_offset()
    {
        await PostAsync(NoInsulinMeal);
        var served = (await ReadAsync()).Single();

        await PostAsync(JsonSerializer.Serialize(served));

        var (_, carbs) = await LiveRowsAsync();
        carbs.Should().NotBeEmpty().And.OnlyContain(c => c.Timestamp == At.AddMinutes(15));
    }

    [Fact]
    public async Task A_preBolus_beyond_a_day_is_not_applied()
    {
        var posted = await PostAsync(
            """{"eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":1e300}""");

        posted.Should().ContainSingle();
        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().ContainSingle().Which.Timestamp.Should().Be(At);
        carbs.Should().ContainSingle().Which.Timestamp.Should().Be(At);
    }

    private const string MealWithId =
        """{"_id":"6a1f000000000000000000dd","eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15}""";

    private const string LoopMeal =
        """{"_id":"69F15FD2-8075-4DEB-AEA3-4352F455840D","eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15}""";

    [Theory]
    [InlineData(MealWithId)]
    [InlineData(Repro)]
    public async Task A_meal_a_v1_post_split_and_a_v1_put_re_sends_as_one_record_holds_one_carb_intake(string document)
    {
        await PostAsync(document);

        var saved = await PutAsync(document);

        await OneSplitMealAsync();
        (saved.Mills, saved.Insulin, saved.Carbs, saved.PreBolus).Should().Be((Mills(At), 2.0, (double?)null, 15.0));
        (await ReadAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_v1_put_by_the_served_id_keeps_the_carbs_on_the_key_the_bolus_is_stored_under()
    {
        var posted = await PostAsync(MealWithId);

        await PutAsync(posted[0].Id!, MealWithId.Replace("\"carbs\":30", "\"carbs\":40"));

        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().ContainSingle().Which.LegacyId.Should().Be("6a1f000000000000000000dd");
        var carb = carbs.Should().ContainSingle().Subject;
        (carb.LegacyId, carb.Timestamp, carb.Carbs)
            .Should().Be((PreBolusSplit.CarbsId("6a1f000000000000000000dd"), At.AddMinutes(15), 40.0));
    }

    [Theory]
    [InlineData(LoopMeal)]
    [InlineData(Repro)]
    public async Task A_v1_put_of_a_new_meal_stores_it_split(string document)
    {
        var saved = await PutAsync(document);

        await OneSplitMealAsync();
        (saved.Mills, saved.Carbs).Should().Be((Mills(At), (double?)null));
    }

    [Fact]
    public async Task A_v1_put_of_a_meal_stored_before_the_split_moves_its_carbs_off_the_meal()
    {
        await _service.CreateTreatmentsAsync([Parse(MealWithId)]);

        _events.Invocations.Clear();

        await PutAsync(MealWithId);

        await OneSplitMealAsync("6a1f000000000000000000dd");
        _events.Verify(e => e.OnUpdatedAsync(
            It.Is<Treatment>(t => t.Insulin == 2.0 && t.Carbs == null), It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(c => c.Count == 1 && c[0].Carbs == 30.0 && c[0].Insulin == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The carbs half takes the meal's sync key, which the carbs it replaces still hold.</summary>
    [Fact]
    public async Task A_v1_put_of_a_sync_keyed_meal_stored_before_the_split_keeps_one_carb_intake_under_the_carbs_id()
    {
        var stored = Parse(MealWithId);
        (stored.DataSource, stored.SyncIdentifier) = ("aaps", "sync-1");
        await _service.CreateTreatmentsAsync([stored]);

        await PutAsync(MealWithId);

        await OneSplitMealAsync("6a1f000000000000000000dd");
    }

    [Fact]
    public async Task A_v1_put_editing_a_split_meal_announces_both_halves_as_updates()
    {
        await PostAsync(MealWithId);
        _events.Invocations.Clear();

        await PutAsync(MealWithId.Replace("\"carbs\":30", "\"carbs\":40"));

        _events.Verify(e => e.OnUpdatedAsync(
            It.Is<Treatment>(t => t.Carbs == 40.0), It.IsAny<CancellationToken>()), Times.Once);
        _events.Verify(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
        _events.Verify(e => e.OnCreatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_v1_post_without_an_id_that_replaces_a_stored_meal_stores_it_split()
    {
        await _service.CreateTreatmentsAsync([Parse(Repro)]);

        var posted = await PostToV1Async(Repro);

        await OneSplitMealAsync();
        posted.Select(t => (t.Mills, t.Carbs)).Should().Equal((Mills(At), (double?)null));
    }

    [Fact]
    public async Task A_v1_post_without_an_id_with_other_notes_replaces_a_meal_stored_whole()
    {
        await _service.CreateTreatmentsAsync([Parse(Repro)]);

        await PostToV1Async(Repro.Replace("}", ""","notes":"second"}"""));

        await OneSplitMealAsync();
    }

    [Fact]
    public async Task A_v1_post_re_sending_a_meal_stored_before_the_split_announces_the_meal_as_updated()
    {
        await _service.CreateTreatmentsAsync([Parse(MealWithId)]);
        _events.Invocations.Clear();

        await PostAsync(MealWithId);

        _events.Verify(e => e.OnUpdatedAsync(
            It.Is<Treatment>(t => t.Insulin == 2.0 && t.Carbs == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_v1_post_without_an_id_re_sending_a_split_meal_holds_one_carb_intake()
    {
        await PostToV1Async(Repro);

        await PostToV1Async(Repro);

        await OneSplitMealAsync();
    }

    [Fact]
    public async Task A_v1_post_without_an_id_does_not_replace_a_meal_stored_whole_with_other_amounts()
    {
        await _service.CreateTreatmentsAsync([Parse(Repro)]);

        await PostToV1Async(Repro.Replace("\"insulin\":2", "\"insulin\":3"));

        var (boluses, _) = await LiveRowsAsync();
        boluses.Select(b => b.Insulin).Should().BeEquivalentTo([2.0, 3.0]);
    }

    [Fact]
    public async Task A_meal_split_before_client_ids_were_hashed_holds_one_carb_intake_when_re_sent()
    {
        const string meal =
            """{"id":"trio-meal-1","eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2,"preBolus":15}""";
        await PostAsync(meal);
        var contentId = TreatmentDecomposer.ContentId(Parse(meal));
        await using (var ctx = _db.CreateContext())
        {
            ctx.Boluses.Single().LegacyId.Should().Be(TreatmentDecomposer.ComputeSyntheticId(Parse(meal)));
            await ctx.Boluses.ExecuteUpdateAsync(s => s.SetProperty(b => b.LegacyId, contentId));
            await ctx.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.LegacyId, PreBolusSplit.CarbsId(contentId)));
        }

        await PostAsync(meal);

        await OneSplitMealAsync(contentId);
    }

    public static TheoryData<string> V1Writes => ["post", "batch", "put"];

    private async Task WriteToV1Async(string how, string json)
    {
        switch (how)
        {
            case "post":
                await PostToV1Async(json);
                break;
            case "batch":
                await PostToV1Async($"[{json}]");
                break;
            default:
                await PutAsync(json);
                break;
        }
    }

    [Theory]
    [MemberData(nameof(V1Writes))]
    public async Task A_no_insulin_meal_re_sent_with_other_notes_holds_one_carb_intake(string how)
    {
        await PostToV1Async(NoInsulinMeal);

        await WriteToV1Async(how, NoInsulinMeal.Replace("\"notes\":\"x\"", "\"notes\":\"y\""));

        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().BeEmpty();
        var carb = carbs.Should().ContainSingle("the re-send is the meal stored at the offset").Subject;
        (carb.Timestamp, carb.Carbs).Should().Be((At.AddMinutes(15), 30.0));
        await using var ctx = _db.CreateContext();
        ctx.Notes.Should().ContainSingle().Which.Text.Should().Be("y");
    }

    [Theory]
    [MemberData(nameof(V1Writes))]
    public async Task A_no_insulin_meal_stored_whole_under_an_id_and_re_sent_without_one_holds_one_carb_intake(string how)
    {
        await _service.CreateTreatmentsAsync(
            [Parse(NoInsulinMeal.Replace("{", """{"_id":"6a1f000000000000000000ab",""", StringComparison.Ordinal))]);

        await WriteToV1Async(how, NoInsulinMeal);

        var (_, carbs) = await LiveRowsAsync();
        carbs.Select(c => (c.Timestamp, c.Carbs)).Should().Equal((At.AddMinutes(15), 30.0));
    }

    [Theory]
    [MemberData(nameof(V1Writes))]
    public async Task A_no_insulin_meal_posted_where_another_meals_carbs_lie_leaves_them_there(string how)
    {
        await PostToV1Async(
            """{"eventType":"Meal Bolus","created_at":"2026-09-30T09:45:00Z","carbs":30,"insulin":2,"preBolus":15}""");

        await WriteToV1Async(how, NoInsulinMeal);

        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().ContainSingle().Which.Timestamp.Should().Be(At.AddMinutes(-15));
        carbs.Select(c => (c.Timestamp, c.Carbs)).Should().BeEquivalentTo(
            [(At, 30.0), (At.AddMinutes(15), 30.0)],
            "the earlier meal's carbs stay where it put them, and the new meal's go to its own offset");
    }

    [Theory]
    [InlineData(LoopMeal)]
    [InlineData(Repro)]
    public async Task A_meal_the_user_deleted_stays_deleted_when_put(string document)
    {
        var stored = (await _service.CreateTreatmentsAsync([Parse(document)])).Single();
        (await _service.DeleteTreatmentAsync(stored.Id!)).Should().BeTrue();

        await _controller.SaveTreatments(JsonDocument.Parse(document).RootElement);

        (await ReadAsync()).Should().BeEmpty();
        var (boluses, carbs) = await LiveRowsAsync();
        (boluses.Count, carbs.Count).Should().Be((0, 0));
    }

    [Fact]
    public async Task A_v1_put_with_isValid_false_of_a_meal_stored_whole_deletes_its_bolus_and_its_carbs()
    {
        await _service.CreateTreatmentsAsync([Parse(MealWithId)]);

        await _controller.SaveTreatments(
            JsonDocument.Parse(MealWithId.Replace("}", ""","isValid":false}""")).RootElement);

        var (boluses, carbs) = await LiveRowsAsync();
        (boluses.Count, carbs.Count).Should().Be((0, 0));
    }

    [Fact]
    public async Task A_v1_put_of_a_meal_whose_bolus_the_user_deleted_writes_no_carbs_at_the_bolus()
    {
        var posted = await PostAsync(Repro);
        (await _service.DeleteTreatmentAsync(posted[0].Id!)).Should().BeTrue();

        await _controller.SaveTreatments(JsonDocument.Parse(Repro).RootElement);

        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().BeEmpty();
        carbs.Should().ContainSingle().Which.Timestamp.Should().Be(At.AddMinutes(15));
    }

    [Fact]
    public async Task A_v1_put_of_a_treatment_with_nothing_to_split_updates_it_in_place()
    {
        const string document =
            """{"_id":"6a1f000000000000000000ee","eventType":"Meal Bolus","created_at":"2026-09-30T10:00:00Z","carbs":30,"insulin":2}""";
        await PostAsync(document);

        await PutAsync(document.Replace("\"carbs\":30", "\"carbs\":45"));

        var (boluses, carbs) = await LiveRowsAsync();
        boluses.Should().ContainSingle().Which.Timestamp.Should().Be(At);
        var carb = carbs.Should().ContainSingle().Subject;
        (carb.LegacyId, carb.Timestamp, carb.Carbs).Should().Be(("6a1f000000000000000000ee", At, 45.0));
    }
}
