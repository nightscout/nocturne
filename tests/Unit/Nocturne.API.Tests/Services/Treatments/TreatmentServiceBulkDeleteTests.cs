using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// Tests for <see cref="TreatmentService.DeleteTreatmentsAsync"/>: field-filtered deletes must
/// resolve matches through the read path and delete individually (never the coarse by-time sweep,
/// which would remove every record type in the window), while pure time-range deletes still
/// delegate to the decomposer sweep.
/// </summary>
public class TreatmentServiceBulkDeleteTests
{
    private readonly Mock<ITreatmentStore> _store = new();
    private readonly Mock<IPerTreatmentDecomposer> _decomposer = new Mock<IPerTreatmentDecomposer>().AnswersBatchPerTreatment();
    private readonly Mock<ITreatmentCache> _cache = new();
    private readonly Mock<IDataEventSink<Treatment>> _events = new();
    private readonly TreatmentService _service;

    public TreatmentServiceBulkDeleteTests() => _service = Service();

    private TreatmentService Service(HiddenTreatmentCopies? hiddenCopies = null) => new(
        _store.Object, _decomposer.Object, _cache.Object, _events.Object,
        NullLogger<TreatmentService>.Instance,
        new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
        hiddenCopies: hiddenCopies);

    [Fact]
    public async Task DeleteTreatmentsAsync_EventTypeFilter_DeletesOnlyMatchingRecords()
    {
        // The data-loss case: find[eventType]=Note&find[created_at][$gte]=X must not touch
        // boluses and carbs in the same window
        var find = "find[eventType]=Note&find[created_at][$gte]=2023-01-01T00:00:00.000Z";
        var matching = new List<Treatment>
        {
            new() { Id = "note-1", Mills = 1672531200001, EventType = "Note" },
            new() { Id = "note-2", Mills = 1672531200002, EventType = "Note" },
        };

        _store
            .Setup(s => s.QueryAsync(
                It.Is<TreatmentQuery>(q => q.Find == find), It.IsAny<CancellationToken>()))
            .ReturnsAsync(matching);
        _store
            .Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentDeletion(null));

        var deleted = await _service.DeleteTreatmentsAsync(find);

        deleted.Should().Be(2);
        _store.Verify(s => s.DeleteAsync("note-1", false, It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.DeleteAsync("note-2", false, It.IsAny<CancellationToken>()), Times.Once);
        _decomposer.Verify(
            d => d.BulkDeleteAsync(It.IsAny<string?>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _events.Verify(e => e.OnDeletedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task DeleteTreatmentsAsync_ATempBasalWithACopy_NamesEachIdItMayBeHeldBy()
    {
        var (row, copy) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var copies = new TreatmentCopies("served", new Dictionary<Guid, string> { [copy] = "served", [row] = "own" });
        var find = "find[eventType]=Temp Basal";
        _store.Setup(s => s.QueryAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Treatment { Id = "served", RecordId = row, EventType = "Temp Basal" }]);
        _store.Setup(s => s.DeleteAsync("served", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentDeletion(new Treatment { Id = "served", RecordId = row, Copies = copies }));

        (await _service.DeleteTreatmentsAsync(find)).Should().Be(1);

        VerifyRemoved("served", "own");
    }

    /// <summary>What is left of the dose is unknown, so the id it may still be served under is not removed from clients.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATempBasalWhoseCopiesCannotBeRead_KeepsItsServedId_UnlessEveryCopyWent(bool everyCopy)
    {
        var (row, copy) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var hiddenCopies = new HiddenTreatmentCopies();
        TempBasal[] gone = everyCopy ? [new() { Id = row }, new() { Id = copy }] : [new() { Id = row }];
        var invalid = new Treatment
        {
            Id = "served",
            RecordId = row,
            IsValid = false,
            Copies = new TreatmentCopies("served", new Dictionary<Guid, string> { [copy] = "served", [row] = "own" }),
        };
        _store.Setup(s => s.UpdateAsync("own", It.IsAny<Treatment>(), It.IsAny<TreatmentWriteMode>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await hiddenCopies.OnChangedAsync(
                    new([new RecordTypeChange(typeof(TempBasal), WriteOrigin.Live, [], [], gone)]), CancellationToken.None);
                return invalid;
            });
        _store.Setup(s => s.ReadReshapedAsync(It.IsAny<LinkedCopies>(), It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Npgsql.NpgsqlException("the connection broke"));

        await Service(hiddenCopies).UpdateTreatmentAsync("own", invalid);

        VerifyRemoved(everyCopy ? ["served", "own"] : ["own"]);
    }

    private void VerifyRemoved(params string[] ids) =>
        _events.Verify(e => e.OnServedChangedAsync(
            It.IsAny<IReadOnlyList<Treatment>>(), It.IsAny<IReadOnlyList<Treatment>>(),
            It.Is<IReadOnlyList<Treatment>>(removed => removed.Select(t => t.Id).SequenceEqual(ids)), It.IsAny<CancellationToken>()), Times.Once);

    [Fact]
    public async Task DeleteTreatmentsAsync_CreatedAtEq_DelegatesToTimeRangeSweep()
    {
        // Trio's remote delete: find[created_at][$eq]=<iso> is a pure (exact) time bound, so the
        // decomposer sweep handles it and removes the record plus its correlated siblings
        var find = "find[created_at][$eq]=2023-01-01T10:30:00.000Z";
        _decomposer
            .Setup(d => d.BulkDeleteAsync(find, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var deleted = await _service.DeleteTreatmentsAsync(find);

        deleted.Should().Be(1);
        _decomposer.Verify(d => d.BulkDeleteAsync(find, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.QueryAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteTreatmentsAsync_TimeRangeOnly_DelegatesToSweep()
    {
        var find = "find[created_at][$gte]=2023-01-01T00:00:00Z&find[created_at][$lte]=2023-01-02T00:00:00Z";
        _decomposer
            .Setup(d => d.BulkDeleteAsync(find, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5);

        var deleted = await _service.DeleteTreatmentsAsync(find);

        deleted.Should().Be(5);
        _store.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteTreatmentsAsync_NoMatches_ReturnsZero()
    {
        _store
            .Setup(s => s.QueryAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Treatment>());

        var deleted = await _service.DeleteTreatmentsAsync("find[eventType]=Note&find[created_at][$gte]=2023-01-01T00:00:00Z");

        deleted.Should().Be(0);
    }

    [Fact]
    public async Task DeleteTreatmentsAsync_BareRegexLiteralOnEventType_DeletesExactlyTheRegexMatches()
    {
        var projection = new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups();
        projection.SetupWindowRead(
            new List<Treatment>
            {
                new() { Id = "note-1", Mills = 3000, EventType = "Note" },
                new() { Id = "bolus-1", Mills = 2000, EventType = "Meal Bolus" },
                new() { Id = "note-2", Mills = 1000, EventType = "NOTE" },
            },
            range => !range.IncludeDeleted);
        var readService = new TreatmentReadService(
            projection.Object,
            new Mock<ITreatmentDecomposer>().Object,
            TestLegacyRepositories.Of(),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            NullLogger<TreatmentReadService>.Instance);
        _store
            .Setup(s => s.QueryAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .Returns((TreatmentQuery q, CancellationToken ct) => readService.QueryAsync(q, ct));
        _store
            .Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentDeletion(null));

        var deleted = await _service.DeleteTreatmentsAsync("find[eventType]=/note/i");

        deleted.Should().Be(2);
        _store.Verify(s => s.DeleteAsync("note-1", false, It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.DeleteAsync("note-2", false, It.IsAny<CancellationToken>()), Times.Once);
        _store.Verify(s => s.DeleteAsync("bolus-1", false, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteTreatmentsAsync_IsValidFalse_DeletesNothingBecauseTheMatchesAreAlreadyDeleted()
    {
        var projection = new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups();
        projection.SetupWindowRead(
            new List<Treatment>
            {
                new() { Id = "live", Mills = 3000, EventType = "Meal Bolus" },
                new() { Id = "deleted", Mills = 2000, EventType = "Meal Bolus", IsValid = false },
            },
            range => range.IncludeDeleted);
        var readService = new TreatmentReadService(
            projection.Object,
            new Mock<ITreatmentDecomposer>().Object,
            TestLegacyRepositories.Of(),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            NullLogger<TreatmentReadService>.Instance);
        _store
            .Setup(s => s.QueryAsync(It.IsAny<TreatmentQuery>(), It.IsAny<CancellationToken>()))
            .Returns((TreatmentQuery q, CancellationToken ct) => readService.QueryAsync(q, ct));
        _store
            .Setup(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TreatmentDeletion(null));

        var deleted = await _service.DeleteTreatmentsAsync("find[isValid]=false");

        deleted.Should().Be(0);
        _store.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _events.Verify(e => e.OnDeletedAsync(It.IsAny<Treatment>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
