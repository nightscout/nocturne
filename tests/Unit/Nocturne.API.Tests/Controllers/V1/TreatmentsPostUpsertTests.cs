using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.TestDoubles;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Tests.Services.Treatments;
using Nocturne.API.Tests.Services.V4;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V1;

/// <summary>
/// POST and PUT /api/v1/treatments through the real controller, service, store and decomposer. A
/// document with no <c>_id</c> or <c>identifier</c> replaces the stored
/// treatment at its <c>created_at</c> with its <c>eventType</c> that holds each client id
/// (<c>syncIdentifier</c>, <c>id</c>, <c>uuid</c>, <c>NSCLIENT_ID</c>) it names, or, when it names none, that holds none
/// and the same amounts, as Nightscout's upsert does.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentsPostUpsertTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string PostedAt = "2026-09-30T10:00:00.000Z";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly ITreatmentService _service;
    private readonly TreatmentsController _controller;

    public TreatmentsPostUpsertTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();

        var audit = new AuditContext();
        var dedup = new Mock<IDuplicateLinker>().Object;
        var ctxFactory = new TestNocturneDbContextFactory(_context);
        var bolusRepo = new BolusRepository(ctxFactory, dedup, audit, NullLogger<BolusRepository>.Instance);
        var carbRepo = new CarbIntakeRepository(ctxFactory, dedup, audit, NullLogger<CarbIntakeRepository>.Instance);
        var bgCheckRepo = new BGCheckRepository(ctxFactory, dedup, audit, NullLogger<BGCheckRepository>.Instance);
        var noteRepo = new NoteRepository(ctxFactory, dedup, audit, NullLogger<NoteRepository>.Instance);
        var deviceEventRepo = new DeviceEventRepository(ctxFactory, dedup, audit, NullLogger<DeviceEventRepository>.Instance);
        var bolusCalcRepo = new BolusCalculationRepository(ctxFactory, dedup, audit, NullLogger<BolusCalculationRepository>.Instance);

        var tempBasalRepo = new Mock<ITempBasalRepository>().AnswersBatchFormsPerRecord()
            .HoldingNothing<ITempBasalRepository, Nocturne.Core.Models.V4.TempBasal>()
            .AnswersServedIdsPerKey<ITempBasalRepository, Nocturne.Core.Models.V4.TempBasal>();
        tempBasalRepo.As<IV4Repository<Nocturne.Core.Models.V4.TempBasal>>()
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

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
            bolus: bolusRepo, tempBasal: tempBasalRepo.Object,
            carbIntake: carbRepo, bgCheck: bgCheckRepo, note: noteRepo, deviceEvent: deviceEventRepo, bolusCalculation: bolusCalcRepo,
            foods: foods.Object,
            devices: devices.Object,
            audit: audit);

        _service = WritingTreatmentService.Over(
            decomposer, tempBasalRepo.Object, bolusRepo, carbRepo, bgCheckRepo, noteRepo, deviceEventRepo, bolusCalcRepo,
            _context.AsFactory(), foods.Object);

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

    [Fact]
    public async Task Post_WithNoIdentity_ReplacesTheTreatmentAtTheSameTimeEventTypeAndAmounts()
    {
        await PostAsync(Carbs("Carb Correction", 30, "first"));
        await PostAsync(Carbs("Carb Correction", 30, "second"));

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    [Fact]
    public async Task PostArray_WithNoIdentity_ReplacesTheTreatmentAtTheSameTimeEventTypeAndAmounts()
    {
        await PostAsync(Carbs("Carb Correction", 30, "first"));
        await PostAsync(new[] { Carbs("Carb Correction", 30, "second") });

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    [Fact]
    public async Task PostArray_WithTwoDocumentsOfOneKey_KeepsTheLast()
    {
        await PostAsync(new[] { Carbs("Carb Correction", 30, "first"), Carbs("Carb Correction", 30, "second") });

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    /// <summary>
    /// A meal's split-off carbs are stored at 10:15, where a later document of the upload is matched, and one
    /// of its documents replaces a stored treatment between two new ones.
    /// </summary>
    [Fact]
    public async Task PostArray_WithNoIdentity_StoresAndAnswersWhatTheSameDocumentsSentOneByOneDo()
    {
        object[] stored = [At("10:30", "Carb Correction", carbs: 20, notes: "stored"), At("10:45", "Correction Bolus", insulin: 1)];
        object[] upload =
        [
            At("10:00", "Meal Bolus", carbs: 30, insulin: 2, notes: "meal", preBolus: 15),
            At("10:15", "Meal Bolus", carbs: 30, notes: "at the meal's carbs"),
            At("10:30", "Carb Correction", carbs: 20, notes: "replaces"),
            At("10:20", "Note", notes: "note"),
            At("10:45", "Correction Bolus", insulin: 3, notes: "another amount"),
            At("10:20", "Note", notes: "same note again"),
            new { _id = "aaaaaaaaaaaaaaaaaaaaaaaa", eventType = "Carb Correction", created_at = "2026-09-30T10:50:00.000Z", carbs = 5 },
            At("10:50", "Carb Correction", carbs: 5, notes: "replaces the one with an id"),
            At("10:55", "Meal Bolus", carbs: 12, notes: "no insulin", preBolus: 5),
        ];
        await StoresAndAnswersAsOneByOneAsync(test => test.PostAsync(stored), upload);
    }

    [Fact]
    public async Task PostArray_WithNoIdentity_MatchesAMealsHalvesStoredAtTwoTimesEachByItself()
    {
        await StoresAndAnswersAsOneByOneAsync(
            test => test.StoreMealInHalvesAsync("10:00", insulin: 2, "10:10", carbs: 30),
            [
                At("10:10", "Carb Correction", carbs: 30, notes: "the carbs"),
                At("10:00", "Correction Bolus", insulin: 2, notes: "the bolus"),
                At("10:05", "Note", notes: "between"),
            ]);

        (await StoredAsync()).Sum(t => t.Carbs ?? 0).Should().Be(30);
        (await StoredAsync()).Sum(t => t.Insulin ?? 0).Should().Be(2);
    }

    [Fact]
    public async Task PostArray_WithNoIdentity_LooksAgainForCarbsAnEarlierDocumentMoved() =>
        await StoresAndAnswersAsOneByOneAsync(
            test => test.PostAsync(At("10:00", "Meal Bolus", carbs: 30, insulin: 2, preBolus: 15)),
            [
                At("10:00", "Meal Bolus", carbs: 30, insulin: 2, preBolus: 30),
                At("10:15", "Meal Bolus", carbs: 30),
            ]);

    [Fact]
    public async Task PostArray_WithNoIdentity_LooksAgainForCarbsANewDocumentMoved()
    {
        await StoresAndAnswersAsOneByOneAsync(
            async test =>
            {
                await test.PostAsync(At("10:00", "Meal Bolus", carbs: 30, insulin: 2, preBolus: 15));
                await test._context.Boluses.ExecuteUpdateAsync(set => set.SetProperty(b => b.Insulin, 3));
            },
            [
                At("10:00", "Meal Bolus", carbs: 30, insulin: 2, preBolus: 30),
                At("10:15", "Meal Bolus", carbs: 30),
            ]);

        (await StoredAsync()).Sum(t => t.Carbs ?? 0).Should().Be(60);
    }

    [Fact]
    public async Task PostArray_WithNoIdentity_KeepsBothDosesWhenTheFirstMovesTheOneTheSecondMatched()
    {
        await StoresAndAnswersAsOneByOneAsync(
            async test =>
            {
                await test.PostAsync(At("10:00", "Correction Bolus", insulin: 2));
                await test._context.Boluses.ExecuteUpdateAsync(set => set.SetProperty(b => b.Timestamp, b => b.Timestamp.AddMinutes(10)));
            },
            [At("10:00", "Correction Bolus", insulin: 2), At("10:10", "Correction Bolus", insulin: 2)]);

        (await StoredAsync()).Sum(t => t.Insulin ?? 0).Should().Be(4);
    }

    private static object At(
        string time, string eventType, double? carbs = null, double? insulin = null, string? notes = null, double? preBolus = null) =>
        new { eventType, created_at = $"2026-09-30T{time}:00.000Z", carbs, insulin, notes, preBolus };

    /// <summary>Posts <paramref name="upload"/> at once here and one document at a time to a second database.</summary>
    private async Task StoresAndAnswersAsOneByOneAsync(Func<TreatmentsPostUpsertTests, Task> store, object[] upload)
    {
        using var oneByOne = new TreatmentsPostUpsertTests();
        await store(this);
        await store(oneByOne);

        var answer = await PostAsync(upload);
        var answers = new List<Treatment>();
        foreach (var document in upload)
            answers.AddRange(await oneByOne.PostAsync(document));

        answer.Select(Content).Should().Equal(answers.Select(Content));
        (await StoredAsync()).Select(Content).Should().BeEquivalentTo((await oneByOne.StoredAsync()).Select(Content));

        static object Content(Treatment t) => (t.Mills, t.EventType, t.Carbs, t.Insulin, t.Notes, t.PreBolus);
    }

    private async Task StoreMealInHalvesAsync(string bolusTime, double insulin, string carbsTime, double carbs)
    {
        var meal = Guid.CreateVersion7();
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, CorrelationId = meal, Insulin = insulin, Timestamp = Time(bolusTime),
        });
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, CorrelationId = meal, Carbs = carbs, Timestamp = Time(carbsTime),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();

        static DateTime Time(string time) => DateTimeOffset.Parse($"2026-09-30T{time}:00Z").UtcDateTime;
    }

    [Fact]
    public async Task Post_AfterTheUserDeletedTheTreatment_StoresTheNewValue()
    {
        await PostAsync(Carbs("Carb Correction", 30));
        var stored = (await StoredAsync()).Single();
        (await _service.DeleteTreatmentAsync(stored.Id!)).Should().BeTrue();

        await PostAsync(Carbs("Carb Correction", 45));

        (await StoredAsync()).Should().ContainSingle().Which.Carbs.Should().Be(45);
    }

    [Fact]
    public async Task Post_WithADifferentEventTypeAtTheSameTime_KeepsBoth()
    {
        await PostAsync(Carbs("Carb Correction", 30));
        await PostAsync(new { eventType = "Correction Bolus", created_at = PostedAt, insulin = 2 });

        var stored = await StoredAsync();
        stored.Select(t => t.EventType).Should().BeEquivalentTo(["Carb Correction", "Correction Bolus"]);
    }

    [Fact]
    public async Task Post_CorrectingACarbsOnlyMealBolusTwice_KeepsOneRow()
    {
        await PostAsync(Carbs("Meal Bolus", 30, "first"));
        await PostAsync(Carbs("Meal Bolus", 30, "second"));
        await PostAsync(Carbs("Meal Bolus", 30, "third"));

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("third");
    }

    [Fact]
    public async Task Post_ASnackBolusWithTheSameAmounts_ReplacesIt()
    {
        await PostAsync(new { eventType = "Snack Bolus", created_at = PostedAt, insulin = 2, carbs = 30, notes = "first" });
        await PostAsync(new { eventType = "Snack Bolus", created_at = PostedAt, insulin = 2, carbs = 30, notes = "second" });

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    [Fact]
    public async Task Post_ABolusWithTheSameAmounts_ReplacesIt()
    {
        await PostAsync(new { eventType = "Bolus", created_at = PostedAt, insulin = 2, notes = "first" });
        await PostAsync(new { eventType = "Bolus", created_at = PostedAt, insulin = 2, notes = "second" });

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    [Fact]
    public async Task Post_CarbCorrectionAtTheTimeOfACarbsOnlyMealBolus_KeepsBothBecauseEachIsServedAsUploaded()
    {
        await PostAsync(Carbs("Meal Bolus", 30));
        await PostAsync(Carbs("Carb Correction", 45));

        var stored = await StoredAsync();
        stored.Should().HaveCount(2);
        stored.Single(t => t.EventType == "Meal Bolus").Carbs.Should().Be(30);
        stored.Single(t => t.EventType == "Carb Correction").Carbs.Should().Be(45);
    }

    [Fact]
    public async Task Post_WithSeveralTreatmentsAtOneTime_ReplacesTheOneOfTheSameType()
    {
        await PostAsync(Carbs("Carb Correction", 30));
        await PostAsync(new { eventType = "Correction Bolus", created_at = PostedAt, insulin = 2, notes = "first" });

        await PostAsync(new { eventType = "Correction Bolus", created_at = PostedAt, insulin = 2, notes = "second" });

        var stored = await StoredAsync();
        stored.Should().HaveCount(2);
        stored.Single(t => t.EventType == "Carb Correction").Carbs.Should().Be(30);
        stored.Single(t => t.EventType == "Correction Bolus").Notes.Should().Be("second");
    }

    [Fact]
    public async Task PostArray_WithAnIdDocumentThenOneWithoutIdentityOfTheSameKey_KeepsOneRow()
    {
        await PostAsync(new object[]
        {
            new { _id = "aaaaaaaaaaaaaaaaaaaaaaaa", eventType = "Carb Correction", created_at = PostedAt, carbs = 30, notes = "first" },
            Carbs("Carb Correction", 30, "second"),
        });

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    public enum Route
    {
        Post,
        PostInBatch,
        Put,
    }

    [Theory]
    [InlineData(Route.Post, "id")]
    [InlineData(Route.Post, "NSCLIENT_ID")]
    [InlineData(Route.PostInBatch, "id")]
    [InlineData(Route.PostInBatch, "NSCLIENT_ID")]
    [InlineData(Route.Put, "id")]
    [InlineData(Route.Put, "NSCLIENT_ID")]
    [InlineData(Route.Post, "uuid")]
    [InlineData(Route.PostInBatch, "uuid")]
    [InlineData(Route.Put, "uuid")]
    public async Task A_resend_with_the_stored_client_id_updates_that_treatment_in_place(Route route, string field)
    {
        await SendAsync(Route.Post, Fields(field, "c1", carbs: 20, notes: "first"));

        await SendAsync(route, Fields(field, "c1", carbs: 20, notes: "second"));

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    [Theory]
    [InlineData(Route.Post, "id")]
    [InlineData(Route.Post, "NSCLIENT_ID")]
    [InlineData(Route.PostInBatch, "id")]
    [InlineData(Route.PostInBatch, "NSCLIENT_ID")]
    [InlineData(Route.Put, "id")]
    [InlineData(Route.Put, "NSCLIENT_ID")]
    [InlineData(Route.Post, "uuid")]
    [InlineData(Route.PostInBatch, "uuid")]
    [InlineData(Route.Put, "uuid")]
    // Different amounts: a same-content write with another client id collapses below the key through the synthetic legacy id.
    public async Task A_treatment_with_another_client_id_is_kept_beside_the_stored_one(Route route, string field)
    {
        await SendAsync(Route.Post, Fields(field, "c1", carbs: 20));

        await SendAsync(route, Fields(field, "c2", carbs: 25));

        (await StoredAsync()).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    // Different amounts, for the reason on A_treatment_with_another_client_id_is_kept_beside_the_stored_one.
    public async Task A_treatment_with_a_client_id_is_kept_beside_a_stored_one_that_has_none(Route route)
    {
        await SendAsync(Route.Post, Fields(null, null, carbs: 20));

        await SendAsync(route, Fields("id", "c1", carbs: 25));

        (await StoredAsync()).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    // Different amounts, for the reason on A_treatment_with_another_client_id_is_kept_beside_the_stored_one.
    public async Task A_treatment_with_no_client_id_is_kept_beside_a_stored_one_that_has_one(Route route)
    {
        await SendAsync(Route.Post, Fields("id", "c1", carbs: 20));

        await SendAsync(route, Fields(null, null, carbs: 25));

        (await StoredAsync()).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task A_treatment_with_no_client_id_and_the_same_amounts_updates_the_stored_one(Route route)
    {
        await SendAsync(Route.Post, Fields(null, null, carbs: 20, insulin: 1.5, notes: "first"));

        await SendAsync(route, Fields(null, null, carbs: 20, insulin: 1.5, notes: "second"));

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    [Theory]
    [InlineData(Route.Post, 25, 1.5)]
    [InlineData(Route.Post, 20, 2.0)]
    [InlineData(Route.PostInBatch, 25, 1.5)]
    [InlineData(Route.PostInBatch, 20, 2.0)]
    [InlineData(Route.Put, 25, 1.5)]
    [InlineData(Route.Put, 20, 2.0)]
    public async Task A_treatment_with_no_client_id_and_a_different_amount_is_a_second_entry(
        Route route, double carbs, double insulin)
    {
        await SendAsync(Route.Post, Fields(null, null, carbs: 20, insulin: 1.5));

        await SendAsync(route, Fields(null, null, carbs: carbs, insulin: insulin));

        (await StoredAsync()).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task A_zero_amount_counts_as_an_absent_one(Route route)
    {
        await SendAsync(Route.Post, Fields(null, null, carbs: 20, notes: "first"));

        await SendAsync(route, Fields(null, null, carbs: 20, insulin: 0, notes: "second"));

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task Amounts_are_ignored_when_the_treatment_names_a_client_id(Route route)
    {
        await SendAsync(Route.Post, Fields("id", "c1", carbs: 20, notes: "first"));

        await SendAsync(route, Fields("id", "c1", carbs: 35, notes: "second"));

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
    }

    [Fact]
    public async Task A_uuid_is_stored_and_served_back()
    {
        await SendAsync(Route.Post, Fields("uuid", "u1", carbs: 20));

        TreatmentClientId.AllOf((await StoredAsync()).Single()).Should().Equal(null, null, "u1");
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task A_preBolus_meal_resent_with_other_notes_keeps_one_bolus_and_one_carbs_record(Route route)
    {
        await SendAsync(Route.Post, Fields(null, null, carbs: 30, insulin: 2, notes: "first", preBolus: 15));

        await SendAsync(route, Fields(null, null, carbs: 30, insulin: 2, notes: "second", preBolus: 15));

        var stored = await StoredAsync();
        stored.Should().ContainSingle(t => t.Insulin > 0);
        stored.Should().ContainSingle(t => t.Carbs > 0).Which.Notes.Should().Be("second");
    }

    [Fact]
    public async Task Post_WithDistinctIdentifiersAtOneTimeAndType_KeepsBoth()
    {
        await PostAsync(new[]
        {
            new { identifier = "11111111-1111-4111-8111-111111111111", eventType = "Carb Correction", created_at = PostedAt, carbs = 30 },
            new { identifier = "22222222-2222-4222-8222-222222222222", eventType = "Carb Correction", created_at = PostedAt, carbs = 30 },
        });

        (await StoredAsync()).Select(t => t.Carbs).Should().Equal(30d, 30d);
    }

    [Theory]
    [InlineData(Route.Put)]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    public async Task An_invalid_upload_under_the_served_id_of_a_synthetically_keyed_treatment_deletes_it(Route route)
    {
        await SendAsync(Route.Post, Fields(null, null, carbs: 20, notes: "first"));
        var served = MongoObjectId.FromGuid(Guid.Parse((await StoredAsync()).Single().Id!));

        var invalid = Fields(null, null, carbs: 20, notes: "second");
        invalid["_id"] = served;
        invalid["isValid"] = false;
        await SendAsync(route, invalid);

        (await StoredAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    public async Task An_invalid_upload_that_names_no_treatment_leaves_the_stored_one_with_its_content(Route route)
    {
        await SendAsync(Route.Post, Fields(null, null, carbs: 20));

        var invalid = Fields(null, null, carbs: 20);
        invalid["isValid"] = false;
        await SendAsync(route, invalid);

        (await StoredAsync()).Should().ContainSingle().Which.Carbs.Should().Be(20);
    }

    private const string Loop = "loop";
    private const string ImportLabel = "mongodb-import";

    private async Task<Dictionary<string, object?>> StoreMealAsync(string? source)
    {
        var meal = Fields(null, null, carbs: 30, insulin: 2, preBolus: 15);
        if (source is not null)
            meal["data_source"] = source;
        await SendAsync(Route.Post, meal);
        return meal;
    }

    private async Task<List<string?>> PartSourcesAsync()
    {
        _context.ChangeTracker.Clear();
        return
        [
            .. await _context.Boluses.AsNoTracking().Select(b => b.DataSource).ToListAsync(),
            .. await _context.CarbIntakes.AsNoTracking().Select(c => c.DataSource).ToListAsync(),
        ];
    }

    private async Task<string> ServedBolusIdAsync() =>
        MongoObjectId.FromGuid(Guid.Parse(await StoredBolusIdAsync()));

    private async Task<string> StoredBolusIdAsync() =>
        (await StoredAsync()).Single(t => t.Insulin > 0).Id
        ?? throw new InvalidOperationException("The stored bolus has no id.");

    [Theory]
    [InlineData(null)]
    [InlineData(ImportLabel)]
    public async Task A_v1_put_of_a_meal_by_id_names_a_source_and_claims_none_of_its_parts(string? stored)
    {
        var meal = await StoreMealAsync(stored);
        (await PartSourcesAsync()).Should().OnlyContain(s => s == stored);
        meal["_id"] = await StoredBolusIdAsync();
        meal["data_source"] = Loop;
        meal["notes"] = "edited";

        await SendAsync(Route.Put, meal);

        (await PartSourcesAsync()).Should().NotBeEmpty().And.OnlyContain(s => s == stored);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ImportLabel)]
    public async Task A_v1_put_that_splits_a_meal_stored_whole_keeps_every_part_under_the_stored_source(string? stored)
    {
        await _service.CreateTreatmentsAsync([new Treatment
        {
            EventType = "Meal Bolus",
            CreatedAt = PostedAt,
            Mills = DateTimeOffset.Parse(PostedAt).ToUnixTimeMilliseconds(),
            Carbs = 30,
            Insulin = 2,
            DataSource = stored,
        }]);
        (await PartSourcesAsync()).Should().HaveCount(2).And.OnlyContain(s => s == stored);
        var bolusId = await StoredBolusIdAsync();
        var meal = Fields(null, null, carbs: 30, insulin: 2, preBolus: 15);
        meal["_id"] = bolusId;
        meal["data_source"] = Loop;

        await SendAsync(Route.Put, meal);

        (await PartSourcesAsync()).Should().HaveCount(2).And.OnlyContain(s => s == stored);
        var bolusLegacyId = (await _context.Boluses.AsNoTracking().SingleAsync()).LegacyId;
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).LegacyId.Should().NotBe(bolusLegacyId, "the PUT split the meal");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ImportLabel)]
    public async Task A_v1_post_that_splits_a_meal_stored_whole_claims_both_halves_for_the_uploader(string? stored)
    {
        await _service.CreateTreatmentsAsync([new Treatment
        {
            EventType = "Meal Bolus",
            CreatedAt = PostedAt,
            Mills = DateTimeOffset.Parse(PostedAt).ToUnixTimeMilliseconds(),
            Carbs = 30,
            Insulin = 2,
            DataSource = stored,
        }]);
        var meal = Fields(null, null, carbs: 30, insulin: 2, preBolus: 15);
        meal["data_source"] = Loop;

        await SendAsync(Route.Post, meal);

        (await PartSourcesAsync()).Should().HaveCount(2).And.OnlyContain(s => s == Loop);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ImportLabel)]
    public async Task A_v1_put_of_a_treatment_by_id_names_a_source_and_claims_none_of_its_parts(string? stored)
    {
        var fields = Fields(null, null, carbs: 20, notes: "first");
        if (stored is not null)
            fields["data_source"] = stored;
        await SendAsync(Route.Post, fields);
        fields["_id"] = (await StoredAsync()).Single().Id;
        fields["data_source"] = Loop;
        fields["notes"] = "second";

        await SendAsync(Route.Put, fields);

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
        (await PartSourcesAsync()).Should().NotBeEmpty().And.OnlyContain(s => s == stored);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ImportLabel)]
    public async Task A_v1_post_replacing_the_same_meal_claims_its_parts_for_the_uploader(string? stored)
    {
        var meal = await StoreMealAsync(stored);
        meal["data_source"] = Loop;
        meal["notes"] = "again";

        await SendAsync(Route.Post, meal);

        (await PartSourcesAsync()).Should().NotBeEmpty().And.OnlyContain(s => s == Loop);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(ImportLabel)]
    public async Task A_v1_post_replacing_the_same_treatment_claims_it_for_the_uploader(string? stored)
    {
        var fields = Fields(null, null, carbs: 20, notes: "first");
        if (stored is not null)
            fields["data_source"] = stored;
        await SendAsync(Route.Post, fields);
        fields["data_source"] = Loop;
        fields["notes"] = "second";

        await SendAsync(Route.Post, fields);

        (await StoredAsync()).Should().ContainSingle().Which.Notes.Should().Be("second");
        (await PartSourcesAsync()).Should().NotBeEmpty().And.OnlyContain(s => s == Loop);
    }

    private const string BothIds = "aaaaaaaaaaaaaaaaaaaaaaaa";

    private static Dictionary<string, object?> Synced(
        double insulin, string? id = null, string syncIdentifier = "s1", string eventType = "Correction Bolus", string at = PostedAt)
    {
        var fields = new Dictionary<string, object?>
        {
            ["eventType"] = eventType,
            ["created_at"] = at,
            ["insulin"] = insulin,
            ["syncIdentifier"] = syncIdentifier,
        };
        if (id is not null)
            fields["_id"] = id;
        return fields;
    }

    [Theory]
    [InlineData(Route.Post, 2)]
    [InlineData(Route.Post, 3)]
    [InlineData(Route.PostInBatch, 2)]
    [InlineData(Route.PostInBatch, 3)]
    [InlineData(Route.Put, 2)]
    [InlineData(Route.Put, 3)]
    public async Task A_dose_stored_under_its_id_and_resent_with_its_syncIdentifier_alone_is_replaced(Route route, double insulin)
    {
        await SendAsync(Route.Post, Synced(2, BothIds));

        await SendAsync(route, Synced(insulin));

        (await StoredAsync()).Should().ContainSingle().Which.Insulin.Should().Be(insulin);
    }

    [Fact]
    public async Task PostArray_WithADoseUnderBothIdsAndThenItsSyncIdentifierAlone_KeepsTheLast()
    {
        var results = await PostAsync(new[] { Synced(2, BothIds), Synced(3), Synced(4) });

        results.Select(t => t.Insulin).Should().Equal(2d, 3d, 4d);
        (await StoredAsync()).Should().ContainSingle().Which.Insulin.Should().Be(4);
    }

    [Fact]
    public async Task PostArray_WithAResendAmongNewDoses_AnswersInTheOrderSentAndStoresEachOnce()
    {
        await PostAsync(Synced(2, BothIds));

        var results = await PostAsync(new[]
        {
            Synced(1, syncIdentifier: "s0", at: "2026-09-30T09:00:00.000Z"),
            Synced(3),
            Synced(5, syncIdentifier: "s2"),
        });

        results.Select(t => t.Insulin).Should().Equal(1d, 3d, 5d);
        (await StoredAsync()).Select(t => t.Insulin).Should().BeEquivalentTo([1d, 3d, 5d]);
    }

    [Fact]
    public async Task PostArray_WithTheSyncIdentifierAloneBeforeAndAfterBothIds_UpdatesTheOneStoredUnderIt()
    {
        await PostAsync(new[] { Synced(1), Synced(2, BothIds), Synced(3) });

        (await StoredAsync()).Select(t => t.Insulin).Should().BeEquivalentTo([2d, 3d]);
    }

    [Fact]
    public async Task Post_WithASyncIdentifierAConnectorsRowHolds_LeavesTheConnectorsRow()
    {
        var connectors = Synced(2, BothIds);
        connectors["data_source"] = "tidepool-connector";
        await PostAsync(connectors);

        await PostAsync(Synced(3));

        _context.ChangeTracker.Clear();
        (await _context.Boluses.AsNoTracking().Select(b => new { b.LegacyId, b.Insulin }).ToListAsync())
            .Should().BeEquivalentTo([new { LegacyId = BothIds, Insulin = 2d }, new { LegacyId = "s1", Insulin = 3d }]);
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.Put)]
    public async Task A_dose_stored_under_both_names_is_updated_under_its_syncIdentifier(Route route)
    {
        await PostAsync(Synced(1));
        await PostAsync(Synced(2, BothIds));

        await SendAsync(route, Synced(3));

        (await StoredAsync()).Select(t => t.Insulin).Should().BeEquivalentTo([2d, 3d]);
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task A_resend_by_syncIdentifier_keeps_the_client_id_it_omits(Route route)
    {
        var first = Synced(2, BothIds);
        first["id"] = "c1";
        await PostAsync(first);

        await SendAsync(route, Synced(3));

        TreatmentClientId.Of((await StoredAsync()).Should().ContainSingle().Subject).Should().Be("c1");
    }

    [Theory]
    [InlineData(Route.Post, null)]
    [InlineData(Route.PostInBatch, null)]
    [InlineData(Route.Put, null)]
    [InlineData(Route.Post, "uuid")]
    [InlineData(Route.Put, "uuid")]
    public async Task An_invalid_preBolus_meal_that_names_no_treatment_leaves_the_stored_bolus_and_carbs(Route route, string? clientIdField)
    {
        var meal = Fields(clientIdField, "u1", carbs: 40, insulin: 5, preBolus: 15);
        await PostAsync(meal);

        meal["isValid"] = false;
        await SendAsync(route, meal);

        var stored = await StoredAsync();
        stored.Should().ContainSingle(t => t.Insulin > 0);
        stored.Should().ContainSingle(t => t.Carbs > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PostArray_WithAValidAndAnInvalidPreBolusMealOfOneContent_KeepsTheValidOne(bool validFirst)
    {
        var valid = Fields(null, null, carbs: 40, insulin: 5, preBolus: 15);
        var invalid = new Dictionary<string, object?>(valid) { ["isValid"] = false };

        await PostAsync(validFirst ? new[] { valid, invalid } : new[] { invalid, valid });

        var stored = await StoredAsync();
        stored.Should().ContainSingle(t => t.Insulin > 0);
        stored.Should().ContainSingle(t => t.Carbs > 0);
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task A_preBolus_meal_under_the_served_id_of_one_sent_without_an_id_replaces_both_halves(Route route)
    {
        await PostAsync(Fields(null, null, carbs: 40, insulin: 5, preBolus: 15));

        var edited = Fields("_id", await ServedBolusIdAsync(), carbs: 50, insulin: 6, preBolus: 15);
        await SendAsync(route, edited);

        var stored = await StoredAsync();
        stored.Should().ContainSingle(t => t.Insulin > 0).Which.Insulin.Should().Be(6);
        stored.Should().ContainSingle(t => t.Carbs > 0).Which.Carbs.Should().Be(50);
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task An_invalid_preBolus_meal_under_the_served_id_of_one_sent_without_an_id_deletes_both_halves(Route route)
    {
        var meal = Fields(null, null, carbs: 40, insulin: 5, preBolus: 15);
        await PostAsync(meal);

        meal["_id"] = await ServedBolusIdAsync();
        meal["isValid"] = false;
        await SendAsync(route, meal);

        (await StoredAsync()).Should().BeEmpty();
    }

    /// <summary>A bolus matched by its time and amount says nothing of carbs its meal holds at another time.</summary>
    /// <param name="route">How the bolus is sent again.</param>
    /// <param name="keyed">Whether both halves are stored under one legacy id.</param>
    [Theory]
    [InlineData(Route.Post, false)]
    [InlineData(Route.Post, true)]
    [InlineData(Route.PostInBatch, false)]
    [InlineData(Route.Put, false)]
    [InlineData(Route.Put, true)]
    public async Task A_bolus_sent_again_without_an_id_leaves_the_carbs_of_its_meal_at_another_time(Route route, bool keyed)
    {
        await StoreMealInHalvesAsync(keyed ? "meal" : null);

        await SendAsync(route, Bolus());

        var stored = await StoredAsync();
        stored.Sum(t => t.Carbs ?? 0).Should().Be(30);
        stored.Sum(t => t.Insulin ?? 0).Should().Be(2);
        (await _context.CarbIntakes.AsNoTracking().SingleAsync()).Timestamp.Should().Be(HalfTime(10));
        (await _context.Boluses.AsNoTracking().SingleAsync()).Timestamp.Should().Be(HalfTime(0));
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task A_bolus_sent_again_by_its_id_takes_out_the_carbs_of_its_meal(Route route)
    {
        await StoreMealInHalvesAsync("meal");
        var bolus = Bolus();
        bolus["_id"] = "meal";

        await SendAsync(route, bolus);

        (await StoredAsync()).Should().ContainSingle().Which.Should().Match<Treatment>(t => t.Insulin == 2 && t.Carbs == null);
    }

    private static Dictionary<string, object?> Bolus()
    {
        var bolus = Fields(null, null, insulin: 2, notes: "sent again");
        bolus["eventType"] = "Correction Bolus";
        return bolus;
    }

    private static DateTime HalfTime(int minutes) => DateTimeOffset.Parse(PostedAt).UtcDateTime.AddMinutes(minutes);

    /// <summary>One meal: 2 U at <see cref="PostedAt"/> and 30 g ten minutes later.</summary>
    private async Task StoreMealInHalvesAsync(string? legacyId)
    {
        var meal = Guid.CreateVersion7();
        _context.Boluses.Add(new BolusEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, CorrelationId = meal, LegacyId = legacyId, Insulin = 2, Timestamp = HalfTime(0),
        });
        _context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(), TenantId = TenantId, CorrelationId = meal, LegacyId = legacyId, Carbs = 30, Timestamp = HalfTime(10),
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData("s2", "Correction Bolus", PostedAt)]
    [InlineData("s1", "Snack Bolus", PostedAt)]
    [InlineData("s1", "Correction Bolus", "2026-09-30T10:00:01.000Z")]
    public async Task Post_WithAnotherSyncIdentifierTypeOrTime_KeepsBoth(string syncIdentifier, string eventType, string at)
    {
        await PostAsync(Synced(2, BothIds));

        await PostAsync(Synced(3, syncIdentifier: syncIdentifier, eventType: eventType, at: at));

        (await StoredAsync()).Select(t => t.Insulin).Should().BeEquivalentTo([2d, 3d]);
    }

    [Fact]
    public async Task Post_OfADoseStoredUnderItsSyncIdentifier_UpdatesItThoughItsTimeChanged()
    {
        await PostAsync(Synced(2));

        await PostAsync(Synced(3, at: "2026-09-30T10:05:00.000Z"));

        (await StoredAsync()).Should().ContainSingle().Which.Insulin.Should().Be(3);
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task An_invalid_upload_that_names_a_dose_by_its_syncIdentifier_deletes_it(Route route)
    {
        await SendAsync(Route.Post, Synced(2, BothIds));

        var invalid = Synced(2);
        invalid["isValid"] = false;
        await SendAsync(route, invalid);

        (await StoredAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(Route.Post)]
    [InlineData(Route.PostInBatch)]
    [InlineData(Route.Put)]
    public async Task A_preBolus_meal_resent_with_its_syncIdentifier_alone_keeps_one_bolus_and_one_carbs_record(Route route)
    {
        var meal = Fields("syncIdentifier", "s1", carbs: 30, insulin: 2, preBolus: 15);
        meal["_id"] = BothIds;
        await SendAsync(Route.Post, meal);

        await SendAsync(route, Fields("syncIdentifier", "s1", carbs: 45, insulin: 3, preBolus: 15));

        var stored = await StoredAsync();
        stored.Should().ContainSingle(t => t.Insulin > 0).Which.Insulin.Should().Be(3);
        stored.Should().ContainSingle(t => t.Carbs > 0).Which.Carbs.Should().Be(45);
    }

    [Theory]
    [InlineData(Route.Post, false)]
    [InlineData(Route.Post, true)]
    [InlineData(Route.PostInBatch, false)]
    [InlineData(Route.PostInBatch, true)]
    [InlineData(Route.Put, false)]
    [InlineData(Route.Put, true)]
    public async Task A_preBolus_meal_sent_with_isValid_false_leaves_no_carbs(Route route, bool stored)
    {
        var meal = Fields("_id", "meal-1", carbs: 40, insulin: 5, preBolus: 15);
        if (stored)
        {
            await SendAsync(Route.Post, meal);
            (await StoredAsync()).Should().HaveCount(2);
        }

        meal["isValid"] = false;
        await SendAsync(route, meal);

        (await StoredAsync()).Should().BeEmpty();
    }

    private static object Carbs(string eventType, double carbs, string? notes = null) =>
        new { eventType, created_at = PostedAt, carbs, notes };

    private static Dictionary<string, object?> Fields(
        string? clientIdField, string? clientId, double? carbs = null, double? insulin = null, string? notes = null,
        double? preBolus = null)
    {
        var fields = new Dictionary<string, object?>
        {
            ["eventType"] = "Meal Bolus",
            ["created_at"] = PostedAt,
            ["carbs"] = carbs,
            ["insulin"] = insulin,
            ["notes"] = notes,
        };
        if (preBolus is not null)
            fields["preBolus"] = preBolus;
        if (clientIdField is not null)
            fields[clientIdField] = clientId;
        return fields;
    }

    private async Task SendAsync(Route route, Dictionary<string, object?> fields)
    {
        var body = JsonSerializer.SerializeToElement(fields);
        switch (route)
        {
            case Route.Post:
                await PostAsync(body);
                break;
            case Route.PostInBatch:
                await PostAsync(new[] { body });
                break;
            default:
                (await _controller.SaveTreatments(body)).Result.Should().BeOfType<OkObjectResult>();
                break;
        }
    }

    private async Task<Treatment[]> PostAsync(object body)
    {
        var result = await _controller.CreateTreatments(JsonSerializer.SerializeToElement(body));
        return result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<Treatment[]>().Subject;
    }

    private async Task<List<Treatment>> StoredAsync() =>
        (await _service.GetTreatmentsAsync(count: 100)).ToList();
}
