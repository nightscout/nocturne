using Nocturne.API.Controllers.V4.Devices;
using Nocturne.API.Validators.V4;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

public class SitePlacementDatesTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(1899, false)]
    [InlineData(1900, true)]
    [InlineData(2200, true)]
    [InlineData(9999, false)]
    public void A_sites_dates_are_from_1900_to_2200(int year, bool accepted)
    {
        var date = new DateTimeOffset(year, 6, 1, 0, 0, 0, TimeSpan.Zero);

        new CreateSitePlacementRequestValidator().Validate(new CreateSitePlacementRequest { PlacedAt = date }).IsValid.Should().Be(accepted);
        new CreateSitePlacementRequestValidator().Validate(new CreateSitePlacementRequest { RemovedAt = date }).IsValid.Should().Be(accepted);
        new UpdateSitePlacementRequestValidator().Validate(new UpdateSitePlacementRequest { PlacedAt = date }).IsValid.Should().Be(accepted);
        new UpdateSitePlacementRequestValidator().Validate(new UpdateSitePlacementRequest { RemovedAt = date }).IsValid.Should().Be(accepted);
    }
}
