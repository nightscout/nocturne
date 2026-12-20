using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

[Trait("Category", "Unit")]
public class OidcAccountNameTests
{
    private static string? Login(string text) => OidcAccountName.From(text, null)?.LoginName;

    [Theory]
    [InlineData("octocat", "Mona")]
    [InlineData(" octocat ", null)]
    public void A_user_name_is_the_login_and_the_display_name_is_left_out(string preferredUsername, string? name) =>
        OidcAccountName.From(preferredUsername, name).Should().Be(new OidcAccountName("octocat", null));

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("\u200B")]
    public void A_display_name_alone_is_never_the_login(string? preferredUsername) =>
        OidcAccountName.From(preferredUsername, " Mona ").Should().Be(new OidcAccountName(null, "Mona"));

    [Theory]
    [InlineData(null, null)]
    [InlineData("\u3164", "\u2028")]
    [InlineData("\u0301", "\u200D")]
    public void No_visible_text_is_no_name(string? preferredUsername, string? name) =>
        OidcAccountName.From(preferredUsername, name).Should().BeNull();

    [Theory]
    [InlineData("octo\u202Ecat")] // right-to-left override
    [InlineData("octo\u200Bcat")] // zero-width space
    [InlineData("octo\u200Dcat")] // joiner between letters that do not join
    [InlineData("octo\u00ADcat")] // soft hyphen
    [InlineData("octo\u2028cat")] // line separator
    [InlineData("octo\u2029cat")] // paragraph separator
    [InlineData("octo\r\ncat")]
    [InlineData("octo\u3164cat")] // Hangul filler
    [InlineData("octo\uFFA0cat")] // half-width Hangul filler
    [InlineData("octo\u115F\u1160cat")] // Hangul jamo fillers
    [InlineData("octo\u2800cat")] // blank Braille pattern
    [InlineData("octo\u034Fcat")] // grapheme joiner
    [InlineData("octo\uFE0Fcat")] // variation selector
    [InlineData("octo\U000E0101cat")] // supplementary variation selector
    [InlineData("octo\U000E0063cat")] // tag letter
    [InlineData("octo\uE000cat")] // private use
    public void Characters_that_hide_or_reorder_text_are_dropped(string text) => Login(text).Should().Be("octocat");

    [Theory]
    [InlineData("octo\u0301\u0301\u0301\u0301\u0301\u0301cat", "octocat")]
    [InlineData("octo\u0300\u0301\u0302\u0303\u0304\u0305\u0306cat", "octocat")]
    [InlineData("octo\u0301\u0301cat", "octocat")]
    [InlineData("octo\u20DD\u20DD\u20DDcat", "octocat")]
    [InlineData("\u00E9\u0301\u0301\u0301", "\u00E9")]
    [InlineData("\u0301\u0302octocat", "octocat")]
    [InlineData("octo \u0301cat", "octo cat")]
    public void Marks_piled_on_one_letter_are_dropped(string text, string expected) => Login(text).Should().Be(expected);

    [Fact]
    public void Half_of_a_surrogate_pair_is_dropped() => Login("octo" + (char)0xD800 + "cat").Should().Be("octocat");

    [Fact]
    public void A_run_of_spaces_is_one_space() => Login("  Mona\u2003\u00A0   Lisa  ").Should().Be("Mona Lisa");

    [Theory]
    [InlineData("Nguy\u1EC5n Th\u1ECB \u00C1nh")] // Vietnamese
    [InlineData("Nguye\u0302\u0303n Thi\u0323 A\u0301nh")] // Vietnamese, decomposed
    [InlineData("Zo\u00EB Bj\u00F6rk-O\u2019Brien")]
    [InlineData("\u1FA7\u03B4\u03AE")] // Greek with three marks in one letter
    [InlineData("\u0E17\u0E35\u0E48\u0E23\u0E31\u0E01")] // Thai, a vowel and a tone on one letter
    [InlineData("\u0915\u094D\u0937\u093F\u0924\u093F\u091C")] // Hindi
    [InlineData("\u0939\u0930\u094D\u200D\u0937")] // Hindi with a joiner
    [InlineData("\u0DC1\u0DCA\u200D\u0DBB\u0DD3\u0DB8\u0DAD\u0DCA")] // Sinhala with a joiner
    [InlineData("\u0639\u0644\u06CC\u200C\u0631\u0636\u0627")] // Persian with a non-joiner
    [InlineData("\u0645\u064F\u062D\u064E\u0645\u0651\u064E\u062F")] // Arabic with vowel marks
    [InlineData("\u05E9\u05C1\u05B8\u05DC\u05D5\u05B9\u05DD")] // Hebrew with points
    [InlineData("\uAE40\uBBFC\uC9C0")] // Korean
    [InlineData("\u8FBB\U000E0100\u5C71")] // Japanese with a chosen letter shape
    [InlineData("\uFA19\u4EE3")] // Japanese compatibility ideograph
    [InlineData("\u100A\u103E\u102D\u102F\u1037")] // Burmese, four marks on one letter
    [InlineData("\u0F56\u0F66\u0F92\u0FB2\u0F74\u0F56\u0F66")] // Tibetan stack
    [InlineData("\u182A\u180B\u1820")] // Mongolian with a chosen letter shape
    public void A_real_name_in_any_script_is_kept_as_it_is(string name) =>
        OidcAccountName.From(null, name).Should().Be(new OidcAccountName(null, name));

    [Fact]
    public void A_joiner_is_kept_once_and_only_between_two_letters() =>
        Login("\u200C\u0639\u200C\u200C\u200C\u0631\u200C").Should().Be("\u0639\u200C\u0631");

    [Fact]
    public void A_name_longer_than_its_column_is_cut() =>
        Login(new string('a', 300)).Should().HaveLength(OidcAccountName.MaxLength);
}
