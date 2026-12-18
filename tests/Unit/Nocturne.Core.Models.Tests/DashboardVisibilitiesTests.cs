using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class DashboardVisibilitiesTests
{
    [Theory]
    [InlineData("off", DashboardVisibility.Off)]
    [InlineData("Off", DashboardVisibility.Off)]
    [InlineData("always", DashboardVisibility.Always)]
    [InlineData("ALWAYS", DashboardVisibility.Always)]
    [InlineData("info", DashboardVisibility.Info)]
    [InlineData("Warn", DashboardVisibility.Warn)]
    [InlineData("hAzArD", DashboardVisibility.Hazard)]
    [InlineData("urgent", DashboardVisibility.Urgent)]
    [InlineData("Urgent", DashboardVisibility.Urgent)]
    public void ANameInAnyCase_ReadsAsItsLevel(string value, DashboardVisibility expected)
    {
        DashboardVisibilities.TryRead(value, out var visibility).Should().BeTrue();
        visibility.Should().Be(expected);
        DashboardVisibilities.Read(value).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NullOrEmpty_ReadsAsAlways_AndIsRecognised(string? value)
    {
        DashboardVisibilities.TryRead(value, out var visibility).Should().BeTrue();
        visibility.Should().Be(DashboardVisibility.Always);
    }

    [Theory]
    [InlineData("critical")]
    [InlineData("1")]
    [InlineData(" warn")]
    public void UnknownText_IsNotRecognised_AndReadsAsAlways(string value)
    {
        DashboardVisibilities.TryRead(value, out _).Should().BeFalse();
        DashboardVisibilities.Read(value).Should().Be(DashboardVisibility.Always);
    }
}
