using Nocturne.API.Services.Treatments;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Treatments;

[Trait("Category", "Unit")]
public class BolusCalculationProjectionTests
{
    [Theory]
    [InlineData("tconnectsync-connector", 3.14, 0.64, 0.64)]
    [InlineData("tconnectsync-connector", 2.5, -0.5, -0.5)]
    [InlineData("tconnectsync-connector", 2.0, 0.0, 0.0)]
    [InlineData("tconnectsync-connector", 3.14, null, null)]
    [InlineData("mylife-connector", 3.0, null, null)]
    [InlineData("nightscout-connector", 2.0, null, 2.0)]
    [InlineData(null, 2.0, null, 2.0)]
    [InlineData(null, null, null, null)]
    public void The_correction_v1_serves_is_the_correction_part_and_the_recommendation_only_of_an_uploaded_record_without_one(
        string? source, double? recommended, double? forCorrection, double? served) =>
        LegacyTreatmentTables.ProjectBolusCalculation(new BolusCalculation
        {
            Timestamp = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc),
            DataSource = source,
            InsulinRecommendation = recommended,
            InsulinRecommendationForCorrection = forCorrection,
        }).InsulinRecommendationForCorrection.Should().Be(served);
}
