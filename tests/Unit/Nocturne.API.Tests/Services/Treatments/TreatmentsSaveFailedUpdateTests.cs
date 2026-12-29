using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>
/// A save whose update of a stored treatment fails answers a server error. Only a treatment that
/// is not stored falls through to the create, so a failed edit cannot insert a second copy.
/// </summary>
[Trait("Category", "Unit")]
public class TreatmentsSaveFailedUpdateTests
{
    private const string SentId = "69F15FD2-8075-4DEB-AEA3-4352F455840D";
    private const string StoredId = "69f15fd2-8075-4deb-aea3-4352f455840d";

    private readonly Mock<IV4ToLegacyProjectionService> _projection = new Mock<IV4ToLegacyProjectionService>().AnswersNoDuplicateGroups();
    private readonly Mock<IPerTreatmentDecomposer> _decomposer = new Mock<IPerTreatmentDecomposer>().AnswersBatchPerTreatment();
    private readonly Mock<IBolusRepository> _bolusRepo = new Mock<IBolusRepository>().HasNoTombstones<IBolusRepository, Bolus>();
    private readonly Mock<ICarbIntakeRepository> _carbIntakeRepo =
        new Mock<ICarbIntakeRepository>().HasNoTombstones<ICarbIntakeRepository, CarbIntake>();
    private readonly TreatmentsController _controller;

    public TreatmentsSaveFailedUpdateTests()
    {
        var store = new TreatmentReadService(
            _projection.Object,
            _decomposer.Object,
            TestLegacyRepositories.Of(
                tempBasals: new Mock<ITempBasalRepository>().HasNoTombstones<ITempBasalRepository, TempBasal>().Object,
                boluses: _bolusRepo.Object,
                carbIntakes: _carbIntakeRepo.Object,
                bgChecks: new Mock<IBGCheckRepository>().HasNoTombstones<IBGCheckRepository, BGCheck>().Object,
                notes: new Mock<INoteRepository>().HasNoTombstones<INoteRepository, Note>().Object,
                deviceEvents: new Mock<IDeviceEventRepository>().HasNoTombstones<IDeviceEventRepository, DeviceEvent>().Object,
                bolusCalculations: new Mock<IBolusCalculationRepository>().HasNoTombstones<IBolusCalculationRepository, BolusCalculation>().Object,
                profileActivations: new Mock<IProfileActivationRepository>().HasNoTombstones<IProfileActivationRepository, ProfileActivation>().Object),
            Mock.Of<IStateSpanService>(),
            new NothingSentRecords(),
            NullLogger<TreatmentReadService>.Instance);

        var service = new TreatmentService(
            store,
            _decomposer.Object,
            Mock.Of<ITreatmentCache>(),
            Mock.Of<IDataEventSink<Treatment>>(),
            NullLogger<TreatmentService>.Instance,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance));

        _controller = new TreatmentsController(
            service,
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            TimeProvider.System,
            NullLogger<TreatmentsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        _controller.HttpContext.SetGrantedScopes(Scope.Normalize([Scope.TreatmentsReadWrite, Scope.TherapyReadWrite]));

        _decomposer
            .Setup(d => d.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DecompositionResult());
        _projection
            .Setup(p => p.GetStateSpanTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
    }

    [Fact]
    public async Task Put_WhenUpdatingAStoredRecordFails_DoesNotCreate()
    {
        StoreCarb();
        FailFirstDecomposition();

        var save = () => _controller.SaveTreatments(Body());

        await save.Should().ThrowAsync<DbUpdateException>();
        VerifyDecomposedOnce();
    }

    [Fact]
    public async Task Put_WhenUpdatingAStoredStateSpanFails_DoesNotCreate()
    {
        StoreSpan();
        FailFirstDecomposition();

        var save = () => _controller.SaveTreatments(Body());

        await save.Should().ThrowAsync<DbUpdateException>();
        VerifyDecomposedOnce();
    }

    [Fact]
    public async Task PutById_WhenUpdatingAStoredRecordFails_TheExceptionEscapesAndNothingIsCreated()
    {
        StoreCarb();
        FailFirstDecomposition();

        await FluentActions.Awaiting(() =>
                _controller.UpdateTreatment(SentId, new Treatment { EventType = "Carb Correction", Carbs = 25 }))
            .Should().ThrowAsync<Exception>();
        VerifyDecomposedOnce();
    }

    [Fact]
    public async Task PutById_WhenUpdatingAStoredStateSpanFails_TheExceptionEscapesAndNothingIsCreated()
    {
        StoreSpan();
        FailFirstDecomposition();

        await FluentActions.Awaiting(() =>
                _controller.UpdateTreatment(SentId, new Treatment { EventType = "Temporary Override", Duration = 30 }))
            .Should().ThrowAsync<Exception>();
        VerifyDecomposedOnce();
    }

    [Fact]
    public async Task Put_WhenNothingIsStoredUnderTheId_CreatesIt()
    {
        var result = await _controller.SaveTreatments(Body());

        result.Result.Should().BeOfType<OkObjectResult>();
        VerifyDecomposedOnce();
    }

    [Fact]
    public async Task Put_WhenTheUpdateDropsAMealHalf_UpdatesItAndDoesNotCreate()
    {
        var bolus = new Bolus { Id = Guid.CreateVersion7(), LegacyId = StoredId };
        var carb = new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = StoredId };
        _bolusRepo.Setup(r => r.GetByLegacyIdAsync(StoredId, It.IsAny<CancellationToken>())).ReturnsAsync(bolus);
        _carbIntakeRepo.Setup(r => r.GetByLegacyIdAsync(StoredId, It.IsAny<CancellationToken>())).ReturnsAsync(carb);
        _projection
            .Setup(p => p.GetProjectedTreatmentsAtAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Treatment { Id = bolus.Id.ToString() }, new Treatment { Id = carb.Id.ToString() }]);
        _decomposer
            .Setup(d => d.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => _bolusRepo
                .Setup(r => r.GetByLegacyIdAsync(StoredId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((Bolus?)null))
            .ReturnsAsync(new DecompositionResult());

        var result = await _controller.SaveTreatments(Body());

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<Treatment>().Which.Id.Should().Be(carb.Id.ToString());
        VerifyDecomposedOnce();
    }

    [Fact]
    public async Task Put_WhenAWrittenTreatmentReadsBackAsNothing_Fails()
    {
        var carb = StoreCarb();
        _projection
            .SetupSequence(p => p.GetProjectedTreatmentsAtAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Treatment { Id = carb.Id.ToString() }])
            .ReturnsAsync([]);

        var save = () => _controller.SaveTreatments(Body());

        await save.Should().ThrowAsync<InvalidOperationException>();
        VerifyDecomposedOnce();
    }

    [Fact]
    public async Task Put_WhenAWrittenStateSpanReadsBackAsNothing_FailsAndDoesNotCreate()
    {
        _projection
            .SetupSequence(p => p.GetProjectedStateSpanTreatmentAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { Id = "span-1" })
            .ReturnsAsync((Treatment?)null);
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentAsync("span-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Treatment?)null);
        _projection
            .Setup(p => p.GetStateSpanTreatmentIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredId);

        var save = () => _controller.SaveTreatments(Body());

        await save.Should().ThrowAsync<InvalidOperationException>();
        VerifyDecomposedOnce();
    }

    private CarbIntake StoreCarb()
    {
        var carb = new CarbIntake { Id = Guid.CreateVersion7(), LegacyId = StoredId };
        _carbIntakeRepo
            .Setup(r => r.GetByLegacyIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(carb);
        _projection
            .Setup(p => p.GetProjectedTreatmentsAtAsync(It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Treatment { Id = carb.Id.ToString() }]);
        return carb;
    }

    private void StoreSpan()
    {
        _projection
            .Setup(p => p.GetProjectedStateSpanTreatmentAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Treatment { Id = "span-1" });
        _projection
            .Setup(p => p.GetStateSpanTreatmentIdAsync(StoredId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(StoredId);
    }

    private void FailFirstDecomposition() => _decomposer
        .SetupSequence(d => d.DecomposeAsync(It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
        .ThrowsAsync(new DbUpdateException("store down"))
        .ReturnsAsync(new DecompositionResult());

    private void VerifyDecomposedOnce() => _decomposer.Verify(d => d.DecomposeAsync(
        It.IsAny<Treatment>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);

    private static JsonElement Body() => JsonSerializer.SerializeToElement(new
    {
        _id = SentId,
        eventType = "Carb Correction",
        carbs = 25,
        created_at = "2026-09-30T01:45:00.000Z",
    });
}
