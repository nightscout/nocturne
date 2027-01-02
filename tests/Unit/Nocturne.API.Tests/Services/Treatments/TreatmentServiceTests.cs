using Nocturne.API.Tests.TestDoubles;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Uploads;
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
    private readonly Mock<ILogger<TreatmentService>> _mockLogger;
    private readonly TreatmentService _treatmentService;

    public TreatmentServiceTests()
    {
        _mockStore = new Mock<ITreatmentStore>();
        _mockDecomposer = new Mock<IPerTreatmentDecomposer>().AnswersBatchPerTreatment();
        _mockCache = new Mock<ITreatmentCache>();
        _mockEvents = new Mock<IDataEventSink<Treatment>>();
        _mockLogger = new Mock<ILogger<TreatmentService>>();
        _treatmentService = new TreatmentService(
            _mockStore.Object, _mockDecomposer.Object, _mockCache.Object, _mockEvents.Object,
            _mockLogger.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));
        _mockStore.Setup(x => x.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .Returns<IReadOnlyList<StoredTreatment>, CancellationToken>((stored, _) =>
                Task.FromResult(new TreatmentReadBack([.. stored.Select(_ => (Treatment?)null)], new HashSet<Guid>())));
    }

    [Fact]
    public async Task ImportTreatmentsAsync_CountsEachTreatmentTheDecomposerRefused()
    {
        var written = new TreatmentDecomposition();
        written.Reject(1, new TreatmentMappingException(new FormatException()));
        _mockDecomposer.Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>(), It.IsAny<TreatmentDecomposition?>()))
            .ReturnsAsync(written);

        var result = await _treatmentService.ImportTreatmentsAsync([new Treatment { Id = "a" }, new Treatment { Id = "b" }]);

        result.RefusedAlone.Should().Be(1);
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
    public async Task CreateTreatmentsAsync_WhenTheDatabaseFailsTheReadBack_AnnouncesItAsWritten()
    {
        var created = new Treatment { Id = "1" };
        StoresAll(created);
        _mockStore.Setup(x => x.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.EntityFrameworkCore.DbUpdateException("read"));

        await _treatmentService.CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == created), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenTheReadBackFails_AnnouncesACopyUnderTheIdClientsHoldAndAnswersItsOwn()
    {
        var created = new Treatment { Id = "own" };
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>(
                (_, _, _, landed, _) => landed!.Add(new StoredTreatment.Named(created, 0) { ServedId = "held" }))
            .ReturnsAsync(new BulkWrite<Treatment>([created], 0));
        _mockStore.Setup(x => x.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.EntityFrameworkCore.DbUpdateException("read"));

        var answered = await _treatmentService.CreateTreatmentsAsync([new Treatment()]);

        answered.Single().Id.Should().Be("own");
        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single().Id == "held"), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>An exercise is told of as it was sent, and so holds the dose already.</summary>
    [Fact]
    public async Task CreateTreatmentsAsync_WhenAnExerciseSentWithADoseDoesNotReadBack_TellsOfTheDoseOnce()
    {
        var sent = new Treatment { Id = "exercise", EventType = "Exercise", Insulin = 2 };
        var dose = new Treatment { Id = "dose", EventType = "Correction Bolus", Insulin = 2 };
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>((_, _, _, landed, _) =>
            {
                landed!.Add(new StoredTreatment.Unnamed(sent) { HasBeside = true });
                landed.Add(new StoredTreatment.Named(dose, 0)
                {
                    IsBeside = true,
                    NamedBy = new StoredTreatmentRow(typeof(V4Models.Bolus), Guid.CreateVersion7()),
                });
            })
            .ReturnsAsync(new BulkWrite<Treatment>([sent], 0));
        ReadsBack(null, dose);
        var told = new List<Treatment>();
        _mockEvents.Setup(x => x.OnServedChangedAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<Treatment>, IReadOnlyList<Treatment>, IReadOnlyList<Treatment>, CancellationToken>(
                (created, updated, _, _) => told.AddRange([.. created, .. updated]));

        await _treatmentService.CreateTreatmentsAsync([new Treatment()]);

        told.Should().ContainSingle().Which.Should().BeSameAs(sent);
    }

    [Theory]
    [InlineData(typeof(NullReferenceException))]
    [InlineData(typeof(OperationCanceledException))]
    public async Task CreateTreatmentsAsync_ADefectOrACancellationInTheReadBack_IsNotSwallowed(Type failure)
    {
        StoresAll(new Treatment { Id = "1" });
        _mockStore.Setup(x => x.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(failure)!);

        var act = () => _treatmentService.CreateTreatmentsAsync([new Treatment()]);

        await act.Should().ThrowAsync<Exception>().Where(ex => ex.GetType() == failure);
        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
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
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>((_, _, _, landed, _) =>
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
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>((_, _, _, landed, _) =>
                landed!.Add(new StoredTreatment.Unnamed(reuploaded) { Updated = true }))
            .ReturnsAsync(new BulkWrite<Treatment>([reuploaded], 0));

        await _treatmentService.CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockEvents.Verify(x => x.OnUpdatedAsync(reuploaded, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenNothingWasStored_AnnouncesNothing()
    {
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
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
            It.IsAny<IReadOnlyList<Treatment>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()), Times.Once);
        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenTheBatchFails_AnnouncesWhatWasStoredAndRethrows()
    {
        var first = new Treatment { Id = "1" };
        BulkWrite<Treatment> stored = [first];
        var failure = new TreatmentBatchFailedException(stored, 1, 2, failedOneStored: false, new InvalidOperationException("store down"));
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>((_, _, _, landed, _) => (landed ?? throw new InvalidOperationException("No landed list.")).Add(new StoredTreatment.Unnamed(first)))
            .ThrowsAsync(failure);

        var act = () => _treatmentService.CreateTreatmentsAsync([new Treatment(), new Treatment()]);

        (await act.Should().ThrowAsync<TreatmentBatchFailedException>()).Which.Should().BeSameAs(failure);
        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == first), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenTheBatchFails_KeepsTheTreatmentsItRefused()
    {
        var refusal = new BulkWriteRejection<Treatment>(0, new Treatment { Id = "1" }, "value too long");
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .ThrowsAsync(new TreatmentBatchFailedException(
                new BulkWrite<Treatment>([], 0) { Rejected = [refusal] }, 1, 2, failedOneStored: false,
                new InvalidOperationException("store down")));
        var rejected = new Mock<IRejectedUploadRecorder>();
        var service = new TreatmentService(
            _mockStore.Object, _mockDecomposer.Object, _mockCache.Object, _mockEvents.Object,
            _mockLogger.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            rejected: rejected.Object);

        var act = () => service.CreateTreatmentsAsync([new Treatment(), new Treatment()]);

        await act.Should().ThrowAsync<TreatmentBatchFailedException>();
        rejected.Verify(r => r.RecordTreatmentsAsync(
            It.Is<IReadOnlyList<BulkWriteRejection<Treatment>>>(kept => kept.Single() == refusal), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenTheCallerCancelsMidBatch_AnnouncesWhatWasStoredAndThrowsCancellation()
    {
        using var cts = new CancellationTokenSource();
        var first = new Treatment { Id = "1" };
        BulkWrite<Treatment> stored = [first];
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Returns<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>(async (_, _, _, landed, _) =>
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
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .ThrowsAsync(new TreatmentBatchFailedException(stored, 1, 2, failedOneStored: false, new TaskCanceledException()));

        var act = () => _treatmentService.CreateTreatmentsAsync([new Treatment(), new Treatment()], cancellationToken: CancellationToken.None);

        await act.Should().ThrowAsync<TreatmentBatchFailedException>();
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenTheStoreThrowsAnythingElse_AnnouncesNothingAndPropagates()
    {
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .ThrowsAsync(new NotSupportedException());

        var act = () => _treatmentService.CreateTreatmentsAsync([new Treatment()], cancellationToken: CancellationToken.None);

        await act.Should().ThrowAsync<NotSupportedException>();
        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateTreatmentAsync_ShouldPublishEvent()
    {
        var updated = new Treatment { Id = "id", EventType = "Meal Bolus" };
        _mockStore.Setup(x => x.UpdateAsync("id", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>())).ReturnsAsync(updated);
        var result = await _treatmentService.UpdateTreatmentAsync("id", new Treatment(), CancellationToken.None);
        result.Should().NotBeNull();
        _mockEvents.Verify(x => x.OnUpdatedAsync(updated, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateTreatmentAsync_WritesAnEditAndTheV1PutToo()
    {
        _mockStore.Setup(x => x.UpdateAsync("id", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()))
            .ReturnsAsync(new Treatment { Id = "id", EventType = "Note" });

        await _treatmentService.UpdateTreatmentAsync("id", new Treatment { EventType = "Note" }, CancellationToken.None);
        await _treatmentService.UpdateV1TreatmentAsync("id", new Treatment { EventType = "Note" }, CancellationToken.None);

        _mockStore.Verify(x => x.UpdateAsync("id", It.IsAny<Treatment>(), TreatmentWriteMode.Edit, It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()), Times.Exactly(2));
        _mockStore.Verify(x => x.UpdateAsync("id", It.IsAny<Treatment>(), TreatmentWriteMode.Upload, It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()), Times.Never);
    }

    [Fact]
    public async Task ReplaceV1TreatmentAsync_WritesAnUpload()
    {
        _mockStore.Setup(x => x.UpdateAsync("id", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()))
            .ReturnsAsync(new Treatment { Id = "id", EventType = "Note" });

        await _treatmentService.ReplaceV1TreatmentAsync("id", new Treatment { EventType = "Note" }, CancellationToken.None);

        _mockStore.Verify(x => x.UpdateAsync("id", It.IsAny<Treatment>(), TreatmentWriteMode.Upload, It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()), Times.Once);
        _mockStore.Verify(x => x.UpdateAsync("id", It.IsAny<Treatment>(), TreatmentWriteMode.Edit, It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()), Times.Never);
    }

    [Fact]
    public async Task UpdateTreatmentAsync_ThatLeavesTheTreatmentDeleted_PublishesItsDelete()
    {
        var deleted = new Treatment { Id = "id", EventType = "Correction Bolus", IsValid = false };
        _mockStore.Setup(x => x.UpdateAsync("id", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>())).ReturnsAsync(deleted);

        await _treatmentService.UpdateTreatmentAsync("id", new Treatment { IsValid = false }, CancellationToken.None);

        _mockEvents.Verify(x => x.OnDeletedAsync(deleted, It.IsAny<CancellationToken>()), Times.Once);
        _mockEvents.Verify(x => x.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <param name="besideIt">Whether another record of the treatment was stored beside the span.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateTreatmentAsync_WhoseSpanWasKept_AnswersTheTreatmentAsSentAndShowsTheOwner(bool besideIt)
    {
        var stored = new Treatment { Id = "served", EventType = "Meal Bolus" };
        _mockStore.Setup(x => x.UpdateAsync("id", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()))
            .ReturnsAsync((string _, Treatment written, TreatmentWriteMode _, CancellationToken _, ICollection<StateSpanCategory> kept) =>
            {
                (written.Id, written.AdditionalProperties!["NSCLIENT_ID"]) = ("key", "kept");
                kept.Add(StateSpanCategory.DataExclusion);
                return besideIt ? stored : null;
            });
        var (service, recorded) = WithRecorder();

        var answer = await service.UpdateTreatmentAsync(
            "id", new Treatment { Id = "sent", EventType = "Exercise", AdditionalProperties = [] }, CancellationToken.None);

        (answer!.Id, answer.EventType, answer.AdditionalProperties!.Count).Should().Be(("sent", "Exercise", 0));
        ShouldShowTheKeptSpan(recorded);
        _mockEvents.Verify(x => x.OnUpdatedAsync(stored, It.IsAny<CancellationToken>()), Times.Exactly(besideIt ? 1 : 0));
        _mockEvents.Verify(x => x.OnUpdatedAsync(It.Is<Treatment>(t => t != stored), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>The rejected uploads hold one reason for an id.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATreatmentThatLostADoseAndWhoseSpanWasKept_IsShownOnceWithBothReasons(bool create)
    {
        var sent = new Treatment { Id = "sent", EventType = "Exercise", Mills = 1_700_000_000_000, UnreadDoses = UnreadDoses.Insulin };
        _mockStore.Setup(x => x.UpdateAsync("sent", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()))
            .Callback((string _, Treatment _, TreatmentWriteMode _, CancellationToken _, ICollection<StateSpanCategory> kept) => kept.Add(StateSpanCategory.DataExclusion))
            .ReturnsAsync((Treatment?)null);
        _mockStore.Setup(x => x.CreateAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>>(), It.IsAny<TreatmentWriteMode>()))
            .ReturnsAsync(new BulkWrite<Treatment>([sent], 0)
            {
                StoredInPart = [new BulkWriteRejection<Treatment>(0, sent.ShallowCopy(), "left out the insulin")],
                SpansKept = [new KeptSpan<Treatment>(0, sent, StateSpanCategory.DataExclusion)],
            });
        var (service, recorded) = WithRecorder();

        if (create)
            await service.CreateTreatmentsAsync([sent], WriteOrigin.Live, CancellationToken.None);
        else
            await service.UpdateTreatmentAsync("sent", sent, CancellationToken.None);

        recorded.Should().ContainSingle().Which.Reason.Should().Contain("a data exclusion").And.Contain("insulin");
    }

    [Fact]
    public async Task PatchTreatmentAsync_WhoseSpanWasKept_AnnouncesNothingAndShowsTheOwner()
    {
        StoreEditsWith("t1", new Treatment { Id = "t1", EventType = "Exercise" });
        var decomposition = new TreatmentDecomposition();
        decomposition.KeepSpan(0, StateSpanCategory.DataExclusion);
        _mockDecomposer.Setup(d => d.EditBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<TreatmentDecomposition?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decomposition);
        var (service, recorded) = WithRecorder();

        var answer = await service.PatchTreatmentAsync("t1", JsonSerializer.SerializeToElement(new { duration = 30 }), CancellationToken.None);

        answer!.Duration.Should().Be(30);
        ShouldShowTheKeptSpan(recorded);
        _mockEvents.VerifyNoOtherCalls();
    }

    private (TreatmentService Service, List<BulkWriteRejection<Treatment>> Recorded) WithRecorder()
    {
        var recorded = new List<BulkWriteRejection<Treatment>>();
        var recorder = new Mock<IRejectedUploadRecorder>();
        recorder.Setup(r => r.RecordTreatmentsAsync(It.IsAny<IReadOnlyList<BulkWriteRejection<Treatment>>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<BulkWriteRejection<Treatment>> refused, CancellationToken _) => recorded.AddRange(refused))
            .Returns(Task.CompletedTask);
        return (new TreatmentService(
            _mockStore.Object, _mockDecomposer.Object, _mockCache.Object, _mockEvents.Object, _mockLogger.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance), recorder.Object), recorded);
    }

    private static void ShouldShowTheKeptSpan(List<BulkWriteRejection<Treatment>> recorded) =>
        recorded.Should().ContainSingle().Which.Reason.Should()
            .Be("The time span of this record is now stored as a data exclusion, and an upload cannot change that. The stored span was kept.");

    [Fact]
    public async Task UpdateTreatmentAsync_WhenNotFound_ShouldNotPublish()
    {
        _mockStore.Setup(x => x.UpdateAsync("x", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>())).ReturnsAsync((Treatment?)null);
        var result = await _treatmentService.UpdateTreatmentAsync("x", new Treatment(), CancellationToken.None);
        result.Should().BeNull();
        _mockEvents.Verify(x => x.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateTreatmentAsync_WhenTheStoreFails_Propagates()
    {
        _mockStore.Setup(x => x.UpdateAsync("id", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>())).ThrowsAsync(new InvalidOperationException("store down"));

        var update = () => _treatmentService.UpdateTreatmentAsync("id", new Treatment(), CancellationToken.None);

        await update.Should().ThrowAsync<InvalidOperationException>();
        _mockEvents.Verify(x => x.OnUpdatedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteTreatmentAsync_ShouldPublishEvent()
    {
        var existing = new Treatment { Id = "id" };
        _mockStore.Setup(x => x.DeleteAsync("id", It.IsAny<CancellationToken>())).ReturnsAsync(new TreatmentDeletion(existing));
        var result = await _treatmentService.DeleteTreatmentAsync("id", CancellationToken.None);
        result.Should().BeTrue();
        _mockEvents.Verify(x => x.OnDeletedAsync(existing, It.IsAny<CancellationToken>()), Times.Once);
        _mockStore.Verify(x => x.GetByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteTreatmentAsync_WhenNotFound_ShouldNotPublish()
    {
        _mockStore.Setup(x => x.DeleteAsync("x", It.IsAny<CancellationToken>())).ReturnsAsync((TreatmentDeletion?)null);
        var result = await _treatmentService.DeleteTreatmentAsync("x", CancellationToken.None);
        result.Should().BeFalse();
        _mockEvents.Verify(x => x.OnDeletedAsync(It.IsAny<Treatment?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteTrioOverrideAsync_TellsClientsTheOverrideWasRemoved()
    {
        const long start = 1_700_000_000_000;
        var run = new Treatment { Id = "run", Mills = start, EventType = "Exercise", EnteredBy = "Trio" };
        _mockStore.Setup(x => x.GetByRangeAsync(start, start, It.IsAny<CancellationToken>())).ReturnsAsync([run]);
        _mockStore.Setup(x => x.DeleteAsync("run", It.IsAny<CancellationToken>())).ReturnsAsync(new TreatmentDeletion(run));

        (await _treatmentService.DeleteTrioOverrideAsync(start)).Should().Be(1);

        _mockEvents.Verify(x => x.OnDeletedAsync(run, It.IsAny<CancellationToken>()), Times.Once);
        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(created => created.Count == 0),
            It.Is<IReadOnlyList<Treatment>>(updated => updated.Count == 0),
            It.Is<IReadOnlyList<Treatment>>(removed => removed.Single() == run), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteTreatmentsAsync_ReturnsTheDecomposersCount()
    {
        _mockDecomposer.Setup(x => x.BulkDeleteAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>())).ReturnsAsync(5);
        var result = await _treatmentService.DeleteTreatmentsAsync("q", CancellationToken.None);
        result.Should().Be(5);
    }

    [Fact]
    public async Task DeleteTreatmentsAsync_ByAField_DeletesEveryMatch()
    {
        var matching = Enumerable.Range(1, 1001).Select(i => new Treatment { Id = $"{i}", EventType = "Temp Basal" }).ToList();
        _mockStore.Setup(x => x.QueryAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TreatmentQuery query, CancellationToken _) => matching.Take(query.Count).ToList());
        _mockStore.Setup(x => x.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, CancellationToken _) => new TreatmentDeletion(new Treatment { Id = id }));

        var deleted = await _treatmentService.DeleteTreatmentsAsync("find[eventType]=Temp Basal");

        deleted.Should().Be(1001);
    }

    private void StoreEditsWith(string id, Treatment? stored) =>
        _mockStore
            .Setup(x => x.EditAsync(
                id, It.IsAny<Func<Treatment, CancellationToken, Task<TreatmentEdit>>>(), TreatmentWriteMode.Patch, It.IsAny<CancellationToken>()))
            .Returns<string, Func<Treatment, CancellationToken, Task<TreatmentEdit>>, TreatmentWriteMode, CancellationToken>(
                async (_, write, _, ct) => stored is null ? null : (await write(stored, ct)).Served);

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
        _mockStore.Verify(x => x.EditAsync(It.IsAny<string>(), It.IsAny<Func<Treatment, CancellationToken, Task<TreatmentEdit>>>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>()), Times.Once);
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
    public async Task FindSameEventIdAsync_PrefersTheMealsOwnSplitBolusOverAMealStoredWhole()
    {
        const long at = 1_790_000_000_000;
        var wholeMeal = new Treatment { Id = "whole", EventType = "Meal Bolus", Mills = at, Carbs = 30, Insulin = 2 };
        var splitBolus = new Treatment { Id = "split", EventType = "Meal Bolus", Mills = at, Insulin = 2 };
        _mockStore.Setup(x => x.GetAtAsync(It.Is<IReadOnlyCollection<long>>(i => i.Single() == at), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Treatment> { wholeMeal, splitBolus });
        var resend = new Treatment
        {
            EventType = "Meal Bolus",
            Mills = at,
            Carbs = 30,
            Insulin = 2,
            PreBolus = 15,
            Notes = "second",
        };

        var id = await _treatmentService.FindSameEventIdAsync(resend, upload: false);

        id.Should().Be("split");
    }

    [Theory]
    [InlineData(true, "app")]
    [InlineData(false, "shown")]
    public async Task FindSameEventIdAsync_NamesTheRecordOfTheAppForAnUploadAndTheOneShownForAnEdit(bool upload, string expected)
    {
        const long at = 1_790_000_000_000;
        var rows = new Dictionary<string, Guid> { ["app"] = Guid.NewGuid(), ["shown"] = Guid.NewGuid() };
        Treatment Bolus(string row, string enteredBy) =>
            new() { Id = "served", RecordId = rows[row], EventType = "Bolus", Mills = at, Insulin = 2, EnteredBy = enteredBy };
        _mockStore.Setup(x => x.GetAtAsync(It.Is<IReadOnlyCollection<long>>(i => i.Single() == at), It.IsAny<CancellationToken>())).ReturnsAsync([Bolus("shown", "pump")]);
        _mockStore.Setup(x => x.GetUploadsAtAsync(It.Is<IReadOnlyCollection<long>>(i => i.Single() == at), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Bolus("shown", "pump"), Bolus("app", "app")]);
        var resend = new Treatment { EventType = "Bolus", Mills = at, Insulin = 2, EnteredBy = "app" };

        var id = await _treatmentService.FindSameEventIdAsync(resend, upload);

        id.Should().Be(upload ? rows[expected].ToString() : "served");
    }

    [Fact]
    public async Task FindSameEventIdAsync_NamesTheOwnRowOfTheShownTreatmentWhenNoUploadIsOfTheApp()
    {
        const long at = 1_790_000_000_000;
        var shown = new Treatment { Id = "served", RecordId = Guid.NewGuid(), EventType = "Note", Mills = at, EnteredBy = "pump" };
        _mockStore.Setup(x => x.GetAtAsync(It.Is<IReadOnlyCollection<long>>(i => i.Single() == at), It.IsAny<CancellationToken>())).ReturnsAsync([shown]);
        _mockStore.Setup(x => x.GetUploadsAtAsync(It.Is<IReadOnlyCollection<long>>(i => i.Single() == at), It.IsAny<CancellationToken>())).ReturnsAsync([shown]);

        var id = await _treatmentService.FindSameEventIdAsync(
            new Treatment { EventType = "Note", Mills = at, EnteredBy = "app" }, upload: true);

        id.Should().Be(shown.RecordId.ToString());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("Night", "effective")]
    public async Task FindSameEventIdAsync_TakesAnEffectiveSwitchOnlyForAnother(string? originalProfileName, string? expected)
    {
        const long at = 1_790_000_000_000;
        _mockStore.Setup(x => x.GetAtAsync(It.Is<IReadOnlyCollection<long>>(i => i.Single() == at), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Treatment> { new() { Id = "effective", EventType = "Note", Mills = at, OriginalProfileName = "Night" } });

        (await _treatmentService.FindSameEventIdAsync(
                new Treatment { EventType = "Note", Mills = at, OriginalProfileName = originalProfileName }, upload: false))
            .Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"originalProfileName":"Night"}""", "Night")]
    [InlineData("""{"originalProfileName":"Night","ORIGINALPROFILENAME":""}""", "Night")]
    [InlineData("""{"originalProfileName":5}""", "5")]
    [InlineData("""{"notes":"y","other":"new"}""", null)]
    public void Patched_IsWhatThePatchWrites_AndLeavesTheStoredTreatment(string patch, string? originalProfileName)
    {
        var stored = new Treatment
        {
            Id = "note",
            EventType = "Note",
            Mills = 1_790_000_000_000,
            Notes = "x",
            AdditionalProperties = new() { ["other"] = "old" },
        };
        var before = JsonSerializer.Serialize(stored);
        var written = JsonSerializer.Deserialize<Treatment>(before)!;
        var data = JsonSerializer.Deserialize<JsonElement>(patch);

        var patched = _treatmentService.Patched(stored, data);

        TreatmentService.ApplyJsonPatch(
            written, data, new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));
        patched!.OriginalProfileName.Should().Be(originalProfileName);
        patched.OriginalProfileName.Should().Be(written.OriginalProfileName);
        JsonSerializer.Serialize(stored).Should().Be(before);
        _treatmentService.Patched(stored, JsonSerializer.Deserialize<JsonElement>("[]")).Should().BeNull();
    }

    [Fact]
    public async Task ReachesAProfileSwitchAsync_LooksForEveryIdTheWriteMayBeStoredUnder()
    {
        IReadOnlyCollection<string> asked = [];
        _mockStore
            .Setup(x => x.NamesAProfileSwitchAsync(It.IsAny<IReadOnlyCollection<string>>(), true, It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<string> ids, bool _, CancellationToken _) => asked = ids)
            .ReturnsAsync(true);
        var unnamed = new Treatment { EventType = "Note", Mills = 1_790_000_000_000, Notes = "x" };
        var storedAs = new Treatment { EventType = "Note", Mills = 1_790_000_000_000, Notes = "x" };
        Nocturne.API.Services.V4.TreatmentDecomposer.NormalizeIdentity(storedAs);

        (await _treatmentService.ReachesAProfileSwitchAsync(
            [new Treatment { Id = "id" }, new Treatment { SyncIdentifier = "sync" }, unnamed], ["named"], create: true))
            .Should().BeTrue();

        asked.Should().BeEquivalentTo(["named", "id", "sync", storedAs.Id]);
        (await _treatmentService.ReachesAProfileSwitchAsync([], [], create: true)).Should().BeFalse();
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
    public async Task ImportTreatmentsAsync_WritesABackfillBatch()
    {
        var stored = new TreatmentDecomposition();
        _mockDecomposer
            .Setup(d => d.DecomposeBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(stored);
        var bolus = new Treatment { EventType = "Correction Bolus", Insulin = 1 };

        var result = await _treatmentService.ImportTreatmentsAsync([bolus]);

        result.Should().BeSameAs(stored);
        _mockEvents.Verify(x => x.OnCreatedAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenItHidNoCopy_TellsClientsWhatItWroteWithNoFurtherRead()
    {
        var created = new Treatment { Id = "1" };
        StoresAll(created);

        await OverHiddenCopies(new HiddenTreatmentCopies()).CreateTreatmentsAsync([new Treatment()]);

        _mockStore.Verify(x => x.ReadServedCopiesAsync(It.IsAny<CopyWrite>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(told => told.Single() == created),
            It.Is<IReadOnlyList<Treatment>>(told => told.Count == 0), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The group is one the writer's history clamp hides, or its read failed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateTreatmentsAsync_AHiddenCopyWhoseGroupIsNotRead_IsToldToWriteBackAlone(bool readFails)
    {
        var copy = new Treatment { Id = "1" };
        var row = Guid.CreateVersion7();
        var hiddenCopies = new HiddenTreatmentCopies();
        Stores(hiddenCopies, new StoredTreatment.Unnamed(copy) { NamedBy = new StoredTreatmentRow(typeof(Bolus), row), InsertedRows = [row] }, row);
        ReadsCopies(readFails);

        await OverHiddenCopies(hiddenCopies).CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == copy), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The meal's bolus is a copy, so sent whole the meal would count it twice.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateTreatmentsAsync_AMealWhoseHiddenBolusHasNoGroupRead_TellsClientsItsCarbs(bool readFails)
    {
        var meal = new Treatment { Id = "1", EventType = "Meal Bolus", Insulin = 2.35, Carbs = 24 };
        var correlation = Guid.CreateVersion7();
        var bolus = new Bolus { Id = Guid.CreateVersion7(), Timestamp = DateTime.UnixEpoch, Insulin = 2.35, CorrelationId = correlation, LegacyId = "1" };
        var carbs = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = DateTime.UnixEpoch, Carbs = 24, CorrelationId = correlation, LegacyId = "1" };
        var hiddenCopies = new HiddenTreatmentCopies();
        Stores(
            hiddenCopies,
            new StoredTreatment.Unnamed(meal)
            {
                NamedBy = new StoredTreatmentRow(typeof(Bolus), bolus.Id),
                Records = [bolus, carbs],
                InsertedRows = [bolus.Id, carbs.Id],
            },
            bolus.Id);
        ReadsCopies(readFails);

        await OverHiddenCopies(hiddenCopies).CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(told =>
                told.Single().Id == carbs.Id.ToString() && told.Single().Carbs == 24 && told.Single().Insulin == null),
            It.Is<IReadOnlyList<Treatment>>(told => told.Count == 0), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockEvents.Verify(x => x.OnCreatedAsync(
            It.Is<IReadOnlyList<Treatment>>(announced => announced.Single() == meal), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_ATakeoverWhoseGroupReadFails_UpdatesTheTreatmentClientsHold()
    {
        var held = Guid.CreateVersion7();
        var row = Guid.CreateVersion7();
        var served = new Treatment { Id = held.ToString(), RecordId = row };
        var hiddenCopies = new HiddenTreatmentCopies();
        Stores(
            hiddenCopies,
            new StoredTreatment.Named(new Treatment { Id = row.ToString() }, 0)
            {
                NamedBy = new StoredTreatmentRow(typeof(Bolus), row),
                InsertedRows = [row],
            },
            held);
        ReadsBack(served);
        ReadsCopies(fails: true);

        await OverHiddenCopies(hiddenCopies).CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(told => told.Count == 0),
            It.Is<IReadOnlyList<Treatment>>(told => told.Single() == served), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>A write that ends an earlier override reports that one's hidden copy too, which says nothing of the new one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateTreatmentsAsync_ANewOverrideWhoseGroupReadFails_IsAnUpdateOnlyWhenItJoinedAStoredGroup(bool joins)
    {
        var (row, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var served = new Treatment { Id = (joins ? other : row).ToString(), RecordId = row };
        var hiddenCopies = new HiddenTreatmentCopies();
        Stores(
            hiddenCopies,
            new StoredTreatment.Named(new Treatment { Id = row.ToString() }, 0)
            {
                NamedBy = new StoredTreatmentRow(typeof(StateSpan), row),
                InsertedRows = [row],
            },
            new RecordTypeChange(typeof(StateSpan), WriteOrigin.Live, [], [], []) { Hidden = [other], Joined = joins ? [row] : [] });
        ReadsBack(served);
        ReadsCopies(fails: true);
        Treatment[] created = joins ? [] : [served];
        Treatment[] updated = joins ? [served] : [];

        await OverHiddenCopies(hiddenCopies).CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(told => told.SequenceEqual(created)),
            It.Is<IReadOnlyList<Treatment>>(told => told.SequenceEqual(updated)),
            It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Clients hold the group the bolus took over, which no read showed the writer.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateTreatmentsAsync_AMealWhoseBolusJoinedAnUnreadGroup_TellsClientsItsCarbsAndTheUnrelatedDose(bool readFails)
    {
        var correlation = Guid.CreateVersion7();
        var bolus = new Bolus { Id = Guid.CreateVersion7(), Timestamp = DateTime.UnixEpoch, Insulin = 2.35, CorrelationId = correlation, LegacyId = "1" };
        var carbs = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = DateTime.UnixEpoch, Carbs = 24, CorrelationId = correlation, LegacyId = "1" };
        var other = new Treatment { Id = "2" };
        var otherRow = Guid.CreateVersion7();
        var linked = new HiddenTreatmentCopies();
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Returns<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>(async (_, _, _, landed, _) =>
            {
                await linked.OnChangedAsync(
                    new RecordsChanged([new RecordTypeChange(typeof(Bolus), WriteOrigin.Live, [], [], []) { Joined = [bolus.Id] }]),
                    CancellationToken.None);
                landed!.Add(new StoredTreatment.Unnamed(new Treatment { Id = "1", EventType = "Meal Bolus", Insulin = 2.35, Carbs = 24 })
                {
                    NamedBy = new StoredTreatmentRow(typeof(Bolus), bolus.Id),
                    Records = [bolus, carbs],
                    InsertedRows = [bolus.Id, carbs.Id],
                });
                landed.Add(new StoredTreatment.Unnamed(other)
                {
                    NamedBy = new StoredTreatmentRow(typeof(Bolus), otherRow),
                    InsertedRows = [otherRow],
                });
                return new BulkWrite<Treatment>([], 0);
            });
        ReadsCopies(readFails, bolus.Id);

        await OverHiddenCopies(linked).CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(told =>
                told.Count == 2 && told[0].Id == carbs.Id.ToString() && told[0].Insulin == null && told[1] == other),
            It.Is<IReadOnlyList<Treatment>>(told => told.Count == 0), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Clients hold the carbs the meal joined, so sent whole the meal would count them twice.</summary>
    [Fact]
    public async Task CreateTreatmentsAsync_AMealWhoseCarbsJoinedAnUnreadGroup_TellsClientsItsBolus()
    {
        var correlation = Guid.CreateVersion7();
        var bolus = new Bolus { Id = Guid.CreateVersion7(), Timestamp = DateTime.UnixEpoch, Insulin = 2.35, CorrelationId = correlation, LegacyId = "1" };
        var carbs = new CarbIntake { Id = Guid.CreateVersion7(), Timestamp = DateTime.UnixEpoch, Carbs = 24, CorrelationId = correlation, LegacyId = "1" };
        var linked = new HiddenTreatmentCopies();
        Stores(
            linked,
            new StoredTreatment.Unnamed(new Treatment { Id = "1", EventType = "Meal Bolus", Insulin = 2.35, Carbs = 24 })
            {
                NamedBy = new StoredTreatmentRow(typeof(Bolus), bolus.Id),
                Records = [bolus, carbs],
                InsertedRows = [bolus.Id, carbs.Id],
            },
            new RecordTypeChange(typeof(CarbIntake), WriteOrigin.Live, [], [], []) { Joined = [carbs.Id] });
        ReadsCopies(fails: false, carbs.Id);

        await OverHiddenCopies(linked).CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(told => told.Single().Insulin == 2.35 && told.Single().Carbs == null),
            It.Is<IReadOnlyList<Treatment>>(told => told.Count == 0), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>A clamped writer's own old dose does not read back either.</summary>
    [Fact]
    public async Task CreateTreatmentsAsync_ATreatmentThatDoesNotReadBackAndIsInNoGroup_IsToldAsWritten()
    {
        var dose = new Treatment { Id = "1" };
        var row = new StoredTreatmentRow(typeof(Bolus), Guid.CreateVersion7());
        Stores(new HiddenTreatmentCopies(), new StoredTreatment.Unnamed(dose) { NamedBy = row, InsertedRows = [row.Id] });
        ReadsCopies(fails: false);

        await OverHiddenCopies(new HiddenTreatmentCopies()).CreateTreatmentsAsync([new Treatment()]);

        _mockStore.Verify(x => x.ReadServedCopiesAsync(
            It.Is<CopyWrite>(write => write.Linked.Hidden.Count == 0 && write.Unshown[typeof(Bolus)].Single() == row.Id),
            It.IsAny<CancellationToken>()), Times.Once);
        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(told => told.Single() == dose),
            It.Is<IReadOnlyList<Treatment>>(told => told.Count == 0), It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateTreatmentsAsync_WhenEveryTreatmentReadsBack_ReadsNoDuplicateGroup()
    {
        var row = new StoredTreatmentRow(typeof(Bolus), Guid.CreateVersion7());
        var dose = new Treatment { Id = row.Id.ToString(), RecordId = row.Id };
        Stores(new HiddenTreatmentCopies(), new StoredTreatment.Named(dose, 0) { NamedBy = row, InsertedRows = [row.Id] });
        ReadsBack(dose);

        await OverHiddenCopies(new HiddenTreatmentCopies()).CreateTreatmentsAsync([new Treatment()]);

        _mockStore.Verify(x => x.ReadServedCopiesAsync(It.IsAny<CopyWrite>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>A treatment stored before is served under a dose the write added to it, and what clients held cannot be read.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateTreatmentsAsync_WhenWhatItReshapedIsNotRead_CreatesADoseServedUnderANewRow(bool leadIsNew)
    {
        var bolus = new Bolus { Id = Guid.CreateVersion7() };
        var other = new CarbIntake { Id = Guid.CreateVersion7() };
        var meal = new Treatment { Id = bolus.Id.ToString(), RecordId = bolus.Id };
        Stores(new HiddenTreatmentCopies(), new StoredTreatment.Named(meal, 0)
        {
            Updated = true,
            NamedBy = new StoredTreatmentRow(typeof(Bolus), bolus.Id),
            Records = [bolus, other],
            InsertedRows = [leadIsNew ? bolus.Id : other.Id],
        });
        ReadsBack(meal);
        _mockStore.Setup(x => x.ReadReshapedAsync(It.IsAny<LinkedCopies>(), It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.EntityFrameworkCore.DbUpdateException("store down"));

        await OverHiddenCopies(new HiddenTreatmentCopies()).CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(x => x.OnServedChangedAsync(
            It.Is<IReadOnlyList<Treatment>>(told => told.Count == (leadIsNew ? 1 : 0)),
            It.Is<IReadOnlyList<Treatment>>(told => told.Count == (leadIsNew ? 0 : 1)),
            It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private void ReadsCopies(bool fails, params Guid[] untold)
    {
        var read = _mockStore.Setup(x => x.ReadServedCopiesAsync(It.IsAny<CopyWrite>(), It.IsAny<CancellationToken>()));
        if (fails)
            read.ThrowsAsync(new Microsoft.EntityFrameworkCore.DbUpdateException("store down"));
        else
            read.ReturnsAsync(new ServedCopies(new HashSet<Guid>(), [], new HashSet<Guid>(untold)));
    }

    [Fact]
    public async Task CreateTreatmentsAsync_DoesNotCountACopyAnEarlierWriteOfItsScopeHid()
    {
        var hiddenCopies = new HiddenTreatmentCopies();
        await HideAsync(hiddenCopies, Guid.CreateVersion7());
        StoresAll(new Treatment { Id = "1" });

        await OverHiddenCopies(hiddenCopies).CreateTreatmentsAsync([new Treatment()]);

        _mockStore.Verify(x => x.ReadServedCopiesAsync(It.IsAny<CopyWrite>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A meal of two records is sent half by half, and to no sink whole. What a pull stores is known as the pull's to
    /// the sink alone, and what a connector publishes is no edit.
    /// </summary>
    [Theory]
    [InlineData(true, "upload", false)]
    [InlineData(false, "upload", true)]
    [InlineData(true, "pull", true)]
    [InlineData(true, "connector", true)]
    public async Task CreateTreatmentsAsync_OnlyAMealOfTwoRecordsIsKeptFromTheSink(bool joins, string writer, bool toSink)
    {
        var meal = new Treatment { Id = "1", RecordId = Guid.CreateVersion7(), Insulin = 2, Carbs = 24, JoinsRecords = joins };
        StoresAll(meal);
        var scopes = new Mock<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        var service = SendingMealsApart(new HiddenTreatmentCopies(), scopes.Object);

        using (writer == "pull" ? NightscoutPull.Begin() : null)
        using (writer == "connector" ? Nocturne.Infrastructure.Data.Services.UpstreamFingerprintScope.Open(new Dictionary<(string? Source, string LegacyId), string?>()) : null)
            await service.CreateTreatmentsAsync([new Treatment()]);

        _mockEvents.Verify(
            x => x.OnCreatedAsync(It.Is<IReadOnlyList<Treatment>>(sent => sent.Single() == meal), It.IsAny<CancellationToken>()),
            Times.Exactly(toSink ? 1 : 0));
        scopes.Verify(x => x.CreateScope(), Times.Exactly(toSink ? 0 : 1));
    }

    /// <summary>A send runs apart from its caller, so only the caller can say that a pull of Nightscout made the change.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhatAPullChanged_IsNotSent(bool pulled)
    {
        var bolus = new Bolus { Id = Guid.CreateVersion7(), Insulin = 2 };
        var stored = new Treatment { Id = "1", RecordId = bolus.Id, Insulin = 2 };
        _mockStore.Setup(x => x.GetStayedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<SentDocument>>());
        var hiddenCopies = new HiddenTreatmentCopies();
        Stores(hiddenCopies, new StoredTreatment.Named(stored, 0) { LegacyId = "app-1", InsertedRows = [bolus.Id] });
        var scopes = new Mock<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        var service = SendingMealsApart(hiddenCopies, scopes.Object);

        using (pulled ? NightscoutPull.Begin() : null)
        {
            await service.SendChangedByConnectorAsync([bolus]);
            await service.ChangingByConnectorAsync(
                () => Task.FromResult<IReadOnlyCollection<Guid>>([bolus.Id]),
                () => Task.FromResult(new BulkWrite<Bolus>([bolus], 0) { Updated = [bolus] }));
            await service.CreateTreatmentsAsync([new Treatment()]);
        }

        scopes.Verify(x => x.CreateScope(), Times.Exactly(pulled ? 0 : 3));
    }

    /// <summary>Of a change that failed, what it committed is sent, and the caller still learns that it failed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingByConnectorAsync_ThatFails_SendsWhatItCommitted(bool committed)
    {
        var bolus = new Bolus { Id = Guid.CreateVersion7(), Insulin = 2 };
        List<string> steps = [];
        _mockStore.Setup(x => x.GetStayedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .Callback(() => steps.Add("stayed read"))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<SentDocument>>());
        var scopes = new Mock<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();
        scopes.Setup(x => x.CreateScope()).Callback(() => steps.Add("sent"));

        var change = () => SendingMealsApart(new HiddenTreatmentCopies(), scopes.Object).ChangingByConnectorAsync(
            () => Task.FromResult<IReadOnlyCollection<Guid>>([bolus.Id]),
            () =>
            {
                steps.Add("changed");
                var failure = new OperationCanceledException();
                if (committed)
                    CommittedWrite.Attach(failure, new BulkWrite<Bolus>([bolus], 0) { Updated = [bolus] });
                return Task.FromException<BulkWrite<Bolus>>(failure);
            });

        await change.Should().ThrowAsync<OperationCanceledException>();
        steps.Should().Equal(committed ? ["stayed read", "changed", "sent"] : ["stayed read", "changed"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateTreatmentAsync_ThatTookOutAHalf_IsKeptFromTheSink(bool tookOut)
    {
        var left = new Treatment { Id = "1", RecordId = Guid.CreateVersion7(), Insulin = 2 };
        _mockStore.Setup(x => x.ReadReshapedAsync(It.IsAny<LinkedCopies>(), It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ServedReshape.None);
        var hiddenCopies = new HiddenTreatmentCopies();
        _mockStore.Setup(x => x.UpdateAsync("1", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StateSpanCategory>>()))
            .Returns(async () =>
            {
                if (tookOut)
                    await hiddenCopies.OnChangedAsync(new RecordsChanged(
                        [new(typeof(CarbIntake), WriteOrigin.Live, [], [], [new CarbIntake { Id = Guid.CreateVersion7(), Carbs = 24 }])]),
                        CancellationToken.None);
                return left;
            });
        var scopes = new Mock<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>();

        await SendingMealsApart(hiddenCopies, scopes.Object).UpdateTreatmentAsync("1", new Treatment(), CancellationToken.None);

        _mockEvents.Verify(x => x.OnUpdatedAsync(left, It.IsAny<CancellationToken>()), Times.Exactly(tookOut ? 0 : 1));
        scopes.Verify(x => x.CreateScope(), Times.Exactly(tookOut ? 1 : 0));
    }

    private TreatmentService SendingMealsApart(
        HiddenTreatmentCopies hiddenCopies, Microsoft.Extensions.DependencyInjection.IServiceScopeFactory scopes) =>
        new(
            _mockStore.Object, _mockDecomposer.Object, _mockCache.Object, _mockEvents.Object,
            _mockLogger.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            hiddenCopies: hiddenCopies,
            meals: new V4TreatmentChanges(
                scopes, Mock.Of<Nocturne.Core.Contracts.Multitenancy.ITenantAccessor>(), NullLogger<V4TreatmentChanges>.Instance));

    private TreatmentService OverHiddenCopies(HiddenTreatmentCopies hiddenCopies) =>
        new(
            _mockStore.Object, _mockDecomposer.Object, _mockCache.Object, _mockEvents.Object,
            _mockLogger.Object,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            hiddenCopies: hiddenCopies);

    private static RecordTypeChange Hiding(params Guid[] rows) =>
        new(typeof(Bolus), WriteOrigin.Live, [], [], []) { Hidden = rows };

    private static Task HideAsync(HiddenTreatmentCopies hiddenCopies, params Guid[] rows) =>
        hiddenCopies.OnChangedAsync(new RecordsChanged([Hiding(rows)]), CancellationToken.None);

    /// <summary>The store writes <paramref name="stored"/> and leaves <paramref name="hidden"/> as copies reads hide.</summary>
    private void Stores(HiddenTreatmentCopies hiddenCopies, StoredTreatment stored, params Guid[] hidden) =>
        Stores(hiddenCopies, stored, Hiding(hidden));

    /// <summary>The store writes <paramref name="stored"/> and reports <paramref name="change"/>.</summary>
    private void Stores(HiddenTreatmentCopies hiddenCopies, StoredTreatment stored, RecordTypeChange change) =>
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Returns<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>(async (_, _, _, landed, _) =>
            {
                await hiddenCopies.OnChangedAsync(new RecordsChanged([change]), CancellationToken.None);
                landed!.Add(stored);
                return new BulkWrite<Treatment>([stored.Created], 0);
            });

    /// <summary>The store writes each of <paramref name="created"/> and reports each as stored.</summary>
    private void StoresAll(params Treatment[] created) =>
        _mockStore.Setup(x => x.CreateAsync(It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>(), It.IsAny<ICollection<StoredTreatment>?>(), It.IsAny<TreatmentWriteMode>()))
            .Callback<IReadOnlyList<Treatment>, WriteOrigin, CancellationToken, ICollection<StoredTreatment>?, TreatmentWriteMode>((_, _, _, landed, _) =>
            {
                foreach (var treatment in created)
                    landed!.Add(new StoredTreatment.Unnamed(treatment));
            })
            .ReturnsAsync(new BulkWrite<Treatment>(created, 0));

    /// <summary>Reads serve <paramref name="served"/> for the stored treatments, in order.</summary>
    private void ReadsBack(params Treatment?[] served) =>
        _mockStore.Setup(x => x.ReadBackAsync(It.IsAny<IReadOnlyList<StoredTreatment>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentReadBack(served, new HashSet<Guid>()));
}
