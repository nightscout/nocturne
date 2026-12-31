using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;
using Moq;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>The repositories of the treatment tables, each a loose double unless a test names it.</summary>
internal static class TestLegacyRepositories
{
    public static LegacyTreatmentRepositories Of(
        IBolusRepository? boluses = null,
        ICarbIntakeRepository? carbIntakes = null,
        IBGCheckRepository? bgChecks = null,
        INoteRepository? notes = null,
        IDeviceEventRepository? deviceEvents = null,
        ITempBasalRepository? tempBasals = null,
        IBolusCalculationRepository? bolusCalculations = null,
        IProfileActivationRepository? profileActivations = null,
        ISitePlacementRepository? sitePlacements = null,
        ICategoryReadContext? reader = null) =>
        new(
            boluses ?? Mock.Of<IBolusRepository>(),
            carbIntakes ?? Mock.Of<ICarbIntakeRepository>(),
            bgChecks ?? Mock.Of<IBGCheckRepository>(),
            notes ?? Mock.Of<INoteRepository>(),
            deviceEvents ?? Mock.Of<IDeviceEventRepository>(),
            tempBasals ?? Mock.Of<ITempBasalRepository>(),
            bolusCalculations ?? Mock.Of<IBolusCalculationRepository>(),
            profileActivations ?? Mock.Of<IProfileActivationRepository>(),
            sitePlacements ?? NoSitePlacements(),
            reader ?? new CategoryReadContext());

    private static ISitePlacementRepository NoSitePlacements()
    {
        var placements = new Mock<ISitePlacementRepository>();
        placements
            .Setup(r => r.GetLiveByDeviceEventIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        return placements.Object;
    }
}
