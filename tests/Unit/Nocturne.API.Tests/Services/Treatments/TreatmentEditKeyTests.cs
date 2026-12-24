using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A v1 edit that fails, or a v1 create re-sending a row that stores nothing, leaves the row it named
/// as it was: a row a V4 client wrote keeps no legacy id, which is how reads know to serve the app it
/// named itself by as <c>enteredBy</c>.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentEditKeyTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime At = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string PreBolusMeal =
        """{"eventType":"Meal Bolus","created_at":"2026-08-01T12:00:00Z","carbs":30,"insulin":2,"preBolus":15}""";

    private static Treatment PreBolusMealTreatment() =>
        JsonSerializer.Deserialize<Treatment>(PreBolusMeal)
        ?? throw new InvalidOperationException("PreBolusMeal did not deserialize.");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TempBasalRepository _tempBasals;
    private readonly BolusRepository _boluses;
    private readonly CarbIntakeRepository _carbIntakes;
    private readonly NoteRepository _notes;
    private readonly Mock<ITreatmentDecomposer> _decomposer = new() { DefaultValue = DefaultValue.Mock };
    private readonly Mock<IRejectedUploadRecorder> _rejected = new();
    private readonly TreatmentService _service;

    public TreatmentEditKeyTests()
    {
        _decomposer
            .Setup(d => d.EditBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<TreatmentDecomposition?>(),
                It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyList<Treatment> treatments, WriteOrigin origin, TreatmentDecomposition? into, CancellationToken ct) =>
                _decomposer.Object.DecomposeBatchAsync(treatments, origin, ct, into));
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .Returns((IReadOnlyList<Treatment> _, WriteOrigin _, CancellationToken _, TreatmentDecomposition? into) =>
                Task.FromResult(into ?? new TreatmentDecomposition()));
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();

        IAuditContext caller = new AuditContext
        {
            SubjectId = Guid.Parse("00000000-0000-0000-0000-0000000000aa"),
            SubjectName = "uploader",
            AuthType = "ApiSecret",
            Endpoint = "PATCH /api/v1/treatments",
        };

        var dedup = new Mock<IDuplicateLinker>().Object;
        var factory = new TestNocturneDbContextFactory(_context);
        _boluses = new BolusRepository(factory, dedup, caller, NullLogger<BolusRepository>.Instance);
        _carbIntakes = new CarbIntakeRepository(factory, dedup, caller, NullLogger<CarbIntakeRepository>.Instance);
        var bgCheckRepo = new BGCheckRepository(factory, dedup, caller, NullLogger<BGCheckRepository>.Instance);
        _notes = new NoteRepository(factory, dedup, caller, NullLogger<NoteRepository>.Instance);
        var deviceEventRepo = new DeviceEventRepository(factory, dedup, caller, NullLogger<DeviceEventRepository>.Instance);
        var bolusCalcRepo = new BolusCalculationRepository(factory, dedup, caller, NullLogger<BolusCalculationRepository>.Instance);
        _tempBasals = new TempBasalRepository(factory, dedup, caller, NullLogger<TempBasalRepository>.Instance);

        var foods = new Mock<ITreatmentFoodService>();
        foods
            .Setup(s => s.GetByCarbIntakeIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var projection = new V4ToLegacyProjectionService(
            TestLegacyRepositories.Of(
                boluses: _boluses,
                carbIntakes: _carbIntakes,
                bgChecks: bgCheckRepo,
                notes: _notes,
                deviceEvents: deviceEventRepo,
                tempBasals: _tempBasals,
                bolusCalculations: bolusCalcRepo,
                profileActivations: ProfileActivationTestDeps.Repository(_context)),
            foods.Object,
            _context.AsFactory(),
            NullLogger<V4ToLegacyProjectionService>.Instance);

        var store = new TreatmentReadService(
            projection,
            _decomposer.Object,
            TestLegacyRepositories.Of(
                tempBasals: _tempBasals,
                boluses: _boluses,
                carbIntakes: _carbIntakes,
                bgChecks: bgCheckRepo,
                notes: _notes,
                deviceEvents: deviceEventRepo,
                bolusCalculations: bolusCalcRepo,
                profileActivations: ProfileActivationTestDeps.Repository(_context)),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            NullLogger<TreatmentReadService>.Instance);

        _service = new TreatmentService(
            store, _decomposer.Object, Mock.Of<ITreatmentCache>(), Mock.Of<IDataEventSink<Treatment>>(),
            NullLogger<TreatmentService>.Instance,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance), _rejected.Object);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static V4Models.TempBasal StoredByAV4Client(string? legacyId = null) => new()
    {
        Id = Guid.CreateVersion7(),
        StartTimestamp = At,
        EndTimestamp = At.AddMinutes(30),
        Rate = 1.2,
        Origin = V4Models.TempBasalOrigin.Manual,
        OriginEvidence = V4Models.TempBasalOriginEvidence.Reported,
        App = "Trio",
        LegacyId = legacyId,
    };

    private async Task<V4Models.TempBasal> SeedTempBasalAsync(string? legacyId = null) =>
        await _tempBasals.CreateAsync(StoredByAV4Client(legacyId), WriteOrigin.Live);

    private async Task<string?> StoredLegacyIdAsync(Guid id)
    {
        await using var ctx = _db.CreateContext();
        var entity = await ctx.TempBasals.AsNoTracking().SingleAsync(t => t.Id == id);
        return TempBasalMapper.ToDomainModel(entity).LegacyId;
    }

    private async Task<string?> ServedEnteredByAsync() =>
        (await _service.GetTreatmentsAsync(count: 100)).Should().ContainSingle().Subject.EnteredBy;

    private void DecomposeFails() =>
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .ThrowsAsync(new InvalidOperationException("the decompose failed"));

    private void DecomposeRefuses(Exception refusal) =>
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .Returns((IReadOnlyList<Treatment> _, WriteOrigin _, CancellationToken _, TreatmentDecomposition? decomposition) =>
            {
                decomposition ??= new TreatmentDecomposition();
                decomposition.Reject(0, refusal);
                return Task.FromResult(decomposition);
            });

    private static DbUpdateException TooLong() =>
        new("refused", new PostgresException("value too long for type character varying(255)", "ERROR", "ERROR", "22001"));

    private static Treatment ATempBasalPut() =>
        new() { EventType = "Temp Basal", Mills = new DateTimeOffset(At).ToUnixTimeMilliseconds(), Duration = 30, Absolute = 2 };

    private IReadOnlyList<BulkWriteRejection<Treatment>> Recorded() =>
        _rejected.Invocations
            .Where(i => i.Method.Name == nameof(IRejectedUploadRecorder.RecordTreatmentsAsync))
            .SelectMany(i => i.Arguments[0] as IReadOnlyList<BulkWriteRejection<Treatment>> ?? [])
            .ToList();

    [Fact]
    public async Task A_patch_the_store_refuses_is_recorded_as_the_merged_treatment_and_refused_to_the_caller()
    {
        var row = await SeedTempBasalAsync();
        DecomposeRefuses(TooLong());

        var act = () => _service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(row.Id), JsonSerializer.Deserialize<JsonElement>("""{"notes":"edited"}"""));

        var refused = (await act.Should().ThrowAsync<TreatmentRefusedException>()).Which;
        refused.Message.Should().StartWith("A text value is longer than Nocturne can store");
        var recorded = Recorded().Should().ContainSingle().Subject;
        recorded.Record.Notes.Should().Be("edited");
        recorded.Record.Id.Should().Be(MongoObjectId.FromGuid(row.Id));
        recorded.Reason.Should().Be(refused.Message);
    }

    [Fact]
    public async Task A_patch_the_mapper_refuses_is_recorded_and_refused_to_the_caller()
    {
        var row = await SeedTempBasalAsync();
        DecomposeRefuses(new TreatmentMappingException(new FormatException("bad value")));

        var act = () => _service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(row.Id), JsonSerializer.Deserialize<JsonElement>("""{"notes":"edited"}"""));

        await act.Should().ThrowAsync<TreatmentRefusedException>();
        Recorded().Should().ContainSingle().Which.Record.Notes.Should().Be("edited");
    }

    [Fact]
    public async Task A_patch_the_store_refuses_leaves_the_row_unkeyed()
    {
        var row = await SeedTempBasalAsync();
        DecomposeRefuses(TooLong());

        var act = () => _service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(row.Id), JsonSerializer.Deserialize<JsonElement>("""{"notes":"edited"}"""));

        await act.Should().ThrowAsync<TreatmentRefusedException>();
        (await StoredLegacyIdAsync(row.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_put_the_store_refuses_is_recorded_as_sent_and_leaves_the_row_unkeyed()
    {
        var row = await SeedTempBasalAsync();
        DecomposeRefuses(TooLong());
        var sent = ATempBasalPut();
        sent.Notes = "sent";

        var act = () => _service.UpdateTreatmentAsync(MongoObjectId.FromGuid(row.Id), sent);

        await act.Should().ThrowAsync<TreatmentRefusedException>();
        Recorded().Should().ContainSingle().Which.Record.Notes.Should().Be("sent");
        (await StoredLegacyIdAsync(row.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_patch_that_fails_for_another_reason_is_not_recorded()
    {
        var row = await SeedTempBasalAsync();
        DecomposeRefuses(new DbUpdateException("store down"));

        var act = () => _service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(row.Id), JsonSerializer.Deserialize<JsonElement>("""{"notes":"edited"}"""));

        await act.Should().ThrowAsync<DbUpdateException>();
        Recorded().Should().BeEmpty();
    }

    [Fact]
    public async Task A_patch_whose_decompose_fails_leaves_a_V4_clients_row_unkeyed_and_served_as_before()
    {
        var row = await SeedTempBasalAsync();
        var servedBefore = await ServedEnteredByAsync();
        servedBefore.Should().Be("Trio");
        DecomposeFails();

        var act = () => _service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(row.Id), JsonSerializer.Deserialize<JsonElement>("""{"notes":"edited"}"""));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("the decompose failed");
        (await StoredLegacyIdAsync(row.Id)).Should().BeNull();
        (await ServedEnteredByAsync()).Should().Be(servedBefore);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task A_patch_that_cannot_be_applied_leaves_a_V4_clients_row_unkeyed(string patch)
    {
        var row = await SeedTempBasalAsync();

        var act = () => _service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(row.Id), JsonSerializer.Deserialize<JsonElement>(patch));

        await act.Should().ThrowAsync<JsonException>();
        (await StoredLegacyIdAsync(row.Id)).Should().BeNull();
        _decomposer.Verify(d => d.DecomposeBatchAsync(
            It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
            It.IsAny<TreatmentDecomposition>()), Times.Never);
    }

    [Fact]
    public async Task A_put_whose_decompose_fails_leaves_a_V4_clients_row_unkeyed_and_served_as_before()
    {
        var row = await SeedTempBasalAsync();
        DecomposeFails();

        var act = () => _service.UpdateTreatmentAsync(
            MongoObjectId.FromGuid(row.Id),
            ATempBasalPut());

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await StoredLegacyIdAsync(row.Id)).Should().BeNull();
        (await ServedEnteredByAsync()).Should().Be("Trio");
    }

    [Fact]
    public async Task A_put_that_deletes_the_row_and_fails_leaves_it_unkeyed()
    {
        var row = await SeedTempBasalAsync();
        _decomposer
            .Setup(d => d.InvalidateAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the delete failed"));

        var act = () => _service.UpdateTreatmentAsync(
            MongoObjectId.FromGuid(row.Id), new Treatment { EventType = "Temp Basal", IsValid = false });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("the delete failed");
        (await StoredLegacyIdAsync(row.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_pre_bolus_split_put_whose_write_fails_leaves_a_V4_clients_row_unkeyed()
    {
        var bolus = await _boluses.CreateAsync(
            new V4Models.Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2 }, WriteOrigin.Live);
        DecomposeFails();

        var act = () => _service.UpdateV1TreatmentAsync(
            MongoObjectId.FromGuid(bolus.Id), JsonSerializer.Deserialize<Treatment>(PreBolusMeal)!);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("the decompose failed");
        await using var ctx = _db.CreateContext();
        var stored = await ctx.Boluses.AsNoTracking().SingleAsync();
        BolusMapper.ToDomainModel(stored).LegacyId.Should().BeNull();
    }

    [Theory]
    [InlineData("patch")]
    [InlineData("put")]
    public async Task A_failed_edit_leaves_the_legacy_id_a_row_already_held(string edit)
    {
        var row = await SeedTempBasalAsync(legacyId: "loop-1");
        DecomposeFails();

        Func<Task> act = edit == "patch"
            ? () => _service.PatchTreatmentAsync("loop-1", JsonSerializer.Deserialize<JsonElement>("""{"notes":"edited"}"""))
            : () => _service.UpdateTreatmentAsync(
                "loop-1", ATempBasalPut());

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await StoredLegacyIdAsync(row.Id)).Should().Be("loop-1");
    }

    /// <summary>How many writes reached the decomposer as an edit, and how many as an upload.</summary>
    private (int Edits, int Uploads) WritesByMode()
    {
        int Calls(string method) => _decomposer.Invocations.Count(i => i.Method.Name == method);
        var edits = Calls(nameof(ITreatmentDecomposer.EditBatchAsync));
        // An edit is answered through the upload setup too, so its call is counted there once more.
        return (edits, Calls(nameof(ITreatmentDecomposer.DecomposeBatchAsync)) - edits);
    }

    private void DecomposeBeginsEachTreatment() =>
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .Returns((IReadOnlyList<Treatment> treatments, WriteOrigin _, CancellationToken _, TreatmentDecomposition? decomposition) =>
            {
                decomposition ??= new TreatmentDecomposition();
                decomposition.Begin([.. treatments.Select(_ => Guid.CreateVersion7())]);
                return Task.FromResult(decomposition);
            });

    private async Task<string> SeedBolusAsync() =>
        MongoObjectId.FromGuid((await _boluses.CreateAsync(
            new V4Models.Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2 }, WriteOrigin.Live)).Id);

    [Fact]
    public async Task A_v1_put_of_a_treatment_is_written_as_an_edit()
    {
        await SeedTempBasalAsync(legacyId: "loop-1");

        await _service.UpdateV1TreatmentAsync("loop-1", ATempBasalPut());

        WritesByMode().Should().Be((1, 0));
    }

    [Fact]
    public async Task A_v1_put_of_a_pre_bolus_meal_is_written_as_an_edit()
    {
        var id = await SeedBolusAsync();
        DecomposeBeginsEachTreatment();

        await _service.UpdateV1TreatmentAsync(id, PreBolusMealTreatment());

        WritesByMode().Should().Be((1, 0));
    }

    [Fact]
    public async Task A_v1_post_replacing_the_same_event_is_written_as_an_upload()
    {
        await SeedTempBasalAsync(legacyId: "loop-1");

        await _service.ReplaceV1TreatmentAsync("loop-1", ATempBasalPut());

        WritesByMode().Should().Be((0, 1));
    }

    [Fact]
    public async Task A_v1_post_replacing_a_pre_bolus_meal_writes_it_as_an_upload()
    {
        var id = await SeedBolusAsync();
        DecomposeBeginsEachTreatment();

        await _service.ReplaceV1TreatmentAsync(id, PreBolusMealTreatment());

        WritesByMode().Should().Be((0, 1));
    }

    [Theory]
    [InlineData(true, 0, 1)]
    [InlineData(false, 1, 0)]
    public async Task A_v1_create_is_written_as_an_upload_for_a_post_and_as_an_edit_for_a_put(
        bool upload, int edits, int uploads)
    {
        DecomposeBeginsEachTreatment();

        await _service.CreateV1TreatmentsAsync([PreBolusMealTreatment()], upload: upload);

        WritesByMode().Should().Be((edits, uploads));
    }

    [Fact]
    public async Task An_update_by_id_the_v3_put_and_the_socket_send_is_written_as_an_edit()
    {
        await SeedTempBasalAsync(legacyId: "loop-1");

        await _service.UpdateTreatmentAsync("loop-1", ATempBasalPut());

        WritesByMode().Should().Be((1, 0));
    }

    [Fact]
    public async Task A_patch_by_id_is_written_as_an_edit()
    {
        await SeedTempBasalAsync(legacyId: "loop-1");

        await _service.PatchTreatmentAsync("loop-1", JsonSerializer.Deserialize<JsonElement>("""{"data_source":"loop"}"""));

        WritesByMode().Should().Be((1, 0));
    }

    [Fact]
    public async Task A_patch_that_succeeds_keeps_the_key_it_gave_the_row()
    {
        var row = await SeedTempBasalAsync();
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .ReturnsAsync(new TreatmentDecomposition());

        await _service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(row.Id), JsonSerializer.Deserialize<JsonElement>("""{"notes":"edited"}"""));

        (await StoredLegacyIdAsync(row.Id)).Should().Be(MongoObjectId.FromGuid(row.Id));
    }

    [Fact]
    public async Task A_pre_bolus_split_put_whose_decompose_refuses_the_treatment_leaves_the_row_unkeyed()
    {
        var bolus = await _boluses.CreateAsync(
            new V4Models.Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2 }, WriteOrigin.Live);
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .Returns((IReadOnlyList<Treatment> _, WriteOrigin _, CancellationToken _, TreatmentDecomposition? decomposition) =>
            {
                decomposition!.Reject(0, new TreatmentMappingException(new FormatException("refused")));
                return Task.FromResult(decomposition);
            });

        await _service.UpdateV1TreatmentAsync(
            MongoObjectId.FromGuid(bolus.Id), JsonSerializer.Deserialize<Treatment>(PreBolusMeal)!);

        await using var ctx = _db.CreateContext();
        BolusMapper.ToDomainModel(await ctx.Boluses.AsNoTracking().SingleAsync()).LegacyId.Should().BeNull();
    }

    [Fact]
    public async Task A_failed_edit_of_a_V4_clients_meal_takes_the_key_back_from_both_halves()
    {
        var correlationId = Guid.CreateVersion7();
        var bolus = await _boluses.CreateAsync(
            new V4Models.Bolus { Id = Guid.CreateVersion7(), Timestamp = At, Insulin = 2, CorrelationId = correlationId },
            WriteOrigin.Live);
        var carbs = await _carbIntakes.CreateAsync(
            new V4Models.CarbIntake { Id = Guid.CreateVersion7(), Timestamp = At, Carbs = 30, CorrelationId = correlationId },
            WriteOrigin.Live);
        DecomposeFails();

        var act = () => _service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(bolus.Id), JsonSerializer.Deserialize<JsonElement>("""{"notes":"edited"}"""));

        await act.Should().ThrowAsync<InvalidOperationException>();
        await using var ctx = _db.CreateContext();
        BolusMapper.ToDomainModel(await ctx.Boluses.AsNoTracking().SingleAsync(b => b.Id == bolus.Id)).LegacyId.Should().BeNull();
        CarbIntakeMapper.ToDomainModel(await ctx.CarbIntakes.AsNoTracking().SingleAsync(c => c.Id == carbs.Id)).LegacyId.Should().BeNull();
    }

    [Fact]
    public async Task A_failed_edit_that_stored_a_note_under_the_key_keeps_the_key_so_no_note_is_served_alone()
    {
        var row = await SeedTempBasalAsync();
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .Returns(async (IReadOnlyList<Treatment> treatments, WriteOrigin _, CancellationToken _, TreatmentDecomposition? _) =>
            {
                await _notes.CreateAsync(
                    new V4Models.Note { Id = Guid.CreateVersion7(), Timestamp = At, Text = "edited", LegacyId = treatments[0].Id },
                    WriteOrigin.Live);
                throw new InvalidOperationException("the temp basal write failed");
            });

        var act = () => _service.PatchTreatmentAsync(
            MongoObjectId.FromGuid(row.Id), JsonSerializer.Deserialize<JsonElement>("""{"notes":"edited"}"""));

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await StoredLegacyIdAsync(row.Id)).Should().Be(MongoObjectId.FromGuid(row.Id));
        (await _service.GetTreatmentsAsync(count: 100)).Should().ContainSingle()
            .Which.EventType.Should().Be("Temp Basal");
    }

    private async Task<V4Models.TempBasal> SeedTempBasalAtAsync(DateTime start)
    {
        var row = StoredByAV4Client();
        row.StartTimestamp = start;
        row.EndTimestamp = start.AddMinutes(30);
        return await _tempBasals.CreateAsync(row, WriteOrigin.Live);
    }

    private static Treatment AResend(V4Models.TempBasal row)
    {
        var resent = ATempBasalPut();
        resent.Id = MongoObjectId.FromGuid(row.Id);
        resent.Mills = new DateTimeOffset(row.StartTimestamp).ToUnixTimeMilliseconds();
        return resent;
    }

    /// <summary>
    /// The decomposer updates the row each treatment <paramref name="stores"/> names re-sent, finds the
    /// row each one <paramref name="unchanged"/> names already holding it, deletes the row each one
    /// <paramref name="invalidates"/> names, and refuses each one <paramref name="refuses"/> names, then
    /// throws <paramref name="failure"/> when given.
    /// </summary>
    private void Decomposes(
        IReadOnlyDictionary<int, V4Models.TempBasal> stores, IReadOnlyCollection<int> refuses, Exception? failure = null,
        IReadOnlyDictionary<int, V4Models.TempBasal>? unchanged = null, IReadOnlyCollection<int>? invalidates = null) =>
        _decomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(),
                It.IsAny<TreatmentDecomposition>()))
            .Returns((IReadOnlyList<Treatment> treatments, WriteOrigin _, CancellationToken _, TreatmentDecomposition? decomposition) =>
            {
                decomposition!.Begin([.. treatments.Select(_ => Guid.CreateVersion7())]);
                foreach (var (index, row) in stores)
                {
                    row.CorrelationId = decomposition.Groups[index];
                    decomposition.UpdatedRecords.Add(row);
                }
                foreach (var (index, row) in unchanged ?? new Dictionary<int, V4Models.TempBasal>())
                {
                    row.CorrelationId = decomposition.Groups[index];
                    decomposition.UnchangedRecords.Add(row);
                }
                foreach (var index in invalidates ?? [])
                {
                    decomposition.WritesNothing(index);
                    decomposition.Invalidate(index);
                }
                foreach (var index in refuses)
                    decomposition.Reject(index, TooLong());
                return failure is null ? Task.FromResult(decomposition) : Task.FromException<TreatmentDecomposition>(failure);
            });

    [Fact]
    public async Task A_create_resending_a_V4_clients_row_the_store_refuses_leaves_it_unkeyed()
    {
        var row = await SeedTempBasalAsync();
        DecomposeRefuses(TooLong());

        var written = await _service.CreateV1TreatmentsAsync([AResend(row)]);

        written.Rejected.Should().ContainSingle();
        (await StoredLegacyIdAsync(row.Id)).Should().BeNull();
        (await ServedEnteredByAsync()).Should().Be("Trio");
    }

    [Fact]
    public async Task A_create_resending_a_V4_clients_row_refused_in_part_leaves_it_unkeyed()
    {
        var row = await SeedTempBasalAsync();
        Decomposes(new Dictionary<int, V4Models.TempBasal> { [0] = row }, refuses: [0]);

        var written = await _service.CreateV1TreatmentsAsync([AResend(row)]);

        written.Rejected.Should().ContainSingle();
        (await StoredLegacyIdAsync(row.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_create_resending_a_V4_clients_row_whose_batch_fails_leaves_it_unkeyed()
    {
        var row = await SeedTempBasalAsync();
        DecomposeFails();

        var act = () => _service.CreateV1TreatmentsAsync([AResend(row)]);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("the decompose failed");
        (await StoredLegacyIdAsync(row.Id)).Should().BeNull();
        (await ServedEnteredByAsync()).Should().Be("Trio");
    }

    [Fact]
    public async Task A_create_resending_a_V4_clients_row_that_stores_keeps_the_key_it_gave_the_row()
    {
        var row = await SeedTempBasalAsync();
        Decomposes(new Dictionary<int, V4Models.TempBasal> { [0] = row }, refuses: []);

        var written = await _service.CreateV1TreatmentsAsync([AResend(row)]);

        written.Rejected.Should().BeEmpty();
        (await StoredLegacyIdAsync(row.Id)).Should().Be(MongoObjectId.FromGuid(row.Id));
    }

    [Fact]
    public async Task A_create_resending_a_V4_clients_row_it_finds_unchanged_keeps_the_key_it_gave_the_row()
    {
        var row = await SeedTempBasalAsync();
        Decomposes(stores: new Dictionary<int, V4Models.TempBasal>(), refuses: [],
            unchanged: new Dictionary<int, V4Models.TempBasal> { [0] = row });

        var written = await _service.CreateV1TreatmentsAsync([AResend(row)]);

        written.Rejected.Should().BeEmpty();
        (await StoredLegacyIdAsync(row.Id)).Should().Be(MongoObjectId.FromGuid(row.Id));
    }

    [Fact]
    public async Task A_create_deleting_a_V4_clients_row_by_an_invalid_resend_keeps_the_key_it_gave_the_row()
    {
        var row = await SeedTempBasalAsync();
        Decomposes(stores: new Dictionary<int, V4Models.TempBasal>(), refuses: [], invalidates: [0]);
        var resent = AResend(row);
        resent.IsValid = false;

        var written = await _service.CreateV1TreatmentsAsync([resent]);

        written.Rejected.Should().BeEmpty();
        (await StoredLegacyIdAsync(row.Id)).Should().Be(MongoObjectId.FromGuid(row.Id));
    }

    [Fact]
    public async Task A_create_keeps_the_key_of_a_resent_row_that_stored_and_takes_back_the_key_of_one_refused()
    {
        var stored = await SeedTempBasalAsync();
        var refused = await SeedTempBasalAtAsync(At.AddHours(1));
        Decomposes(new Dictionary<int, V4Models.TempBasal> { [0] = stored }, refuses: [1]);

        var written = await _service.CreateV1TreatmentsAsync([AResend(stored), AResend(refused)]);

        written.Rejected.Should().ContainSingle().Which.Index.Should().Be(1);
        (await StoredLegacyIdAsync(stored.Id)).Should().Be(MongoObjectId.FromGuid(stored.Id));
        (await StoredLegacyIdAsync(refused.Id)).Should().BeNull();
    }

    [Fact]
    public async Task A_create_stopped_by_a_failure_keeps_the_key_of_a_resent_row_that_stored_and_takes_back_the_rest()
    {
        var stored = await SeedTempBasalAsync();
        var unwritten = await SeedTempBasalAtAsync(At.AddHours(1));
        Decomposes(
            new Dictionary<int, V4Models.TempBasal> { [0] = stored }, refuses: [],
            failure: new InvalidOperationException("the second write failed"));

        var act = () => _service.CreateV1TreatmentsAsync([AResend(stored), AResend(unwritten)]);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("the second write failed");
        (await StoredLegacyIdAsync(stored.Id)).Should().Be(MongoObjectId.FromGuid(stored.Id));
        (await StoredLegacyIdAsync(unwritten.Id)).Should().BeNull();
    }
}
