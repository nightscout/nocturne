using System.Net;
using System.Text;
using FluentAssertions;
using Xunit;

namespace Nocturne.API.Tests.Integration.Infrastructure;

public class ResponseComparerReloadLagToleranceTests
{
    private static readonly ResponseComparer Tolerant =
        new(ComparisonOptions.Default.WithReloadLagTolerance());

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<bool> MatchesAsync(ResponseComparer comparer, string expected, string actual) =>
        (await comparer.CompareAsync(Json(expected), Json(actual))).IsMatch;

    [Theory]
    [InlineData("""{"state":{"iob":3.89}}""", """{"state":{"iob":3.88}}""")]
    [InlineData("""{"bwp":{"displayLine":"BWP: -3.28U"}}""", """{"bwp":{"displayLine":"BWP: -3.27U"}}""")]
    [InlineData("""{"cob":{"cob":26.253333}}""", """{"cob":{"cob":26.243333}}""")]
    public async Task A_decaying_value_compares_exactly(string expected, string actual)
    {
        (await MatchesAsync(Tolerant, expected, actual)).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"cage":{"minFractions":4}}""", """{"cage":{"minFractions":"5"}}""")]
    [InlineData("""{"cage":{"minFractions":4}}""", """{"cage":{"minFractions":null}}""")]
    public async Task A_change_of_form_on_a_device_age_path_does_not_match(string expected, string actual)
    {
        (await MatchesAsync(Tolerant, expected, actual)).Should().BeFalse();
        (await MatchesAsync(Tolerant, actual, expected)).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"cage":{"minFractions":4}}""", """{"cage":{"minFractions":5}}""")]
    [InlineData("""{"iage":{"minFractions":0}}""", """{"iage":{"minFractions":1}}""")]
    [InlineData("""{"bage":{"minFractions":59}}""", """{"bage":{"minFractions":58}}""")]
    [InlineData("""{"sage":{"Sensor Start":{"minFractions":2}}}""", """{"sage":{"Sensor Start":{"minFractions":3}}}""")]
    [InlineData("""{"sage":{"Sensor Change":{"minFractions":2}}}""", """{"sage":{"Sensor Change":{"minFractions":3}}}""")]
    public async Task A_difference_of_one_minute_on_a_device_age_path_matches(string expected, string actual)
    {
        (await MatchesAsync(Tolerant, expected, actual)).Should().BeTrue();
        (await MatchesAsync(Tolerant, actual, expected)).Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"cage":{"minFractions":4}}""", """{"cage":{"minFractions":6}}""")]
    [InlineData("""{"iage":{"minFractions":0}}""", """{"iage":{"minFractions":2}}""")]
    [InlineData("""{"bage":{"minFractions":59}}""", """{"bage":{"minFractions":57}}""")]
    [InlineData("""{"sage":{"Sensor Start":{"minFractions":2}}}""", """{"sage":{"Sensor Start":{"minFractions":4}}}""")]
    public async Task A_difference_above_one_minute_on_a_device_age_path_does_not_match(string expected, string actual)
    {
        (await MatchesAsync(Tolerant, expected, actual)).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"cage":{"age":47}}""", """{"cage":{"age":48}}""")]
    [InlineData("""{"cage":{"hours":23}}""", """{"cage":{"hours":0}}""")]
    [InlineData("""{"sage":{"Sensor Start":{"age":120}}}""", """{"sage":{"Sensor Start":{"age":121}}}""")]
    [InlineData("""{"sage":{"Sensor Start":{"hours":0}}}""", """{"sage":{"Sensor Start":{"hours":1}}}""")]
    [InlineData("""{"iage":{"days":1}}""", """{"iage":{"days":2}}""")]
    [InlineData("""{"bage":{"display":"5d0h"}}""", """{"bage":{"display":"5d1h"}}""")]
    [InlineData("""{"cage":{"details":{"minFractions":4}}}""", """{"cage":{"details":{"minFractions":5}}}""")]
    public async Task A_difference_of_one_off_the_minute_paths_does_not_match(string expected, string actual)
    {
        (await MatchesAsync(Tolerant, expected, actual)).Should().BeFalse();
    }

    [Fact]
    public async Task A_difference_of_one_minute_in_a_multi_property_body_matches()
    {
        (await MatchesAsync(
            Tolerant,
            """{"cage":{"minFractions":4},"iage":{"minFractions":0},"sage":{"Sensor Start":{"minFractions":2}}}""",
            """{"cage":{"minFractions":5},"iage":{"minFractions":1},"sage":{"Sensor Start":{"minFractions":3}}}""")).Should().BeTrue();
    }

    [Fact]
    public async Task Options_without_the_tolerance_compare_every_path_exactly()
    {
        var exact = new ResponseComparer(ComparisonOptions.Default);

        (await MatchesAsync(exact, """{"cage":{"minFractions":4}}""", """{"cage":{"minFractions":5}}""")).Should().BeFalse();
    }

    [Fact]
    public async Task The_tolerance_survives_the_options_copies_the_tests_chain()
    {
        var chained = new ResponseComparer(
            ComparisonOptions.Default.WithReloadLagTolerance().WithIgnoredFields("serverTime").WithPresenceOnlyFields("activity"));

        (await MatchesAsync(chained, """{"cage":{"minFractions":4}}""", """{"cage":{"minFractions":5}}""")).Should().BeTrue();
    }
}
