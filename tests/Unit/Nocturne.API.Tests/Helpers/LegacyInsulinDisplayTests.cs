using Nocturne.API.Helpers;

namespace Nocturne.API.Tests.Helpers;

[Parity("sandbox.js")]
public class LegacyInsulinDisplayTests
{
    [Theory]
    [InlineData(-3.2710000000000004, "-3.28")]
    [InlineData(-3.2700000000000005, "-3.27")]
    [InlineData(-3.271, "-3.28")]
    [InlineData(1.239, "1.23")]
    [InlineData(0.29, "0.29")]
    [InlineData(2.5, "2.50")]
    [InlineData(0, "0")]
    [InlineData(-0.001, "-0.01")]
    public void Format_FloorsToTheHundredthTowardNegativeInfinity(double insulin, string expected) =>
        LegacyInsulinDisplay.Format(insulin).Should().Be(expected);
}
