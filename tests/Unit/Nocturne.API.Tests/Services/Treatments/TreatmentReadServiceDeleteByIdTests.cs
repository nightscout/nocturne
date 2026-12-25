using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// Tests for <see cref="TreatmentReadService.DeleteAsync"/> with raw record UUIDs — the id shape
/// projected treatments carry in memory (the 24-hex ObjectId only exists on the wire), and what
/// the field-filtered bulk-delete path passes back in.
/// </summary>
public class TreatmentReadServiceDeleteByIdTests
{
    private readonly Mock<IV4ToLegacyProjectionService> _projection = new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups();
    private readonly Mock<IPerTreatmentDecomposer> _decomposer = new Mock<IPerTreatmentDecomposer>().AnswersBatchPerTreatment();
    private readonly Mock<ITempBasalRepository> _tempBasalRepo = new();
    private readonly Mock<IBolusRepository> _bolusRepo = new();
    private readonly Mock<ICarbIntakeRepository> _carbIntakeRepo = new();
    private readonly Mock<IBGCheckRepository> _bgCheckRepo = new();
    private readonly Mock<INoteRepository> _noteRepo = new();
    private readonly Mock<IDeviceEventRepository> _deviceEventRepo = new();
    private readonly Mock<IBolusCalculationRepository> _bolusCalcRepo = new();
    private readonly Mock<IStateSpanService> _stateSpans = new();
    private readonly Mock<IWriteBackSentRecords> _sentRecords = new();
    private readonly TreatmentReadService _service;

    public TreatmentReadServiceDeleteByIdTests()
    {
        _service = new TreatmentReadService(
            _projection.Object,
            _decomposer.Object,
            TestLegacyRepositories.Of(
                tempBasals: _tempBasalRepo.Object,
                boluses: _bolusRepo.Object,
                carbIntakes: _carbIntakeRepo.Object,
                bgChecks: _bgCheckRepo.Object,
                notes: _noteRepo.Object,
                deviceEvents: _deviceEventRepo.Object,
                bolusCalculations: _bolusCalcRepo.Object),
            _stateSpans.Object,
            _sentRecords.Object,
            NullLogger<TreatmentReadService>.Instance);
    }

    private void ServeSpan(string id)
    {
        _projection.Setup(p => p.GetProjectedStateSpanTreatmentAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { Id = id, EventType = "Exercise" });
        _projection.Setup(p => p.GetStateSpanTreatmentIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(id);
    }

    [Fact]
    public async Task DeleteAsync_OfASpanThatIsNoTreatmentByThen_DeletesNothingAndFindsNone()
    {
        const string id = "moved";
        ServeSpan(id);
        _stateSpans.Setup(s => s.DeleteStateSpanAsync(
                id, It.Is<IReadOnlySet<StateSpanCategory>>(c => c.SetEquals(StateSpanCategories.TreatmentSpans)),
                WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StateSpanCategoryRefusedException(StateSpanCategory.DataExclusion));

        (await _service.DeleteAsync(id, findUpstreamCopies: false)).Should().BeNull();

        _decomposer.Verify(
            d => d.DeleteByLegacyIdAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UpdateAsync_OfASpanKeptWhileTheWriteRan_NamesItsCategoryAndServesNothing()
    {
        const string id = "moved";
        ServeSpan(id);
        var decomposition = new TreatmentDecomposition();
        decomposition.KeepSpan(0, StateSpanCategory.DataExclusion);
        _decomposer.Setup(d => d.EditBatchAsync(
                It.IsAny<IReadOnlyList<Treatment>>(), WriteOrigin.Live, It.IsAny<TreatmentDecomposition?>(), It.IsAny<CancellationToken>()))
            .Callback(() => _projection.Setup(p => p.GetProjectedStateSpanTreatmentAsync(id, It.IsAny<CancellationToken>()))
                .ReturnsAsync((Treatment?)null))
            .ReturnsAsync(decomposition);
        List<StateSpanCategory> kept = [];

        (await _service.UpdateAsync(id, new Treatment { EventType = "Exercise" }, TreatmentWriteMode.Edit, kept: kept)).Should().BeNull();

        kept.Should().Equal(StateSpanCategory.DataExclusion);
    }

    [Fact]
    public async Task DeleteAsync_IdOfNoRecord_DeletesTheStateSpanItResolvesTo()
    {
        const string clientId = "8F2C1D4E-6B7A-4C3D-9E8F-1A2B3C4D5E6F";
        var spanId = Guid.CreateVersion7().ToString();
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentAsync(clientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { Id = spanId, EventType = "Temporary Override" });
        _projection
            .Setup(p => p.GetStateSpanTreatmentIdAsync(clientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(clientId);
        _stateSpans.Setup(s => s.DeleteStateSpanAsync(spanId, It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StateSpan { Id = spanId, Source = "test" }]);

        var deleted = await _service.DeleteAsync(clientId, findUpstreamCopies: false);

        deleted.Should().NotBeNull();
        deleted!.Served!.Id.Should().Be(spanId);
        _decomposer.Verify(
            p => p.DeleteNotesServedWithSpansAsync(
                It.Is<IReadOnlyCollection<StateSpan>>(spans => spans.Single().Id == spanId), It.IsAny<CancellationToken>()),
            Times.Once);
        _stateSpans.Verify(s => s.DeleteStateSpanAsync(spanId, It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _decomposer.Verify(
            p => p.DeleteByLegacyIdAsync(clientId, WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("Nightscout")]
    [InlineData("Trio")]
    public async Task DeleteAsync_ExerciseServedFromAStateSpan_DeletesTheSpan(string enteredBy)
    {
        const string servedId = "6650f1f77bcf86cd79943901";
        var spanId = Guid.CreateVersion7().ToString();
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentAsync(servedId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { Id = spanId, EventType = "Exercise", EnteredBy = enteredBy, Duration = 45 });
        _projection
            .Setup(p => p.GetStateSpanTreatmentIdAsync(servedId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(servedId);
        _stateSpans.Setup(s => s.DeleteStateSpanAsync(spanId, It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StateSpan { Id = spanId, Source = "test" }]);

        var deleted = await _service.DeleteAsync(servedId, findUpstreamCopies: false);

        deleted!.Served!.EventType.Should().Be("Exercise");
        _stateSpans.Verify(s => s.DeleteStateSpanAsync(spanId, It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _decomposer.Verify(
            p => p.DeleteByLegacyIdAsync(servedId, WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_RawGuidWithLegacyId_DeletesViaLegacyIdForSiblingCleanup()
    {
        var id = Guid.NewGuid();
        var bolus = new Bolus
        {
            Id = id,
            LegacyId = "507f1f77bcf86cd799439011",
            Timestamp = DateTime.UtcNow,
        };
        // The delete helper resolves records through the IV4Repository<T> base slot (the derived
        // interfaces re-declare GetByIdAsync/DeleteAsync with `new`; concrete repos implement both
        // slots with one method, so only mocks need to distinguish them)
        _bolusRepo.As<IV4Repository<Bolus>>()
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(bolus);
        _decomposer
            .Setup(p => p.DeleteByLegacyIdAsync(
                bolus.LegacyId, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(2);

        var deleted = await _service.DeleteAsync(id.ToString(), findUpstreamCopies: false);

        deleted.Should().NotBeNull();
        _decomposer.Verify(
            p => p.DeleteByLegacyIdAsync(bolus.LegacyId, WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once);
        _bolusRepo.As<IV4Repository<Bolus>>().Verify(
            r => r.DeleteAsync(It.IsAny<Guid>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DeleteAsync_RecordWhoseLegacyIdNamesAMemberOfASpanGroup_DeletesUnderThatIdOnce()
    {
        var id = Guid.NewGuid();
        var spanId = Guid.CreateVersion7().ToString();
        const string memberId = "507f1f77bcf86cd799439011";
        const string shownId = "507f1f77bcf86cd799439022";
        var bolus = new Bolus { Id = id, LegacyId = memberId, Timestamp = DateTime.UtcNow };
        _bolusRepo.As<IV4Repository<Bolus>>()
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(bolus);
        _decomposer
            .Setup(p => p.DeleteByLegacyIdAsync(memberId, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _projection
            .Setup(p => p.HoldsStateSpanTreatmentIdAsync(memberId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentAsync(memberId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { Id = spanId, EventType = "Temporary Override" });
        _projection
            .Setup(p => p.GetStateSpanTreatmentIdAsync(memberId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(shownId);
        _stateSpans.Setup(s => s.DeleteStateSpanAsync(spanId, It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StateSpan { Id = spanId, Source = "test" }]);

        var deleted = await _service.DeleteAsync(id.ToString(), findUpstreamCopies: false);

        deleted!.Served!.Id.Should().Be(spanId);
        _stateSpans.Verify(s => s.DeleteStateSpanAsync(spanId, It.IsAny<IReadOnlySet<StateSpanCategory>>(), WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _decomposer.Verify(
            p => p.DeleteByLegacyIdAsync(shownId, WriteOrigin.Live, It.IsAny<CancellationToken>()), Times.Once);
        _decomposer.Verify(
            p => p.DeleteByLegacyIdAsync(memberId, WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once,
            "the records under the member's id were deleted before the span, and not again after it");
    }

    [Fact]
    public async Task DeleteAsync_RawGuidWithoutLegacyId_DeletesDirectlyFromOwningRepo()
    {
        var id = Guid.NewGuid();
        var note = new Note { Id = id, Timestamp = DateTime.UtcNow };
        _noteRepo.As<IV4Repository<Note>>()
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(note);

        var deleted = await _service.DeleteAsync(id.ToString(), findUpstreamCopies: false);

        deleted.Should().NotBeNull();
        _noteRepo.As<IV4Repository<Note>>().Verify(
            r => r.DeleteAsync(id, WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_RawGuidOwnedByNoRepo_DeletesNothing()
    {
        var deleted = await _service.DeleteAsync(Guid.NewGuid().ToString(), findUpstreamCopies: false);

        deleted.Should().BeNull();
    }

    private Bolus StoredBolus(string legacyId)
    {
        var bolus = new Bolus { Id = Guid.NewGuid(), LegacyId = legacyId, Timestamp = DateTime.UtcNow };
        _bolusRepo.As<IV4Repository<Bolus>>()
            .Setup(r => r.GetByIdAsync(bolus.Id, It.IsAny<CancellationToken>())).ReturnsAsync(bolus);
        _decomposer
            .Setup(p => p.DeleteByLegacyIdAsync(legacyId, WriteOrigin.Live, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        return bolus;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteAsync_NamesTheRecordForUpstreamOnlyWhenItsOwnRowHoldsAnAcceptedSend(bool sent)
    {
        var bolus = StoredBolus("507f1f77bcf86cd799439011");
        _sentRecords
            .Setup(r => r.GetSentRowsAsync(
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { bolus.Id })), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sent ? new HashSet<Guid> { bolus.Id } : new HashSet<Guid>());

        var deleted = await _service.DeleteAsync(bolus.Id.ToString(), findUpstreamCopies: true);

        deleted!.UpstreamLegacyIds.Should().Equal(sent ? [bolus.LegacyId!] : []);
    }

    [Fact]
    public async Task DeleteAsync_ARecordWithAnEmptyLegacyId_IsNeverNamedForUpstream()
    {
        var bolus = StoredBolus("");
        _sentRecords
            .Setup(r => r.GetSentRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { bolus.Id });

        var deleted = await _service.DeleteAsync(bolus.Id.ToString(), findUpstreamCopies: true);

        deleted!.UpstreamLegacyIds.Should().BeEmpty();
        _sentRecords.Verify(r => r.GetSentRowsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 0), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_ARecordTheNightscoutConnectorPulled_IsNeverNamedForUpstream()
    {
        var bolus = StoredBolus("507f1f77bcf86cd799439011");
        bolus.DataSource = DataSources.NightscoutConnector;
        _sentRecords
            .Setup(r => r.GetSentRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { bolus.Id });

        var deleted = await _service.DeleteAsync(bolus.Id.ToString(), findUpstreamCopies: true);

        deleted!.UpstreamLegacyIds.Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteAsync_NotAskedForUpstreamCopies_NeverReadsWhetherARecordWasSent()
    {
        var bolus = StoredBolus("507f1f77bcf86cd799439011");

        var deleted = await _service.DeleteAsync(bolus.Id.ToString(), findUpstreamCopies: false);

        deleted!.UpstreamLegacyIds.Should().BeEmpty();
        _sentRecords.VerifyNoOtherCalls();
    }
}
