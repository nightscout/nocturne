using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Legacy;
using Xunit;

namespace Nocturne.API.Tests.Services.Legacy;

/// <summary>
/// The strings <see cref="DocumentProcessingService.SanitizeHtml"/> keeps and rewrites, against what
/// Nightscout 15.0.9's purifier (sanitize-html 2.17.5, <c>disallowedTagsMode: 'discard'</c>) answers.
/// </summary>
[Trait("Category", "Unit")]
public class SanitizerRuleTests
{
    private static readonly DocumentProcessingService Processing =
        new(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance);

    [Theory]
    [InlineData("<font>hello</font> world", "hello world")]
    [InlineData("Error: <NSError 0x1> pump timeout", "Error:  pump timeout")]
    [InlineData("<script>alert(1)</script>x", "x")]
    [InlineData("a<style>p{}</style>b", "ab")]
    [InlineData("a<textarea>t</textarea>b", "ab")]
    [InlineData("a<select><option>o</option></select>b", "ab")]
    [InlineData("a<xmp><b>x</b></xmp>b", "ab")]
    [InlineData("<a href=\"javascript:x\" onclick=\"y\">l</a>", "<a>l</a>")]
    [InlineData("<b onclick=\"y\">x</b>", "<b>x</b>")]
    [InlineData("<a title=\"t\" href=\"https://e.com\">l</a>", "<a href=\"https://e.com\">l</a>")]
    [InlineData("<div class=\"c\" style=\"color:red\">d</div>", "<div>d</div>")]
    [InlineData("<a href=\"mailto:a@b.c\">m</a><a href=\"tel:1\">t</a><a href=\"ftp://x/y\">f</a><a href=\"data:text/html,x\">d</a>", "<a href=\"mailto:a@b.c\">m</a><a href=\"tel:1\">t</a><a href=\"ftp://x/y\">f</a><a>d</a>")]
    public void A_markup_string_is_rewritten_as_sanitize_html_rewrites_it(string text, string expected) =>
        Processing.SanitizeHtml(text).Should().Be(expected);

    [Theory]
    [InlineData("<h1>Title</h1>")]
    [InlineData("<table><tbody><tr><td>1</td></tr></tbody></table>")]
    [InlineData("<a href=\"//e.com/x\" target=\"_blank\">l</a>")]
    [InlineData("a <b>b</b> &lt;i&gt;")]
    [InlineData("<p>x<br>y</p>")]
    public void A_string_whose_markup_the_allow_list_keeps_is_kept_as_sent(string text) =>
        Processing.SanitizeHtml(text).Should().Be(text);

    public static TheoryData<string> AllowedTagSnippets()
    {
        var data = new TheoryData<string>();
        var plain = new[]
        {
            "address", "article", "aside", "footer", "header", "h1", "h2", "h3", "h4", "h5", "h6", "hgroup", "main", "nav",
            "section", "blockquote", "div", "figcaption", "figure", "menu", "p", "pre", "a", "abbr", "b", "bdi", "bdo", "cite",
            "code", "data", "dfn", "em", "i", "kbd", "mark", "q", "s", "samp", "small", "span", "strong", "sub", "sup", "time",
            "u", "var", "ruby",
        };
        foreach (var tag in plain)
            data.Add($"<{tag}>x</{tag}>");
        foreach (var tag in new[] { "hr", "br", "wbr" })
            data.Add($"a<{tag}>b");
        data.Add("<ul><li>x</li></ul>");
        data.Add("<ol><li>x</li></ol>");
        data.Add("<dl><dt>x</dt><dd>y</dd></dl>");
        data.Add("<ruby>a<rp>(</rp><rt>b</rt><rp>)</rp></ruby>");
        data.Add("<ruby><rb>a</rb><rt>b</rt><rtc>c</rtc></ruby>");
        data.Add("<table><caption>c</caption><colgroup><col></colgroup><thead><tr><th>h</th></tr></thead><tbody><tr><td>d</td></tr></tbody><tfoot><tr><td>f</td></tr></tfoot></table>");
        data.Add("<img src=\"https://e.com/a.png\" srcset=\"https://e.com/b.png 2x\" alt=\"a\" title=\"t\" width=\"1\" height=\"2\" loading=\"lazy\">");
        data.Add("<a href=\"https://e.com\" name=\"n\" target=\"_blank\">l</a>");
        data.Add("<a href=\"http://e.com\">h</a><a href=\"https://e.com\">h</a><a href=\"ftp://e.com\">f</a><a href=\"mailto:a@b.c\">m</a><a href=\"tel:1\">t</a>");
        return data;
    }

    [Theory]
    [MemberData(nameof(AllowedTagSnippets))]
    public void Every_tag_attribute_and_scheme_sanitize_html_allows_is_kept(string html) =>
        Processing.SanitizeHtml(html + " <font>f</font>").Should().Be(html + " f");

    [Theory]
    [InlineData("<b title=\"t\" alt=\"a\" href=\"https://e.com\" src=\"x\">x</b>", "<b>x</b>")]
    [InlineData("<a title=\"t\" alt=\"a\" src=\"x\" href=\"https://e.com\">x</a>", "<a href=\"https://e.com\">x</a>")]
    [InlineData("<img href=\"https://e.com\" name=\"n\" target=\"_blank\" src=\"https://e.com/a.png\">", "<img src=\"https://e.com/a.png\">")]
    public void An_attribute_is_kept_only_on_the_tags_the_allow_list_names_it_for(string html, string expected) =>
        Processing.SanitizeHtml(html).Should().Be(expected);

    [Fact]
    public void An_image_keeps_only_the_attributes_and_url_schemes_the_allow_list_names()
    {
        var clean = Processing.SanitizeHtml("<img src=\"https://e.com/a.png\" onerror=\"x\" alt=\"\" srcset=\"javascript:x 1x\" class=\"c\"><img src=\"javascript:x\">");

        clean.Should().NotContain("onerror").And.NotContain("javascript:").And.NotContain("class");
        clean.Should().Contain("src=\"https://e.com/a.png\"").And.Contain("alt=\"\"");
    }

    [Theory]
    [InlineData("Tom &amp Jerry <b>x</b>")]
    [InlineData("x &copy y <i>z</i>")]
    [InlineData("ok &check; <b>x</b>")]
    [InlineData("1 &lt 2 <u>x</u>")]
    [InlineData("&#65;&#x42 <b>x</b>")]
    [InlineData("&#128; <b>x</b>")]
    [InlineData("Temp &#150; <b>high</b>")]
    public void A_string_whose_references_decode_the_same_after_sanitizing_is_kept_as_sent(string text) =>
        Processing.SanitizeHtml(text).Should().Be(text);

    [Theory]
    [InlineData("&amp;", "&")]
    [InlineData("&amp", "&")]
    [InlineData("&copy y", "\u00a9 y")]
    [InlineData("&check;", "\u2713")]
    [InlineData("&notit;", "\u00acit;")]
    [InlineData("&#65;", "A")]
    [InlineData("&#x41", "A")]
    [InlineData("&#0;", "\ufffd")]
    [InlineData("&#xD800;", "\ufffd")]
    [InlineData("&#99999999;", "\ufffd")]
    [InlineData("&;", "&;")]
    [InlineData("&#;", "&#;")]
    [InlineData("&nosuchentity;", "&nosuchentity;")]
    [InlineData("a & b", "a & b")]
    [InlineData("&#x", "&#x")]
    [InlineData("&", "&")]
    [InlineData("a&", "a&")]
    [InlineData("&#", "&#")]
    [InlineData("&#12ab", "\u000cab")]
    [InlineData("&#x10FFFF;", "\udbff\udfff")]
    [InlineData("&#xDFFF;", "\ufffd")]
    [InlineData("&#128;", "\u20ac")]
    [InlineData("&#x9F;", "\u0178")]
    [InlineData("&#x81;", "\u0081")]
    public void A_reference_decodes_as_the_entities_package_decodes_it(string text, string expected) =>
        HtmlEntityDecoder.Decode(text).Should().Be(expected);
}
