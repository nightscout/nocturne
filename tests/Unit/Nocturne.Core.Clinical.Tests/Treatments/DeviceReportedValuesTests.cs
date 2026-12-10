using Nocturne.Core.Clinical.Treatments;

namespace Nocturne.Core.Clinical.Tests.Treatments;

public class DeviceReportedValuesTests
{
    private const long Minute = 60 * 1000;
    private const long At = 1_705_312_800_000;

    [Theory]
    [InlineData(true, At + 5 * Minute)]
    [InlineData(false, At)]
    public void A_live_window_reaches_past_now_by_the_clock_skew_tolerance(bool live, long to) =>
        DeviceReportedValues.Window(At, live).Should().Be((At - 30 * Minute, to));
}
