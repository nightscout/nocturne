using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class FoldedTextTests
{
    [Theory]
    [InlineData("a\nb", "a b")]
    [InlineData("a\r\nb", "a  b")]
    [InlineData("a\u001b[31mb", "a [31mb")]
    [InlineData("a\u202eb", "a b")]
    [InlineData("a\u2028b\u2029c", "a b c")]
    [InlineData("plain text", "plain text")]
    [InlineData("", "")]
    public void Fold_ReplacesEachUnsafeCharacterWithASpace(string text, string expected) =>
        FoldedText.Fold(text).Should().Be(expected);

    [Fact]
    public void Capped_CutsAtTheLengthAndThenFolds()
    {
        FoldedText.Capped("abc\ndef", 4).Should().Be("abc ");
        FoldedText.Capped("abc\ndef", 7).Should().Be("abc def");
        FoldedText.Capped("abc\ndef", 3).Should().Be("abc");
    }

    [Fact]
    public void Capped_NeverCutsInsideASurrogatePair()
    {
        FoldedText.Capped("ab\U0001F600c", 3).Should().Be("ab");
    }
}
