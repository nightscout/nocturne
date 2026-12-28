using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Validators.V4;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

public class TrackerInstanceDatesTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(1899, false)]
    [InlineData(1900, true)]
    [InlineData(2099, true)]
    [InlineData(2200, true)]
    [InlineData(9999, false)]
    public void A_runs_dates_are_from_1900_to_2200(int year, bool accepted)
    {
        var date = new DateTime(year, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var start = new StartTrackerInstanceRequestValidator();

        start.Validate(new StartTrackerInstanceRequest { StartedAt = date }).IsValid.Should().Be(accepted);
        start.Validate(new StartTrackerInstanceRequest { ScheduledAt = date }).IsValid.Should().Be(accepted);
        new CompleteTrackerInstanceRequestValidator().Validate(new CompleteTrackerInstanceRequest { CompletedAt = date })
            .IsValid.Should().Be(accepted);
        new CorrectTrackerInstanceRequestValidator().Validate(new CorrectTrackerInstanceRequest { CompletedAt = date })
            .IsValid.Should().Be(accepted);
    }

    [Fact]
    public void A_run_with_no_date_of_its_own_is_accepted()
    {
        new StartTrackerInstanceRequestValidator().Validate(new StartTrackerInstanceRequest()).IsValid.Should().BeTrue();
        new CompleteTrackerInstanceRequestValidator().Validate(new CompleteTrackerInstanceRequest()).IsValid.Should().BeTrue();
        new CorrectTrackerInstanceRequestValidator().Validate(new CorrectTrackerInstanceRequest()).IsValid.Should().BeTrue();
    }
}
