using FluentAssertions;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>The percentage every reader scales by, from <see cref="CircadianAdjustment"/>.</summary>
public sealed class CircadianAdjustmentTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-10)]
    public void AStoredPercentageAtOrBelowZero_Reads100(int stored) =>
        CircadianAdjustment.Of(new ProfileActivation { Percentage = stored }).Percentage.Should().Be(100);

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.5)]
    [InlineData(double.NaN)]
    public void APercentageThatIsNotPositive_Reads100(double percentage) =>
        new CircadianAdjustment(percentage, 0).Percentage.Should().Be(100);

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(250)]
    public void APositivePercentage_IsReadAsStored(int stored) =>
        CircadianAdjustment.Of(new ProfileActivation { Percentage = stored }).Percentage.Should().Be(stored);

    [Fact]
    public void ThePercentageJustAboveZero_IsReadAsGiven() =>
        new CircadianAdjustment(0.5, 0).Percentage.Should().Be(0.5);

    [Fact]
    public void AStoredPercentageAtOrBelowZero_KeepsTheTimeshift() =>
        CircadianAdjustment.Of(new ProfileActivation { Percentage = 0, TimeshiftMs = 2 * 3_600_000 })
            .Should().Be(new CircadianAdjustment(100, 2 * 3_600_000));

    [Fact]
    public void TheTimeshift_IsReadWithinOneDay() =>
        CircadianAdjustment.Of(new ProfileActivation { Percentage = 80, TimeshiftMs = 26 * 3_600_000 })
            .TimeshiftMs.Should().Be(2 * 3_600_000);
}
