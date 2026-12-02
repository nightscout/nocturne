using Nocturne.API.Tests.TestDoubles;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

[Parity("api.treatments.test.js")]
public class TreatmentServiceTests
{
    private readonly Mock<ITreatmentStore> _mockStore;
    private readonly Mock<IPerTreatmentDecomposer> _mockDecomposer;
    private readonly Mock<ITreatmentCache> _mockCache;
    private readonly Mock<IDataEventSink<Treatment>> _mockEvents;
    private readonly Mock<IPatientInsulinRepository> _mockInsulinRepo;
    private readonly Mock<ILogger<TreatmentService>> _mockLogger;
    private readonly TreatmentService _treatmentService;

    public TreatmentServiceTests()
    {
        _mockStore = new Mock<ITreatmentStore>();
        _mockDecomposer = new Mock<IPerTreatmentDecomposer>().AnswersBatchPerTreatment();
        _mockCache = new Mock<ITreatmentCache>();
        _mockEvents = new Mock<IDataEventSink<Treatment>>();
        _mockInsulinRepo = new Mock<IPatientInsulinRepository>();
        _mockLogger = new Mock<ILogger<TreatmentService>>();
        _treatmentService = new TreatmentService(
            _mockStore.Object, _mockDecomposer.Object, _mockCache.Object, _mockEvents.Object,
            _mockInsulinRepo.Object, _mockLogger.Object);
        _mockStore.Setup(x => x.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .Returns<IReadOnlyList<StoredTreatment>, CancellationToken>((stored, _) =>
                Task.FromResult<IReadOnlyList<Treatment?>>([.. stored.Select(_ => (Treatment?)null)]));
    }

    [Fact]
    public async Task GetTreatmentsAsync_ShouldQueryStoreViaCache()
    {
        var expected = new List<Treatment> { new Treatment { Id = "1", EventType = "Meal Bolus" } };
        _mockCache.Setup(x => x.GetOrComputeAsync(It.IsAny<TreatmentQuery>(), It.IsAny<Func<Task<IReadOnlyList<Treatment>>>>(), It.IsAny<CancellationToken>()))
            .Returns<TreatmentQuery, Func<Task<IReadOnlyList<Treatment>>>, CancellationToken>(async (q, c, ct) => await c());
        _mockStore.Setup(x => x.QueryAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(expected.AsReadOnly());
        var result = await _treatmentService.GetTreatmentsAsync(count: 10, skip: 0, cancellationToken: CancellationToken.None);
        result.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, 100)]
    [InlineData("{\"eventType\":\"Meal Bolus\"}", 1000)]
    [InlineData("find[eventType]=Meal%20Bolus", 1000)]
    public async Task GetTreatmentsAsync_WithoutCount_DefaultsToOneHundredOrOneThousandWithAFind(
        string? find, int expectedCount)
    {
        TreatmentQuery? observed = null;
        _mockCache.Setup(x => x.GetOrComputeAsync(It.IsAny<TreatmentQuery>(), It.IsAny<Func<Task<IReadOnlyList<Treatment>>>>(), It.IsAny<CancellationToken>()))
            .Returns<TreatmentQuery, Func<Task<IReadOnlyList<Treatment>>>, CancellationToken>(async (q, c, ct) =>
            {
                observed = q;
                return await c();
            });
        _mockStore.Setup(x => x.QueryAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Treatment>().AsReadOnly());

        await _treatmentService.GetTreatmentsAsync(find: find);

        observed.Should().NotBeNull();
        observed!.Count.Should().Be(expectedCount);
    }

    [Fact]
    public async Task GetTreatmentsAsync_WithExplicitCount_KeepsIt()
    {
        TreatmentQuery? observed = null;
        _mockCache.Setup(x => x.GetOrComputeAsync(It.IsAny<TreatmentQuery>(), It.IsAny<Func<Task<IReadOnlyList<Treatment>>>>(), It.IsAny<CancellationToken>()))
            .Returns<TreatmentQuery, Func<Task<IReadOnlyList<Treatment>>>, CancellationToken>(async (q, c, ct) =>
            {
                observed = q;
                return await c();
            });
        _mockStore.Setup(x => x.QueryAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Treatment>().AsReadOnly());

        await _treatmentService.GetTreatmentsAsync(find: "{\"eventType\":\"Meal Bolus\"}", count: 7);

        observed!.Count.Should().Be(7);
    }

    [Fact]
    public async Task GetTreatmentsByRangeAsync_DelegatesToStoreWithBounds()
    {
        var expected = new List<Treatment>
        {
            new() { Id = "1", Mills = 1_700_000_500_000L, EventType = "Meal Bolus" },
            new() { Id = "2", Mills = 1_700_000_100_000L, EventType = "Carb Correction" },
        };
        _mockStore.Setup(x => x.GetByRangeAsync(1_700_000_000_000L, 1_700_000_999_000L, It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected.AsReadOnly());

        var result = await _treatmentService.GetTreatmentsByRangeAsync(
            1_700_000_000_000L, 1_700_000_999_000L, CancellationToken.None);

        result.Should().HaveCount(2);
        _mockStore.Verify(x => x.GetByRangeAsync(1_700_000_000_000L, 1_700_000_999_000L, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetTreatmentsByRangeAsync_EmptyRange_ReturnsEmpty()
    {
        _mockStore.Setup(x => x.GetByRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Treatment>());

        var result = await _treatmentService.GetTreatmentsByRangeAsync(0L, 0L, CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateTreatmentsAsync_AnnouncesEachStoredTreatmentAsReadsServeIt()
    {
        var created = new Treatment { Id = "1", Notes = "as written" };
        var served = new Treatment { Id = "1", Notes = "as served" };
        StoresAll(created);
        ReadsBack(served);

        var result = await _treatmentService.CreateTreatmentsAsync([new Treatment()]);

        result.Should().ContainSingle().Which.Should().BeSameAs(created);
        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == served), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenAStoredTreatmentDoesNotReadBack_AnnouncesItAsWritten()
    {
        var created = new Treatment { Id = "1" };
        StoresAll(created);

        await _treatmentService.CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == created), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_TwoTreatmentsServedAsOne_AreAnnouncedOnce()
    {
        var meal = new Treatment { Id = "meal" };
        StoresAll(new Treatment { Id = "bolus" }, new Treatment { Id = "carbs" });
        ReadsBack(meal, meal);

        await _treatmentService.CreateTreatmentsAsync([new Treatment(), new Treatment()]);

        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == meal), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A create that updated a record already stored (a client's resend, the v1 PUT create fallback,
    /// a connector republish) is announced as the update it is: write-back then looks for the copy
    /// upstream holds before writing, as for any edit, where the create's POST would store a second
    /// copy beside one held under another form.
    /// </summary>
    [Fact]
    public async Task CreateTreatmentsAsync_AnnouncesATreatmentThatUpdatedAStoredRecordAsAnUpdate()
    {
        var inserted = new Treatment { Id = "new" };
        var reuploaded = new Treatment { Id = "resent" };
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?>((_, _, _, landed) =>
            {
                landed!.Add(new StoredTreatment.Unnamed(inserted));
                landed.Add(new StoredTreatment.Unnamed(reuploaded) { Updated = true });
            })
            .ReturnsAsync(new BulkWrite<Treatment>([inserted, reuploaded], 0));

        await _treatmentService.CreateTreatmentsAsync([new Treatment(), new Treatment()]);

        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == inserted), It.IsAny<CancellationToken>()), Times.Once);
        _mockEvents.Verify(x => x.OnUpdatedAsync(reuploaded, It.IsAny<CancellationToken>()), Times.Once);
        _mockEvents.Verify(x => x.OnUpdatedAsync(inserted, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenEveryTreatmentUpdatedAStoredRecord_AnnouncesNoCreate()
    {
        var reuploaded = new Treatment { Id = "resent" };
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?>((_, _, _, landed) =>
                landed!.Add(new StoredTreatment.Unnamed(reuploaded) { Updated = true }))
            .ReturnsAsync(new BulkWrite<Treatment>([reuploaded], 0));

        await _treatmentService.CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockEvents.Verify(x => x.OnUpdatedAsync(reuploaded, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenNothingWasStored_AnnouncesNothing()
    {
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .ReturnsAsync(new BulkWrite<Treatment>([new Treatment { Id = "deleted" }], skippedDeleted: 1));

        await _treatmentService.CreateTreatmentsAsync([new Treatment { Id = "deleted" }]);

        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_AsABackfill_WritesWithThatOriginAndAnnouncesNothing()
    {
        StoresAll(new Treatment { Id = "1" });

        await _treatmentService.CreateTreatmentsAsync([new Treatment()], WriteOrigin.Backfill);

        _mockStore.Verify(x => x.CreateAsync(
            It.IsAny<IReadOnlyList<Treatment>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()), Times.Once);
        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenTheBatchFails_AnnouncesWhatWasStoredAndRethrows()
    {
        var first = new Treatment { Id = "1" };
        BulkWrite<Treatment> stored = [first];
        var failure = new TreatmentBatchFailedException(stored, 1, 2, failedOneStored: false, new InvalidOperationException("store down"));
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?>((_, _, _, landed) => landed!.Add(new StoredTreatment.Unnamed(first)))
            .ThrowsAsync(failure);

        var act = () => _treatmentService.CreateTreatmentsAsync([new Treatment(), new Treatment()]);

        (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which.Should().BeSameAs(failure);
        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == first), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenTheCallerCancelsMidBatch_AnnouncesWhatWasStoredAndThrowsCancellation()
    {
        using var cts = new CancellationTokenSource();
        var first = new Treatment { Id = "1" };
        BulkWrite<Treatment> stored = [first];
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .Returns<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?>(async (_, _, _, landed) =>
            {
                landed!.Add(new StoredTreatment.Unnamed(first));
                await cts.CancelAsync();
                throw new TreatmentBatchFailedException(stored, 1, 2, failedOneStored: false, new OperationCanceledException(cts.Token));
            });

        var act = () => _treatmentService.CreateTreatmentsAsync([new Treatment(), new Treatment()], cancellationToken: cts.Token);

        await act.Should().ThrowExactlyAsync<OperationCanceledException>();
        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == first), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenAStoreTimeoutCancels_FailsTheBatchRatherThanCancelling()
    {
        BulkWrite<Treatment> stored = [new Treatment { Id = "1" }];
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .ThrowsAsync(new TreatmentBatchFailedException(stored, 1, 2, failedOneStored: false, new TaskCanceledException()));

        var act = () => _treatmentService.CreateTreatmentsAsync([new Treatment(), new Treatment()], cancellationToken: CancellationToken.None);

        await act.Should().ThrowAsync<TreatmentBatchFailedException>();
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenTheStoreThrowsAnythingElse_AnnouncesNothingAndPropagates()
    {
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .ThrowsAsync(new NotSupportedException());

        var act = () => _treatmentService.CreateTreatmentsAsync([new Treatment()], cancellationToken: CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>();
        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateTreatmentAsync_ShouldPublishEvent()
    {
        var updated = new Treatment { Id = "id", EventType = "Meal Bolus" };
        _mockStore.Setup(x => x.UpdateAsync("id", It.IsAny<Treatment>(), It.IsAny<CancellationToken>())).ReturnsAsync(updated);
        var result = await _treatmentService.UpdateTreatmentAsync("id", new Treatment(), CancellationToken.None);
        result.Should().NotBeNull();
        _mockEvents.Verify(x => x.OnUpdatedAsync(updated, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateTreatmentAsync_ThatLeavesTheTreatmentDeleted_PublishesItsDelete()
    {
        var deleted = new Treatment { Id = "id", EventType = "Correction Bolus", IsValid = false };
        _mockStore.Setup(x => x.UpdateAsync("id", It.IsAny<Treatment>(), It.IsAny<CancellationToken>())).ReturnsAsync(deleted);

        await _treatmentService.UpdateTreatmentAsync("id", new Treatment { IsValid = false }, CancellationToken.None);

        _mockEvents.Verify(x => x.OnDeletedAsync(deleted, It.IsAny<CancellationToken>()), Times.Once);
        _mockEvents.Verify(x => x.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateTreatmentAsync_WhenNotFound_ShouldNotPublish()
    {
        _mockStore.Setup(x => x.UpdateAsync("x", It.IsAny<Treatment>(), It.IsAny<CancellationToken>())).ReturnsAsync((Treatment?)null);
        var result = await _treatmentService.UpdateTreatmentAsync("x", new Treatment(), CancellationToken.None);
        result.Should().BeNull();
        _mockEvents.Verify(x => x.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateTreatmentAsync_WhenTheStoreFails_Propagates()
    {
        _mockStore.Setup(x => x.UpdateAsync("id", It.IsAny<Treatment>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("store down"));

        var update = () => _treatmentService.UpdateTreatmentAsync("id", new Treatment(), CancellationToken.None);

        await update.Should().ThrowAsync<InvalidOperationException>();
        _mockEvents.Verify(x => x.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteTreatmentAsync_ShouldPublishEvent()
    {
        var existing = new Treatment { Id = "id" };
        _mockStore.Setup(x => x.DeleteAsync("id", true, It.IsAny<CancellationToken>())).ReturnsAsync(new TreatmentDeletion(existing));
        var result = await _treatmentService.DeleteTreatmentAsync("id", CancellationToken.None);
        result.Should().BeTrue();
        _mockEvents.Verify(x => x.OnDeletedAsync(existing, It.IsAny<CancellationToken>()), Times.Once);
        _mockStore.Verify(x => x.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteTreatmentAsync_WhenNotFound_ShouldNotPublish()
    {
        _mockStore.Setup(x => x.DeleteAsync("x", true, It.IsAny<CancellationToken>())).ReturnsAsync((TreatmentDeletion?)null);
        var result = await _treatmentService.DeleteTreatmentAsync("x", CancellationToken.None);
        result.Should().BeFalse();
        _mockEvents.Verify(x => x.OnDeletedAsync(It.IsAny<Treatment?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteTreatmentsAsync_ReturnsTheDecomposersCount()
    {
        _mockDecomposer.Setup(x => x.BulkDeleteAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>())).ReturnsAsync(5);
        var result = await _treatmentService.DeleteTreatmentsAsync("q", CancellationToken.None);
        result.Should().Be(5);
    }

    private void StoreEditsWith(string id, Treatment? stored) =>
        _mockStore
            .Setup(x => x.EditAsync(
                id, It.IsAny<Func<Treatment, CancellationToken, Task<TreatmentEdit>>>(), It.IsAny<CancellationToken>()))
            .Returns<string, Func<Treatment, CancellationToken, Task<TreatmentEdit>>, CancellationToken>(
                async (_, write, ct) => stored is null ? null : (await write(stored, ct)).Served);

    [Fact]
    public async Task PatchTreatmentAsync_WhenExists_AppliesPatchAndDecomposes()
    {
        // EditAsync re-keys the record to its upsert key (a synthetic legacy id here); the
        // served form reads back under the id every read serves.
        var existing = new Treatment { Id = "syn-abc", Mills = 1000, EventType = "Note", Notes = "old" };
        var served = new Treatment { Id = "01a1203c38ea7808a510f88b", Mills = 1000, EventType = "Note", Notes = "updated" };
        StoreEditsWith("t1", existing);
        _mockStore.Setup(x => x.GetByIdAsync("syn-abc", It.IsAny<CancellationToken>())).ReturnsAsync(served);
        Treatment? decomposed = null;
        _mockDecomposer.Setup(x => x.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Treatment, WriteOrigin, CancellationToken>((t, _, _) => decomposed = t)
            .ReturnsAsync(new DecompositionResult());

        var patchJson = JsonSerializer.Deserialize<JsonElement>("{\"notes\":\"updated\"}");
        var result = await _treatmentService.PatchTreatmentAsync("t1", patchJson, CancellationToken.None);

        decomposed.Should().NotBeNull();
        decomposed!.Id.Should().Be("syn-abc", "the decomposer upserts on the stored key");
        decomposed.Notes.Should().Be("updated");
        result.Should().BeSameAs(served, "the response carries the id reads serve, not the upsert key");
        _mockDecomposer.Verify(x => x.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockEvents.Verify(x => x.OnUpdatedAsync(served, It.IsAny<CancellationToken>()), Times.Once);
        _mockStore.Verify(x => x.EditAsync(It.IsAny<string>(), It.IsAny<Func<Treatment, CancellationToken, Task<TreatmentEdit>>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PatchTreatmentAsync_WhenReadBackMisses_ReturnsTheMergedRecord()
    {
        var existing = new Treatment { Id = "syn-abc", Mills = 1000, EventType = "Note", Notes = "old" };
        StoreEditsWith("t1", existing);
        _mockStore.Setup(x => x.GetByIdAsync("syn-abc", It.IsAny<CancellationToken>())).ReturnsAsync((Treatment?)null);
        _mockDecomposer.Setup(x => x.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DecompositionResult());

        var patchJson = JsonSerializer.Deserialize<JsonElement>("{\"notes\":\"updated\"}");
        var result = await _treatmentService.PatchTreatmentAsync("t1", patchJson, CancellationToken.None);

        result.Should().BeSameAs(existing);
        result!.Notes.Should().Be("updated");
        _mockEvents.Verify(x => x.OnUpdatedAsync(existing, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("{\"automatic\":false}", V4Models.TempBasalOrigin.Manual)]
    [InlineData("{\"reason\":\"suspend\"}", V4Models.TempBasalOrigin.Suspended)]
    public async Task PatchTreatmentAsync_TempBasalOriginFollowsPatchedField(
        string patch, V4Models.TempBasalOrigin expected)
    {
        var stored = Nocturne.Infrastructure.Data.Mappers.TempBasalToTreatmentMapper.ToTreatment(new V4Models.TempBasal
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = new DateTime(2026, 9, 20, 12, 0, 0, DateTimeKind.Utc),
            EndTimestamp = new DateTime(2026, 9, 20, 12, 30, 0, DateTimeKind.Utc),
            Rate = 0.4,
            Origin = V4Models.TempBasalOrigin.Algorithm,
            App = "loop://Test Phone",
        });
        StoreEditsWith("tb1", stored);
        Treatment? decomposed = null;
        _mockDecomposer.Setup(x => x.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<Treatment, WriteOrigin, CancellationToken>((t, _, _) => decomposed = t)
            .ReturnsAsync(new DecompositionResult());

        await _treatmentService.PatchTreatmentAsync(
            "tb1", JsonSerializer.Deserialize<JsonElement>(patch), CancellationToken.None);

        decomposed.Should().NotBeNull();
        Nocturne.API.Services.V4.TreatmentDecomposer.MapToTempBasal(decomposed!, correlationId: null)
            .Origin.Should().Be(expected);
    }

    [Fact]
    public async Task PatchTreatmentAsync_WhenNotFound_ReturnsNull()
    {
        StoreEditsWith("x", null);

        var patchJson = JsonSerializer.Deserialize<JsonElement>("{\"notes\":\"updated\"}");
        var result = await _treatmentService.PatchTreatmentAsync("x", patchJson, CancellationToken.None);

        result.Should().BeNull();
        _mockDecomposer.Verify(x => x.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ImportTreatmentsAsync_GivesBolusesTheirInsulinAndWritesABackfillBatch()
    {
        var insulin = new PatientInsulin { Id = Guid.NewGuid(), Name = "Fiasp", Role = InsulinRole.Bolus, IsPrimary = true };
        _mockInsulinRepo.Setup(x => x.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>())).ReturnsAsync(insulin);
        var stored = new TreatmentDecomposition();
        _mockDecomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(stored);
        var bolus = new Treatment { EventType = "Correction Bolus", Insulin = 1 };

        var result = await _treatmentService.ImportTreatmentsAsync([bolus]);

        result.Should().BeSameAs(stored);
        bolus.InsulinContext!.PatientInsulinId.Should().Be(insulin.Id);
        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>The store writes each of <paramref name="created"/> and reports each as stored.</summary>
    private void StoresAll(params Treatment[] created) =>
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?>((_, _, _, landed) =>
            {
                foreach (var treatment in created)
                    landed!.Add(new StoredTreatment.Unnamed(treatment));
            })
            .ReturnsAsync(new BulkWrite<Treatment>(created, 0));

    /// <summary>Reads serve <paramref name="served"/> for the stored treatments, in order.</summary>
    private void ReadsBack(params Treatment[] served) =>
        _mockStore.Setup(x => x.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(served);

    #region Insulin Context Auto-Population

    [Fact]
    public async Task CreateTreatment_BolusTreatment_ShouldPopulateInsulinContext()
    {
        // Arrange
        var insulinId = Guid.NewGuid();
        var bolusInsulin = new PatientInsulin
        {
            Id = insulinId,
            Name = "Fiasp",
            Dia = 3.5,
            Peak = 55,
            Curve = "ultra-rapid",
            Concentration = 100,
            Role = InsulinRole.Bolus,
            IsPrimary = true,
            IsCurrent = true
        };

        _mockInsulinRepo.Setup(x => x.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(bolusInsulin);

        var treatment = new Treatment { EventType = "Meal Bolus", Insulin = 5.0 };

        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .Returns<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?>((t, _, _, _) => Task.FromResult<BulkWrite<Treatment>>([.. t]));

        // Act
        var result = (await _treatmentService.CreateTreatmentsAsync(new[] { treatment }, cancellationToken: CancellationToken.None)).ToList();

        // Assert
        result.Should().ContainSingle();
        var created = result.First();
        created.InsulinContext.Should().NotBeNull();
        created.InsulinContext!.PatientInsulinId.Should().Be(insulinId);
        created.InsulinContext.InsulinName.Should().Be("Fiasp");
        created.InsulinContext.Dia.Should().Be(3.5);
        created.InsulinContext.Peak.Should().Be(55);
        created.InsulinContext.Curve.Should().Be("ultra-rapid");
        created.InsulinContext.Concentration.Should().Be(100);
    }

    [Fact]
    public async Task CreateTreatment_NonInsulinTreatment_ShouldNotPopulateContext()
    {
        // Arrange
        var treatment = new Treatment { EventType = "Note", Notes = "Feeling good" };

        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .Returns<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?>((t, _, _, _) => Task.FromResult<BulkWrite<Treatment>>([.. t]));

        // Act
        var result = (await _treatmentService.CreateTreatmentsAsync(new[] { treatment }, cancellationToken: CancellationToken.None)).ToList();

        // Assert
        result.Should().ContainSingle();
        result.First().InsulinContext.Should().BeNull();
        _mockInsulinRepo.Verify(x => x.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()), Times.Never);
        _mockInsulinRepo.Verify(x => x.GetPrimaryBasalInsulinAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateTreatment_WithExplicitContext_ShouldNotOverride()
    {
        // Arrange
        var existingContext = new TreatmentInsulinContext
        {
            PatientInsulinId = Guid.NewGuid(),
            InsulinName = "Humalog",
            Dia = 4.0,
            Peak = 75,
            Curve = "rapid-acting",
            Concentration = 100
        };

        var treatment = new Treatment
        {
            EventType = "Meal Bolus",
            Insulin = 5.0,
            InsulinContext = existingContext
        };

        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .Returns<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?>((t, _, _, _) => Task.FromResult<BulkWrite<Treatment>>([.. t]));

        // Act
        var result = (await _treatmentService.CreateTreatmentsAsync(new[] { treatment }, cancellationToken: CancellationToken.None)).ToList();

        // Assert
        result.Should().ContainSingle();
        result.First().InsulinContext.Should().BeSameAs(existingContext);
        _mockInsulinRepo.Verify(x => x.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateTreatment_TempBasal_ShouldPopulateFromBasalInsulin()
    {
        // Arrange
        var insulinId = Guid.NewGuid();
        var basalInsulin = new PatientInsulin
        {
            Id = insulinId,
            Name = "Tresiba",
            Dia = 24.0,
            Peak = 600,
            Curve = "ultra-long",
            Concentration = 100,
            Role = InsulinRole.Basal,
            IsPrimary = true,
            IsCurrent = true
        };

        _mockInsulinRepo.Setup(x => x.GetPrimaryBasalInsulinAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(basalInsulin);

        var treatment = new Treatment { EventType = "Temp Basal", Rate = 0.8, Duration = 30 };

        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>()))
            .Returns<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?>((t, _, _, _) => Task.FromResult<BulkWrite<Treatment>>([.. t]));

        // Act
        var result = (await _treatmentService.CreateTreatmentsAsync(new[] { treatment }, cancellationToken: CancellationToken.None)).ToList();

        // Assert
        result.Should().ContainSingle();
        var created = result.First();
        created.InsulinContext.Should().NotBeNull();
        created.InsulinContext!.PatientInsulinId.Should().Be(insulinId);
        created.InsulinContext.InsulinName.Should().Be("Tresiba");
        created.InsulinContext.Dia.Should().Be(24.0);
        created.InsulinContext.Peak.Should().Be(600);
        created.InsulinContext.Curve.Should().Be("ultra-long");
        created.InsulinContext.Concentration.Should().Be(100);
    }

    #endregion
}
