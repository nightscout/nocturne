using FluentAssertions;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

[Trait("Category", "Unit")]
public class AcknowledgementOriginTests
{
    private static readonly DateTime Opened = new(2026, 9, 3, 3, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Arrived = Opened.AddHours(1);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1800, 1800)]
    [InlineData(3600, 3600)]
    [InlineData(3601, 3600)]
    [InlineData(3900, 3600)]
    public void A_time_from_the_opening_to_the_arrival_is_kept_and_a_clock_a_little_ahead_reads_as_the_arrival(
        int givenSeconds, int keptSeconds)
    {
        new AcknowledgementOrigin("App", Opened.AddSeconds(givenSeconds)).CredibleGivenAt(Opened, Arrived)
            .Should().Be(Opened.AddSeconds(keptSeconds));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3901)]
    public void A_time_before_the_opening_or_in_the_future_is_not_kept(int givenSeconds)
    {
        new AcknowledgementOrigin("App", Opened.AddSeconds(givenSeconds)).CredibleGivenAt(Opened, Arrived).Should().BeNull();
    }

    [Fact]
    public void No_time_stays_no_time() =>
        new AcknowledgementOrigin("App", null).CredibleGivenAt(Opened, Arrived).Should().BeNull();

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(null, false)]
    public void ItIsGivenBeforeAnAlertThatOpenedLater(int? givenSeconds, bool before) =>
        new AcknowledgementOrigin("App", givenSeconds is { } seconds ? Opened.AddSeconds(seconds) : null)
            .GivenBefore(Opened).Should().Be(before);
}
