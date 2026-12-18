using FluentAssertions;
using Nocturne.API.Helpers;
using Xunit;

namespace Nocturne.API.Tests.Helpers;

/// <summary>How a refusal quotes a value the client sent: bounded, and unable to split a log line.</summary>
[Trait("Category", "Unit")]
public class LogTextQuoteTests
{
    [Fact]
    public void AValueWithinTheBound_IsQuotedAsSent()
    {
        var value = new string('a', LogText.MaxQuotedLength);

        LogText.Quote(value).Should().Be(value);
    }

    [Theory]
    [InlineData(65)]
    [InlineData(5000)]
    public void AValueOverTheBound_IsCutToTheBoundEndingWithTheCutMarker(int length)
    {
        var quoted = LogText.Quote(new string('a', length));

        quoted.Should().HaveLength(LogText.MaxQuotedLength);
        quoted.Should().Be(new string('a', LogText.MaxQuotedLength - 3) + "...");
    }

    [Fact]
    public void ACutNeverSplitsASurrogatePair()
    {
        var value = new string('a', LogText.MaxQuotedLength - 4) + "\U0001F600" + new string('b', 10);

        var quoted = LogText.Quote(value);

        quoted.Should().Be(new string('a', LogText.MaxQuotedLength - 4) + "...");
        quoted.Should().NotContain("\uD83D");
    }

    [Theory]
    [InlineData("a\r\nb", "a  b")]
    [InlineData("a\nb", "a b")]
    [InlineData("a\tb", "a b")]
    [InlineData("a\u001b[31mb", "a [31mb")]
    [InlineData("a\u2028b\u2029c", "a b c")]
    [InlineData("a\u202eb", "a b")]
    public void ControlAndLineSeparatorCharacters_AreReplacedWithASpace(string value, string expected)
    {
        LogText.Quote(value).Should().Be(expected);
    }

    [Fact]
    public void ControlCharactersInTheCutValue_AreReplacedToo()
    {
        var quoted = LogText.Quote(new string('\n', 200));

        quoted.Should().Be(new string(' ', LogText.MaxQuotedLength - 3) + "...");
    }

    [Fact]
    public void Sanitize_CapsALongValueAtTwoHundredCharacters()
    {
        LogText.Sanitize(new string('a', 500)).Should().Be(new string('a', 200));
        LogText.Sanitize(new string('a', 200)).Should().Be(new string('a', 200));
        LogText.Sanitize("short").Should().Be("short");
    }

    [Fact]
    public void Sanitize_NeverSplitsASurrogatePairAtTheCap()
    {
        var value = new string('a', 199) + "\U0001F600" + "tail";

        var sanitized = LogText.Sanitize(value);

        sanitized.Should().Be(new string('a', 199));
    }

    [Fact]
    public void ANullValue_IsQuotedAsNone()
    {
        LogText.Quote(null).Should().Be("(none)");
    }

    [Fact]
    public void AnEmptyValue_IsQuotedAsEmpty()
    {
        LogText.Quote("").Should().BeEmpty();
    }

    [Fact]
    public void AListIsQuotedAsOneValue_SoItsLengthIsHeldHoweverManyValuesItHolds()
    {
        var quoted = LogText.QuoteList(Enumerable.Repeat("scope\nname", 100));

        quoted.Should().HaveLength(LogText.MaxQuotedLength);
        quoted.Should().StartWith("scope name, scope name").And.EndWith("...").And.NotContain("\n");
    }

    [Fact]
    public void AShortListIsJoinedWithCommas()
    {
        LogText.QuoteList(["a", "b"]).Should().Be("a, b");
    }
}
