using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

[Trait("Category", "Unit")]
public class BolusCalculationMapperTests
{
    [Fact]
    public void TheRecommendationAndItsPartsAreKeptApart_OnACreateAndOnAnUpdate()
    {
        var calculation = new BolusCalculation
        {
            Timestamp = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc),
            InsulinRecommendation = 3.14,
            InsulinRecommendationForCarbs = 2.5,
            InsulinRecommendationForCorrection = 0.64,
        };
        var updated = new BolusCalculationEntity();
        BolusCalculationMapper.UpdateEntity(updated, calculation);

        foreach (var entity in new[] { BolusCalculationMapper.ToEntity(calculation), updated })
        {
            var read = BolusCalculationMapper.ToDomainModel(entity);
            (read.InsulinRecommendation, read.InsulinRecommendationForCarbs, read.InsulinRecommendationForCorrection)
                .Should().Be((3.14, 2.5, 0.64));
        }
    }
}
