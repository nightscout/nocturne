using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class ColumnTextTests
{
    private const string Emoji = "\U0001F600";

    [Fact]
    public void A_cut_whose_last_kept_character_is_a_high_surrogate_drops_the_whole_pair()
    {
        var text = new string('a', 9) + Emoji + "tail";

        ColumnText.Cut(text, 10).Should().Be(new string('a', 9) + "...");
    }

    [Fact]
    public void A_cut_after_a_whole_pair_keeps_it()
    {
        var text = new string('a', 8) + Emoji + "tail";

        ColumnText.Cut(text, 10).Should().Be(new string('a', 8) + Emoji + "...");
    }

    [Fact]
    public void Text_that_fits_is_not_marked() => ColumnText.Cut("short" + Emoji, 7).Should().Be("short" + Emoji);
}
