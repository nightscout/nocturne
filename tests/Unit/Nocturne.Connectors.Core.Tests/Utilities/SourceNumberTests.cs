using System.Globalization;
using FluentAssertions;
using Nocturne.Connectors.Core.Utilities;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Utilities;

[Trait("Category", "Unit")]
public class SourceNumberTests
{
    [Theory]
    [InlineData("0,8", 0.8)]
    [InlineData("12,5", 12.5)]
    [InlineData("1.5", 1.5)]
    [InlineData("-0,5", -0.5)]
    [InlineData("1,234", 1.234)]
    [InlineData("1.234", 1.234)]
    [InlineData(" 7 ", 7)]
    [InlineData("1,5e1", 15)]
    [InlineData("0", 0)]
    public void ACommaOrAPointIsTheDecimalSeparator(string text, double expected)
    {
        SourceNumber.TryParse(text, out var value).Should().BeTrue();

        value.Should().Be(expected);
    }

    [Theory]
    [InlineData("1.234,5")]
    [InlineData("1,234.5")]
    [InlineData("1,2,3")]
    [InlineData("1.2.3")]
    [InlineData("LOW")]
    [InlineData("(5)")]
    [InlineData("¤5")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e999")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void ATextThatIsNoOneNumberIsRefused(string? text)
    {
        SourceNumber.TryParse(text, out var value).Should().BeFalse();

        value.Should().Be(0);
    }

    [Theory]
    [InlineData("5.5")]
    [InlineData("5,5")]
    public void TheMachinesCultureDoesNotMatter(string text)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            SourceNumber.TryParse(text, out var value).Should().BeTrue();
            value.Should().Be(5.5);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
