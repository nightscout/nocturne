using FluentAssertions;
using Nocturne.Connectors.Core.Utilities;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Utilities;

public class ReportedBasalRateTests
{
    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(0.8, 0.8)]
    [InlineData(null, null)]
    [InlineData(-0.1, null)]
    [InlineData(double.NaN, null)]
    [InlineData(double.PositiveInfinity, null)]
    [InlineData(double.NegativeInfinity, null)]
    public void Only_a_finite_rate_of_zero_or_more_is_known(double? reported, double? known) =>
        ReportedBasalRate.Known(reported).Should().Be(known);
}
