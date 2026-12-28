using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class TempBasalOriginExtensionsTests
{
    [Theory]
    [InlineData(TempBasalOrigin.Algorithm, BasalDeliveryOrigin.Algorithm)]
    [InlineData(TempBasalOrigin.Scheduled, BasalDeliveryOrigin.Scheduled)]
    [InlineData(TempBasalOrigin.Manual, BasalDeliveryOrigin.Manual)]
    [InlineData(TempBasalOrigin.Suspended, BasalDeliveryOrigin.Suspended)]
    [InlineData(TempBasalOrigin.Inferred, BasalDeliveryOrigin.Inferred)]
    [InlineData(TempBasalOrigin.ExtendedBolus, BasalDeliveryOrigin.ExtendedBolus)]
    [InlineData(TempBasalOrigin.Superbolus, BasalDeliveryOrigin.Manual)]
    public void EveryOriginReadsAsTheDeliveryOriginItNames(TempBasalOrigin origin, BasalDeliveryOrigin expected) =>
        origin.ToDeliveryOrigin().Should().Be(expected);

    [Fact]
    public void EveryOriginIsMapped()
    {
        foreach (var origin in Enum.GetValues<TempBasalOrigin>())
            origin.Invoking(o => o.ToDeliveryOrigin()).Should().NotThrow(origin.ToString());
    }

    [Theory]
    [InlineData(TempBasalOrigin.Suspended, null, 0.0)]
    [InlineData(TempBasalOrigin.Suspended, 0.8, 0.0)]
    [InlineData(TempBasalOrigin.Manual, null, null)]
    [InlineData(TempBasalOrigin.Manual, 0.8, 0.8)]
    [InlineData(TempBasalOrigin.Algorithm, 0.0, 0.0)]
    [InlineData(TempBasalOrigin.Algorithm, 1e300, null)]
    [InlineData(TempBasalOrigin.Suspended, 1e300, 0.0)]
    public void ASuspendedTempBasalDeliveredNothingAndAnyOtherItsRate(TempBasalOrigin origin, double? rate, double? expected) =>
        new TempBasal { Origin = origin, Rate = rate }.DeliveredRate().Should().Be(expected);
}
