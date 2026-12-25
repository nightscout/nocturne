using FluentAssertions;
using Nocturne.Connectors.CareLink.Utilities;
using Xunit;

namespace Nocturne.Connectors.CareLink.Tests.Utilities;

public class CareLinkTimezoneResolverTests
{
    [Theory]
    [InlineData("Australian Western Standard Time", "Australia/Perth")]
    [InlineData("Australian Central Western Standard Time", "Australia/Eucla")]
    [InlineData("Australian Central Standard Time", "Australia/Adelaide")]
    [InlineData("Australian Eastern Standard Time", "Australia/Sydney")]
    public void ResolveIana_MapsCuratedWindowsDisplayName_ToIana(string displayName, string iana) =>
        CareLinkTimezoneResolver.ResolveIana(displayName).Should().Be(iana);

    [Fact]
    public void ResolveIana_ResolvesGenuineIanaZone()
    {
        CareLinkTimezoneResolver.ResolveIana("Australia/Perth")
            .Should().Be("Australia/Perth");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Totally Made Up Zone Name")]
    public void ResolveIana_ReturnsNull_ForBlankOrUnknown(string? input)
    {
        CareLinkTimezoneResolver.ResolveIana(input).Should().BeNull();
    }

    [Fact]
    public void ResolveIana_ReturnsNull_ForUtc_NeverSeedsUtc()
    {
        CareLinkTimezoneResolver.ResolveIana("UTC").Should().BeNull();
    }
}
