using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests.Authorization;

[Trait("Category", "Unit")]
public class OidcLoginNameTests
{
    [Theory]
    [InlineData("octocat", "Mona", "octocat")]
    [InlineData("", "Mona", "Mona")]
    [InlineData("  ", " Mona ", "Mona")]
    [InlineData(null, null, null)]
    [InlineData("​", null, null)]
    public void The_user_name_names_the_account_and_the_display_name_stands_in(
        string? preferredUsername, string? name, string? expected) =>
        OidcLoginName.From(preferredUsername, name).Should().Be(expected);

    [Fact]
    public void Characters_that_hide_or_reverse_text_are_dropped() =>
        OidcLoginName.From("oc‮to​cat\r\n", null).Should().Be("octocat");

    [Fact]
    public void A_name_longer_than_its_column_is_cut() =>
        OidcLoginName.From(new string('a', 300), null).Should().HaveLength(OidcLoginName.MaxLength);
}
