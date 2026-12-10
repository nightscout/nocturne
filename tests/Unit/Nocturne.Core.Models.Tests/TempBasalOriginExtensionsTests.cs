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
    [InlineData(TempBasalOrigin.ExtendedBolus, BasalDeliveryOrigin.Manual)]
    [InlineData(TempBasalOrigin.Superbolus, BasalDeliveryOrigin.Manual)]
    public void EveryOriginReadsAsTheDeliveryOriginItNames(TempBasalOrigin origin, BasalDeliveryOrigin expected) =>
        origin.ToDeliveryOrigin().Should().Be(expected);

    [Fact]
    public void EveryOriginIsMapped()
    {
        foreach (var origin in Enum.GetValues<TempBasalOrigin>())
            origin.Invoking(o => o.ToDeliveryOrigin()).Should().NotThrow(origin.ToString());
    }
}
