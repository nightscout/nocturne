using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.V4;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// Trio's lowercase <c>id</c> through the v1 service path an api-secret upload and
/// <c>DELETE /api/v1/treatments?find[id][$eq]=…</c> take: <see cref="TreatmentService"/>, the
/// <see cref="TreatmentReadService"/> store, the legacy-id delete fan-out and the user-tombstone
/// recreation guard. See <see cref="TreatmentClientId"/>.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentClientIdRoundTripTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private const string CarbId = "0B6F7E4A-1C2D-4E3F-8A9B-0C1D2E3F4A5B";
    private const string EditedCarbId = "C4B3A2F1-0E9D-4C8B-9A7F-6E5D4C3B2A10";
    private const string FpuId = "7D3C2B1A-9E8F-4A6B-8C5D-4E3F2A1B0C9D";
    private const string EditedFpuId = "1A2B3C4D-5E6F-4A7B-8C9D-0E1F2A3B4C5D";
    private const string MealTime = "2026-01-01T12:00:00.000Z";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TreatmentService _service;
    private readonly CarbIntakeRepository _carbRepo;
    private readonly DeviceEventRepository _deviceEventRepo;

    public TreatmentClientIdRoundTripTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();

        IAuditContext apiSecretCaller = new AuditContext
        {
            SubjectId = Guid.Parse("00000000-0000-0000-0000-0000000000aa"),
            SubjectName = "uploader",
            AuthType = "ApiSecret",
            Endpoint = "DELETE /api/v1/treatments",
        };

        var dedup = new Mock<IDuplicateLinker>().Object;
        var ctxFactory = new TestNocturneDbContextFactory(_context);
        var bolusRepo = new BolusRepository(ctxFactory, dedup, apiSecretCaller, NullLogger<BolusRepository>.Instance);
        var carbRepo = _carbRepo = new CarbIntakeRepository(ctxFactory, dedup, apiSecretCaller, NullLogger<CarbIntakeRepository>.Instance);
        var bgCheckRepo = new BGCheckRepository(ctxFactory, dedup, apiSecretCaller, NullLogger<BGCheckRepository>.Instance);
        var noteRepo = new NoteRepository(ctxFactory, dedup, apiSecretCaller, NullLogger<NoteRepository>.Instance);
        var deviceEventRepo = _deviceEventRepo = new DeviceEventRepository(ctxFactory, dedup, apiSecretCaller, NullLogger<DeviceEventRepository>.Instance);
        var bolusCalcRepo = new BolusCalculationRepository(ctxFactory, dedup, apiSecretCaller, NullLogger<BolusCalculationRepository>.Instance);

        var tempBasalRepo = new Mock<ITempBasalRepository>().AnswersBatchFormsPerRecord();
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
            audit: apiSecretCaller);

        var projection = new V4ToLegacyProjectionService(
            TestLegacyRepositories.Of(
                boluses: bolusRepo,
                carbIntakes: carbRepo,
                bgChecks: bgCheckRepo,
                notes: noteRepo,
                deviceEvents: deviceEventRepo,
                tempBasals: tempBasalRepo.Object,
                bolusCalculations: bolusCalcRepo,
                profileActivations: ProfileActivationTestDeps.Repository(_context)),
            foods.Object,
            _context.AsFactory(),
            NullLogger<V4ToLegacyProjectionService>.Instance);


        var store = new TreatmentReadService(
            projection,
            decomposer,
            TestLegacyRepositories.Of(
                tempBasals: tempBasalRepo.Object,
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
            store, decomposer, Mock.Of<ITreatmentCache>(), Mock.Of<IDataEventSink<Treatment>>(),
            NullLogger<TreatmentService>.Instance,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static string TrioCarb(string id, int carbs, string createdAt = MealTime, string? note = null, int? absorptionTime = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id, ["enteredBy"] = "Trio", ["eventType"] = "Carb Correction",
            ["carbs"] = carbs, ["fat"] = 0, ["protein"] = 0, ["notes"] = note,
            ["absorptionTime"] = absorptionTime,
            ["created_at"] = createdAt,
        });

    private async Task<BulkWrite<Treatment>> UploadAsync(params string[] json) =>
        await _service.CreateTreatmentsAsync(json.Select(j => JsonSerializer.Deserialize<Treatment>(j)!));

    private Task<long> TrioDeleteAsync(string id) => _service.DeleteTreatmentsAsync($"find[id][$eq]={id}");

    private async Task<List<(double? Carbs, string? Id, long Mills)>> CarbsAsync() =>
        (await _service.GetTreatmentsAsync(count: 100))
            .Where(t => t.Carbs is not null)
            .Select(t => (t.Carbs, ClientIdOf(t), t.Mills))
            .ToList();

    private static string? ClientIdOf(Treatment t) =>
        JsonSerializer.SerializeToElement(t).TryGetProperty("id", out var id) ? id.GetString() : null;

    /// <summary>
    /// A treatment sent with an id of its own is served under another one, and a search finds it by either, under
    /// either name.
    /// </summary>
    [Theory]
    [InlineData("_id")]
    [InlineData("identifier")]
    public async Task Search_ByTheIdATreatmentWasSentWith_FindsItUnderBothFieldNames(string field)
    {
        const string sent = "aaps-4f1c2d3e-0001";
        const string other = "aaps-4f1c2d3e-0002";
        static string Note(string id, string at) =>
            $$"""{"_id":"{{id}}","eventType":"Note","notes":"{{id}}","created_at":"{{at}}"}""";
        await UploadAsync(
            Note(sent, "2026-01-01T12:00:00.000Z"), Note(other, "2026-01-01T13:00:00.000Z"),
            Note("aaps-4f1c2d3e-0003", "2026-01-01T14:00:00.000Z"));

        async Task<List<string?>> Notes(string find) =>
            (await _service.QueryTreatmentsAsync(new TreatmentQuery { Find = find, Count = 10, IncludesDeletedWhenNamed = false }))
                .Select(t => t.Notes).ToList();

        var served = (await _service.GetTreatmentByIdAsync(sent))!;
        JsonSerializer.SerializeToElement(served).GetProperty("identifier").GetString().Should().NotBe(sent);

        (await Notes($$"""{"{{field}}":"{{sent}}"}""")).Should().Equal(sent);
        (await Notes($$"""{"{{field}}":{"$in":["{{sent}}","{{other}}"]} }""")).Should().Equal(other, sent);
        (await Notes($$"""{"{{field}}":"{{sent}}","eventType":"Site Change"}""")).Should().BeEmpty();
        (await _service.CountTreatmentsAsync($$"""{"{{field}}":"{{sent}}"}""")).Should().Be(1);
    }

    [Fact]
    public async Task Edit_ChangedCarbs_LeavesOnlyTheReplacement()
    {
        await UploadAsync(TrioCarb(CarbId, 30));

        (await TrioDeleteAsync(CarbId)).Should().Be(1);
        (await UploadAsync(TrioCarb(EditedCarbId, 45))).SkippedDeleted.Should().Be(0);

        (await CarbsAsync()).Should().ContainSingle().Which.Should().Be((45d, EditedCarbId, 1767268800000L));
    }

    /// <summary>
    /// Trio builds its delete with <c>URLComponents</c>, which percent-encodes the brackets of
    /// <c>find[id][$eq]</c>.
    /// </summary>
    [Fact]
    public async Task Edit_ThroughTheV1BulkDeleteAsTrioEncodesIt_LeavesOneMeal()
    {
        await UploadAsync(TrioCarb(CarbId, 30));

        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = Scope.Normalize([Scope.FullAccess]);
        httpContext.Request.QueryString = new QueryString($"?find%5Bid%5D%5B$eq%5D={CarbId}");
        var controller = new TreatmentsController(
            _service, Mock.Of<IDocumentProcessingService>(),
            new FakeTimeProvider(DateTimeOffset.Parse(MealTime).AddHours(1)),
            NullLogger<TreatmentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
        (await controller.BulkDeleteTreatments()).Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeEquivalentTo(LegacyDeleteStatus.For(1));

        await UploadAsync(TrioCarb(EditedCarbId, 45));

        (await CarbsAsync()).Should().ContainSingle().Which.Should().Be((45d, EditedCarbId, 1767268800000L));
        await using var ctx = _db.CreateContext();
        ctx.CarbIntakes.Where(c => c.Carbs > 0).Select(c => c.Carbs).Should().Equal(45d);
    }

    /// <summary>
    /// A fat/protein-only edit, or an edit saved unchanged: same time, carbs and note, so the
    /// synthetic identity repeats and the delete left a user tombstone on it.
    /// </summary>
    [Fact]
    public async Task Edit_SameValues_IsNotSwallowedByTheUserTombstone()
    {
        await UploadAsync(TrioCarb(CarbId, 30, note: "toast"));
        await TrioDeleteAsync(CarbId);

        await using (var ctx = _db.CreateContext())
        {
            var legacyId = ctx.CarbIntakes.IgnoreQueryFilters().Single().LegacyId!;
            (await ctx.GetBlockingLegacyIdsAsync<CarbIntakeEntity>([legacyId])).DeletedByUser
                .Should().Contain(legacyId, "the api-secret delete must leave a user tombstone for this to test the guard");
        }

        (await UploadAsync(TrioCarb(EditedCarbId, 30, note: "toast"))).SkippedDeleted.Should().Be(0);

        (await CarbsAsync()).Should().ContainSingle().Which.Id.Should().Be(EditedCarbId);
    }

    [Fact]
    public async Task Edit_ThereAndBack_LeavesTheLatestValue()
    {
        const string backId = "9F8E7D6C-5B4A-4392-8170-6F5E4D3C2B1A";
        await UploadAsync(TrioCarb(CarbId, 30));
        await TrioDeleteAsync(CarbId);
        await UploadAsync(TrioCarb(EditedCarbId, 45));
        await TrioDeleteAsync(EditedCarbId);
        (await UploadAsync(TrioCarb(backId, 30))).SkippedDeleted.Should().Be(0);

        (await CarbsAsync()).Should().ContainSingle().Which.Should().Be((30d, backId, 1767268800000L));
    }

    /// <summary>
    /// Trio's fat/protein deletion: one <c>find[id]</c> for the carb equivalents (which all carry the
    /// fpuID), one for the carb, then the regenerated entries under fresh ids at the same times.
    /// </summary>
    [Fact]
    public async Task FatProteinEdit_RegeneratedEquivalents_ReplaceTheOldOnes()
    {
        await UploadAsync(
            TrioCarb(CarbId, 30),
            TrioCarb(FpuId, 10, "2026-01-01T13:00:00.000Z"),
            TrioCarb(FpuId, 10, "2026-01-01T13:30:00.000Z"));
        (await CarbsAsync()).Should().HaveCount(3);

        (await TrioDeleteAsync(FpuId)).Should().Be(2);
        (await TrioDeleteAsync(CarbId)).Should().Be(1);

        (await UploadAsync(
            TrioCarb(EditedCarbId, 30),
            TrioCarb(EditedFpuId, 10, "2026-01-01T13:00:00.000Z"),
            TrioCarb(EditedFpuId, 10, "2026-01-01T13:30:00.000Z"))).SkippedDeleted.Should().Be(0);

        var carbs = await CarbsAsync();
        carbs.Should().HaveCount(3);
        carbs.Select(c => c.Id).Should().BeEquivalentTo([EditedCarbId, EditedFpuId, EditedFpuId]);
    }

    [Fact]
    public async Task BulkCreate_OverAUserTombstone_CreatesOnlyAnotherClientRecord()
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        await TrioDeleteAsync(CarbId);
        var legacyId = TombstonedLegacyId(ctx => ctx.CarbIntakes);

        V4Models.CarbIntake Record(string clientId) => new()
        {
            LegacyId = legacyId,
            Timestamp = DateTime.Parse(MealTime).ToUniversalTime(),
            Carbs = 30,
            AdditionalProperties = new() { [TreatmentClientId.Field] = clientId },
        };

        (await _carbRepo.BulkCreateAsync([Record(CarbId)], WriteOrigin.Live)).SkippedDeleted.Should().Be(1);
        (await _carbRepo.BulkCreateAsync([Record(EditedCarbId)], WriteOrigin.Live)).SkippedDeleted.Should().Be(0);

        (await CarbsAsync()).Should().ContainSingle().Which.Id.Should().Be(EditedCarbId);
    }

    [Fact]
    public async Task SyncUpsertBulkCreate_OverAUserTombstone_CreatesOnlyAnotherClientRecord()
    {
        const string siteChange = """{"id":"{0}","enteredBy":"Trio","eventType":"Site Change","created_at":"2026-01-01T12:00:00.000Z"}""";
        await UploadAsync(siteChange.Replace("{0}", CarbId));
        await TrioDeleteAsync(CarbId);
        var legacyId = TombstonedLegacyId(ctx => ctx.DeviceEvents);

        V4Models.DeviceEvent Record(string clientId) => new()
        {
            LegacyId = legacyId,
            Timestamp = DateTime.Parse(MealTime).ToUniversalTime(),
            EventType = DeviceEventType.SiteChange,
            AdditionalProperties = new() { [TreatmentClientId.Field] = clientId },
        };

        (await _deviceEventRepo.BulkCreateAsync([Record(CarbId)], WriteOrigin.Live)).SkippedDeleted.Should().Be(1);
        (await _deviceEventRepo.BulkCreateAsync([Record(EditedCarbId)], WriteOrigin.Live)).SkippedDeleted.Should().Be(0);

        var projected = (await _service.GetTreatmentsAsync(count: 10)).Should().ContainSingle().Subject;
        ClientIdOf(projected).Should().Be(EditedCarbId);
    }

    private string TombstonedLegacyId<TEntity>(Func<NocturneDbContext, IQueryable<TEntity>> set)
        where TEntity : V4TimeSeriesEntityBase
    {
        using var ctx = _db.CreateContext();
        return set(ctx).IgnoreQueryFilters().Single().LegacyId!;
    }

    /// <summary>An identity the uploader named is not the content-derived one a Trio edit repeats.</summary>
    [Theory]
    [InlineData("_id", "65a1b2c3d4e5f60718293a4b")]
    [InlineData("syncIdentifier", "uploader-sync-0001")]
    public async Task NamedIdentity_WithANewClientId_StaysDeleted(string field, string identity)
    {
        string Carb(string clientId) => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [field] = identity, ["id"] = clientId, ["enteredBy"] = "Trio",
            ["eventType"] = "Carb Correction", ["carbs"] = 30, ["created_at"] = MealTime,
        });

        await UploadAsync(Carb(CarbId));
        (await TrioDeleteAsync(CarbId)).Should().Be(1);

        (await UploadAsync(Carb(EditedCarbId))).SkippedDeleted.Should().Be(1);

        (await CarbsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ResendOfTheDeletedRecord_StaysDeleted()
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        await TrioDeleteAsync(CarbId);

        (await UploadAsync(TrioCarb(CarbId, 30))).SkippedDeleted.Should().Be(1);

        (await CarbsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task RecordDeletedBeforeItsIdWasKept_IsNotRecreatedByAnUploadCarryingOne()
    {
        const string preUpgrade = """{"enteredBy":"Trio","eventType":"Carb Correction","carbs":30,"created_at":"2026-01-01T12:00:00.000Z"}""";
        await UploadAsync(preUpgrade);
        var stored = (await _service.GetTreatmentsAsync(count: 10)).Single();
        (await _service.DeleteTreatmentAsync(stored.Id!)).Should().BeTrue();

        (await UploadAsync(TrioCarb(CarbId, 30))).SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task Put_WithoutId_KeepsTheStoredClientId()
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        var stored = (await _service.GetTreatmentsAsync(count: 10)).Single();

        var replacement = JsonSerializer.Deserialize<Treatment>(
            """{"enteredBy":"Trio","eventType":"Carb Correction","carbs":30,"notes":"edited","created_at":"2026-01-01T12:00:00.000Z"}""")!;
        await _service.UpdateTreatmentAsync(WireIdOf(stored), replacement);

        (await CarbsAsync()).Should().ContainSingle().Which.Id.Should().Be(CarbId);
        (await TrioDeleteAsync(CarbId)).Should().Be(1);
    }

    [Theory]
    [InlineData("v1", "null")]
    [InlineData("v1", "\"\"")]
    [InlineData("v3", "null")]
    [InlineData("v3", "\"\"")]
    public async Task Put_WithANullOrEmptyId_KeepsTheStoredClientId(string version, string id)
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        var stored = (await _service.GetTreatmentsAsync(count: 10)).Single();
        var replacement = JsonSerializer.Deserialize<Treatment>(
            $$"""{"id":{{id}},"enteredBy":"Trio","eventType":"Carb Correction","carbs":30,"notes":"edited","created_at":"{{MealTime}}"}""")!;

        _ = await PutAsync(version, WireIdOf(stored), replacement);

        (await CarbsAsync()).Should().ContainSingle().Which.Id.Should().Be(CarbId);
        (await TrioDeleteAsync(CarbId)).Should().Be(1);
    }

    private static string TrioPreBolusMeal(string? id) =>
        $$"""{"id":{{id}},"enteredBy":"Trio","eventType":"Meal Bolus","insulin":2,"carbs":30,"preBolus":15,"notes":"edited","created_at":"{{MealTime}}"}""";

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    public async Task V1Put_OfAPreBolusMeal_WithANullOrEmptyId_KeepsTheStoredClientId(string id)
    {
        await _service.CreateV1TreatmentsAsync([JsonSerializer.Deserialize<Treatment>(TrioPreBolusMeal($"\"{CarbId}\""))!]);
        var bolus = (await _service.GetTreatmentsAsync(count: 10)).Single(t => t.Insulin > 0);

        _ = await _service.UpdateV1TreatmentAsync(WireIdOf(bolus), JsonSerializer.Deserialize<Treatment>(TrioPreBolusMeal(id))!);

        ClientIdOf((await _service.GetTreatmentsAsync(count: 10)).Single(t => t.Insulin > 0)).Should().Be(CarbId);
        (await TrioDeleteAsync(CarbId)).Should().BePositive();
    }

    private static string WireIdOf(Treatment served) =>
        JsonSerializer.SerializeToElement(served).GetProperty("_id").GetString()!;

    private Task<Treatment?> PutAsync(string version, string wireId, Treatment replacement) =>
        version == "v1"
            ? _service.UpdateV1TreatmentAsync(wireId, replacement)
            : _service.UpdateTreatmentAsync(wireId, replacement);

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task Put_ThatChangesTheClientIdOfASyntheticIdRecord_StoresTheEditAndAnswersIt(string version)
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        var stored = (await _service.GetTreatmentsAsync(count: 10)).Single();

        var answered = await PutAsync(version, WireIdOf(stored), JsonSerializer.Deserialize<Treatment>(TrioCarb(EditedCarbId, 45))!);

        (answered!.Carbs, ClientIdOf(answered)).Should().Be((45d, EditedCarbId));
        (await CarbsAsync()).Should().ContainSingle().Which.Should().Be((45d, EditedCarbId, 1767268800000L));
    }

    [Fact]
    public async Task Put_OfAMealBolusAsCarbsOnly_WithAnotherClientId_ReplacesTheWholeMeal()
    {
        await UploadAsync(
            $$"""{"id":"{{CarbId}}","enteredBy":"Trio","eventType":"Meal Bolus","insulin":2,"carbs":30,"created_at":"{{MealTime}}"}""");
        var meal = (await _service.GetTreatmentsAsync(count: 10)).Single(t => t.Insulin > 0);

        await _service.UpdateTreatmentAsync(WireIdOf(meal), JsonSerializer.Deserialize<Treatment>(TrioCarb(EditedCarbId, 45))!);

        var treatments = await _service.GetTreatmentsAsync(count: 10);
        treatments.Should().ContainSingle().Which.Insulin.Should().BeNull();
        (await CarbsAsync()).Should().ContainSingle().Which.Should().Be((45d, EditedCarbId, 1767268800000L));
    }

    [Fact]
    public async Task ClientIdSharedByEquivalents_IsNotTheLegacyId()
    {
        await UploadAsync(
            TrioCarb(FpuId, 10, "2026-01-01T13:00:00.000Z"),
            TrioCarb(FpuId, 10, "2026-01-01T13:30:00.000Z"));

        await using var ctx = _db.CreateContext();
        var legacyIds = ctx.CarbIntakes.Select(c => c.LegacyId).ToList();
        legacyIds.Should().HaveCount(2).And.OnlyHaveUniqueItems().And.AllSatisfy(id => id.Should().StartWith("syn-"));
    }

    [Fact]
    public async Task ExplicitObjectId_StillWinsOverClientId()
    {
        const string objectId = "65a1b2c3d4e5f60718293a4b";
        await UploadAsync($$"""{"_id":"{{objectId}}","id":"{{CarbId}}","eventType":"Carb Correction","carbs":20,"created_at":"{{MealTime}}"}""");

        await using var ctx = _db.CreateContext();
        ctx.CarbIntakes.Single().LegacyId.Should().Be(objectId);
    }

    [Fact]
    public async Task LoopSyncIdentifier_WithoutClientId_IsUnchanged()
    {
        const string syncIdentifier = "loop-sync-0001";
        await UploadAsync($$"""{"syncIdentifier":"{{syncIdentifier}}","enteredBy":"Loop","eventType":"Correction Bolus","insulin":1.5,"created_at":"{{MealTime}}"}""");

        await using (var ctx = _db.CreateContext())
        {
            var bolus = ctx.Boluses.Single();
            bolus.LegacyId.Should().Be(syncIdentifier);
            bolus.AdditionalPropertiesJson.Should().Be("""{"enteredBy":"Loop"}""");
        }

        var projected = (await _service.GetTreatmentsAsync(count: 10)).Should().ContainSingle().Subject;
        JsonSerializer.SerializeToElement(projected).TryGetProperty("id", out _).Should().BeFalse();
    }

    /// <summary>The id <see cref="TrioCarb"/> of 30 g was stored under before client ids were hashed.</summary>
    private const string PreUpgradeCarbsId = "syn-abda182dc104c0307b5dcb22850414106e08ab8d913e4c3da025a69be511";

    private async Task PostToV1Async(string json)
    {
        var controller = new TreatmentsController(
            _service,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            TimeProvider.System,
            NullLogger<TreatmentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        (await controller.CreateTreatments(JsonDocument.Parse(json).RootElement)).Result
            .Should().BeOfType<OkObjectResult>();
    }

    private async Task StoreAsBeforeClientIdsWereHashedAsync(string json)
    {
        await UploadAsync(json);
        await using var ctx = _db.CreateContext();
        await ctx.CarbIntakes.ExecuteUpdateAsync(s => s.SetProperty(c => c.LegacyId, PreUpgradeCarbsId));
    }

    private async Task<List<string?>> CarbLegacyIdsAsync()
    {
        await using var ctx = _db.CreateContext();
        return await ctx.CarbIntakes.IgnoreQueryFilters().Select(c => c.LegacyId).ToListAsync();
    }

    [Fact]
    public async Task V1Post_SameContentWithAnotherClientId_IsASecondRecord()
    {
        await PostToV1Async(TrioCarb(CarbId, 30));
        await PostToV1Async(TrioCarb(EditedCarbId, 30));
        await PostToV1Async(TrioCarb(CarbId, 30));
        await PostToV1Async(TrioCarb(EditedCarbId, 30));

        (await CarbsAsync()).Select(c => c.Id).Should().BeEquivalentTo([CarbId, EditedCarbId]);
        (await CarbLegacyIdsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task PreUpgradeRecord_ResentWithItsClientId_StaysOneRecord()
    {
        await StoreAsBeforeClientIdsWereHashedAsync(TrioCarb(CarbId, 30));

        await UploadAsync(TrioCarb(CarbId, 30));

        (await CarbLegacyIdsAsync()).Should().Equal(PreUpgradeCarbsId);
        (await CarbsAsync()).Should().ContainSingle().Which.Id.Should().Be(CarbId);
    }

    [Fact]
    public async Task PreUpgradeRecord_StoredWithoutAClientIdTheReSendCarries_StaysOneRecord()
    {
        await StoreAsBeforeClientIdsWereHashedAsync(TrioCarb(CarbId, 30));

        await UploadAsync(TrioCarb(CarbId, 30).Replace("{", """{"uuid":"xdrip-0001",""", StringComparison.Ordinal));

        (await CarbLegacyIdsAsync()).Should().Equal(PreUpgradeCarbsId);
    }

    [Fact]
    public async Task PreUpgradeRecord_IsNotTakenBySameContentWithAnotherClientId()
    {
        await StoreAsBeforeClientIdsWereHashedAsync(TrioCarb(CarbId, 30));

        await UploadAsync(TrioCarb(EditedCarbId, 30));

        (await CarbsAsync()).Select(c => c.Id).Should().BeEquivalentTo([CarbId, EditedCarbId]);
        (await CarbLegacyIdsAsync()).Should().HaveCount(2).And.Contain(PreUpgradeCarbsId);
    }

    [Fact]
    public async Task PreUpgradeRecord_DeletedByTheUser_StaysDeletedWhenResent()
    {
        await StoreAsBeforeClientIdsWereHashedAsync(TrioCarb(CarbId, 30));
        (await TrioDeleteAsync(CarbId)).Should().Be(1);

        (await UploadAsync(TrioCarb(CarbId, 30))).SkippedDeleted.Should().Be(1);

        (await CarbsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task PreUpgradeRecord_DeletedByTheUser_DoesNotSwallowATrioEdit()
    {
        await StoreAsBeforeClientIdsWereHashedAsync(TrioCarb(CarbId, 30));
        (await TrioDeleteAsync(CarbId)).Should().Be(1);

        (await UploadAsync(TrioCarb(EditedCarbId, 30))).SkippedDeleted.Should().Be(0);

        (await CarbsAsync()).Should().ContainSingle().Which.Id.Should().Be(EditedCarbId);
    }

    [Theory]
    [InlineData("_id", "65a1b2c3d4e5f60718293a4b")]
    [InlineData("syncIdentifier", "uploader-sync-0001")]
    public async Task NamedIdentity_IsNotMovedOntoAPreUpgradeRecordOfTheSameClient(string field, string identity)
    {
        await StoreAsBeforeClientIdsWereHashedAsync(TrioCarb(CarbId, 30));

        await UploadAsync(TrioCarb(CarbId, 30).Replace("{", $$"""{"{{field}}":"{{identity}}",""", StringComparison.Ordinal));

        (await CarbLegacyIdsAsync()).Should().BeEquivalentTo([PreUpgradeCarbsId, identity]);
    }

    [Fact]
    public async Task PreUpgradeTrioEdit_BesideTheTombstoneItReplaced_IsUpdatedWhenResent()
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        await UploadAsync(TrioCarb(EditedCarbId, 30));
        (await TrioDeleteAsync(CarbId)).Should().Be(1);
        await using (var ctx = _db.CreateContext())
            await ctx.CarbIntakes.IgnoreQueryFilters().ExecuteUpdateAsync(s => s.SetProperty(c => c.LegacyId, PreUpgradeCarbsId));

        await UploadAsync(TrioCarb(EditedCarbId, 30));

        (await CarbLegacyIdsAsync()).Should().Equal(PreUpgradeCarbsId, PreUpgradeCarbsId);
        (await CarbsAsync()).Should().ContainSingle().Which.Id.Should().Be(EditedCarbId);
    }

    private async Task MoveEveryCarbsRowToThePreUpgradeIdAsync()
    {
        await using var ctx = _db.CreateContext();
        await ctx.CarbIntakes.IgnoreQueryFilters().ExecuteUpdateAsync(s => s.SetProperty(c => c.LegacyId, PreUpgradeCarbsId));
    }

    private async Task<List<string?>> LiveCarbsClientIdsAsync()
    {
        await using var ctx = _db.CreateContext();
        return await ctx.CarbIntakes.Select(c => c.AdditionalPropertiesJson).ToListAsync();
    }

    [Fact]
    public async Task PreUpgradeTrioEdit_BesideTheTombstoneItReplaced_DoesNotTakeAResendOfTheDeletedRecord()
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        await UploadAsync(TrioCarb(EditedCarbId, 30));
        (await TrioDeleteAsync(CarbId)).Should().Be(1);
        await MoveEveryCarbsRowToThePreUpgradeIdAsync();
        var edit = await LiveCarbsClientIdsAsync();

        (await UploadAsync(TrioCarb(CarbId, 30))).SkippedDeleted.Should().Be(1);

        (await LiveCarbsClientIdsAsync()).Should().Equal(edit);
        (await CarbsAsync()).Should().ContainSingle().Which.Id.Should().Be(EditedCarbId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreUpgradeTrioEdit_AndTheRecordItReplaced_ResentInOneBatch_AreStoredAsOneAfterTheOther(bool editFirst)
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        await UploadAsync(TrioCarb(EditedCarbId, 30));
        (await TrioDeleteAsync(CarbId)).Should().Be(1);
        await MoveEveryCarbsRowToThePreUpgradeIdAsync();
        var deleted = TrioCarb(CarbId, 30);
        var edit = TrioCarb(EditedCarbId, 30, absorptionTime: 240);

        var written = await UploadAsync(editFirst ? [edit, deleted] : [deleted, edit]);

        written.SkippedDeleted.Should().Be(1);
        (await CarbLegacyIdsAsync()).Should().Equal(PreUpgradeCarbsId, PreUpgradeCarbsId);
        var live = (await _service.GetTreatmentsAsync(count: 10)).Should().ContainSingle().Subject;
        ClientIdOf(live).Should().Be(EditedCarbId);
        live.Should().BeEquivalentTo(new { Carbs = 30d, AbsorptionTime = 240 });
    }

    [Fact]
    public async Task PreUpgradeTrioEdit_WithNoRecordOfTheResendBesideIt_KeepsBoth()
    {
        await UploadAsync(TrioCarb(EditedCarbId, 30));
        await MoveEveryCarbsRowToThePreUpgradeIdAsync();

        (await UploadAsync(TrioCarb(CarbId, 30))).SkippedDeleted.Should().Be(0);

        (await CarbsAsync()).Select(c => c.Id).Should().BeEquivalentTo([CarbId, EditedCarbId]);
        (await CarbLegacyIdsAsync()).Should().HaveCount(2).And.Contain(PreUpgradeCarbsId);
    }

    [Fact]
    public async Task PreUpgradeTrioEdit_BesideARecordTheSystemDeleted_KeepsAResendOfThatRecordBesideIt()
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        await UploadAsync(TrioCarb(EditedCarbId, 30));
        await using (var ctx = _db.CreateContext())
        {
            var swept = ctx.CarbIntakes.AsEnumerable().Single(c => c.AdditionalPropertiesJson!.Contains(CarbId, StringComparison.Ordinal));
            swept.DeletedAt = DateTime.UtcNow;
            ctx.Entry(swept).Property(NocturneDbContext.DeletedByUserProperty).CurrentValue = false;
            await ctx.SaveChangesAsync();
        }
        await MoveEveryCarbsRowToThePreUpgradeIdAsync();

        (await UploadAsync(TrioCarb(CarbId, 30))).SkippedDeleted.Should().Be(0);

        (await CarbsAsync()).Select(c => c.Id).Should().BeEquivalentTo([CarbId, EditedCarbId]);
        (await CarbLegacyIdsAsync()).Should().HaveCount(3);
    }

    /// <summary>A care-portal entry of <see cref="TrioCarb"/>'s content, which carries no client id.</summary>
    private static string WithoutClientId(string json) =>
        json.Replace($"\"id\":\"{CarbId}\",", string.Empty, StringComparison.Ordinal);

    [Fact]
    public async Task ARecordStoredUnderItsHashedId_IsUpdatedByItsResent_NotTheSameContentStoredWithoutAClientId()
    {
        await UploadAsync(TrioCarb(CarbId, 30));
        await UploadAsync(WithoutClientId(TrioCarb(CarbId, 30)));

        await UploadAsync(TrioCarb(CarbId, 30));

        (await CarbLegacyIdsAsync()).Should().HaveCount(2).And.Contain(PreUpgradeCarbsId);
        (await CarbsAsync()).Select(c => c.Id).Should().BeEquivalentTo([CarbId, null]);
    }

    [Fact]
    public async Task TwoClientRecordsInOneBatch_OverARecordWithNoClientId_AreStoredAsTheyAreOneAfterTheOther()
    {
        await UploadAsync(WithoutClientId(TrioCarb(CarbId, 30)));

        await UploadAsync(TrioCarb(CarbId, 30), TrioCarb(EditedCarbId, 30));

        (await CarbLegacyIdsAsync()).Should().HaveCount(2).And.Contain(PreUpgradeCarbsId);
        (await CarbsAsync()).Select(c => c.Id).Should().BeEquivalentTo([CarbId, EditedCarbId]);
    }

    [Fact]
    public async Task PreUpgradeRecord_IsTheIdAConnectorResolvesAndRepublishesUnder()
    {
        await StoreAsBeforeClientIdsWereHashedAsync(TrioCarb(CarbId, 30));
        var resolved = JsonSerializer.Deserialize<Treatment>(TrioCarb(CarbId, 30))!;
        var republished = JsonSerializer.Deserialize<Treatment>(TrioCarb(CarbId, 30))!;

        await _service.ResolveStoredIdentitiesAsync([resolved]);
        await _service.SelectForRepublishAsync("connector", [republished]);

        (resolved.Id, republished.Id).Should().Be((PreUpgradeCarbsId, PreUpgradeCarbsId));
    }

    [Fact]
    public async Task NullClientId_IsNotStored()
    {
        await UploadAsync("""{"id":null,"enteredBy":"Trio","eventType":"Carb Correction","carbs":30,"created_at":"2026-01-01T12:00:00.000Z"}""");

        await using var ctx = _db.CreateContext();
        ctx.CarbIntakes.Single().AdditionalPropertiesJson.Should().Be("""{"enteredBy":"Trio"}""");
    }
}
