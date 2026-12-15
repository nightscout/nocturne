using Nocturne.API.Services.Identity;

namespace Nocturne.API.Tests.Services.Identity;

[Trait("Category", "Unit")]
public class UsernameRulesFirstFreeTests
{
    private static Task<string> FirstFreeAsync(string name, params string[] held) =>
        UsernameRules.FirstFreeAsync(name, candidate => Task.FromResult(held.Contains(candidate)));

    [Theory]
    [InlineData("Sam Smith", "sam-smith")]
    [InlineData("  SAM  ", "sam")]
    [InlineData("José", "jose")]
    [InlineData("Zoë Brontë", "zoe-bronte")]
    [InlineData("Sam  &  Alex", "sam-alex")]
    [InlineData("a - - b", "a-b")]
    [InlineData("--sam.smith__", "sam.smith")]
    [InlineData("Al", "al0")]
    [InlineData("A", "a00")]
    [InlineData("A!", "a00")]
    public async Task A_name_becomes_a_username_the_rules_accept(string name, string expected)
    {
        var username = await FirstFreeAsync(name);

        username.Should().Be(expected);
        UsernameRules.Refusal(username).Should().BeNull();
    }

    [Theory]
    [InlineData("!!!")]
    [InlineData("李小龙")]
    [InlineData("Ωμέγα")]
    [InlineData("...")]
    public async Task A_name_with_nothing_usable_becomes_member_and_four_random_characters(string name)
    {
        var username = await FirstFreeAsync(name);

        username.Should().MatchRegex("^member-[a-z0-9]{4}$");
        UsernameRules.Refusal(username).Should().BeNull();
    }

    [Fact]
    public async Task A_long_name_is_cut_to_the_longest_username_with_no_separator_left_at_the_end()
    {
        var username = await FirstFreeAsync(new string('a', 31) + "-bbbb");

        username.Should().Be(new string('a', 31));
    }

    [Fact]
    public async Task A_name_cut_to_the_limit_keeps_all_of_it()
    {
        var username = await FirstFreeAsync(new string('a', 40));

        username.Should().Be(new string('a', 32));
    }

    [Theory]
    [InlineData("admin", "admin-2")]
    [InlineData("System", "system-2")]
    public async Task A_reserved_name_takes_the_first_variant(string name, string expected)
    {
        (await FirstFreeAsync(name)).Should().Be(expected);
    }

    [Fact]
    public async Task A_held_name_takes_the_first_variant_no_member_holds()
    {
        (await FirstFreeAsync("Sam", "sam")).Should().Be("sam-2");
        (await FirstFreeAsync("Sam", "sam", "sam-2", "sam-3")).Should().Be("sam-4");
    }

    [Fact]
    public async Task A_variant_of_a_name_at_the_limit_is_cut_to_fit_the_limit()
    {
        var full = new string('a', 32);

        var username = await FirstFreeAsync(full, full);

        username.Should().Be(new string('a', 30) + "-2");
        UsernameRules.Refusal(username).Should().BeNull();
    }

    [Fact]
    public async Task A_variant_cut_at_a_separator_drops_it()
    {
        var name = new string('a', 29) + "-bb";

        var username = await FirstFreeAsync(name, name);

        username.Should().Be(new string('a', 29) + "-2");
    }

    [Fact]
    public async Task Only_candidates_the_rules_accept_are_asked_about()
    {
        var asked = new List<string>();

        await UsernameRules.FirstFreeAsync("admin", candidate =>
        {
            asked.Add(candidate);
            return Task.FromResult(false);
        });

        asked.Should().Equal("admin-2");
    }
}
