using System.Net;
using System.Text;
using FluentAssertions;
using Xunit;

namespace Nocturne.API.Tests.Integration.Infrastructure;

public class ParityDivergenceFieldTests
{
    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<bool> MatchesAsync(IEnumerable<string> ignored, string expected, string actual) =>
        (await new ResponseComparer(ComparisonOptions.Default.WithIgnoredPaths(ignored))
            .CompareAsync(Json(expected), Json(actual))).IsMatch;

    [Fact]
    public async Task AnIgnoredPath_HidesOnlyThatField()
    {
        var ignored = new[] { "Body.bwp.displayLine" };

        (await MatchesAsync(ignored, """{"bwp":{"displayLine":"a","bwp":1}}""", """{"bwp":{"bwp":1}}""")).Should().BeTrue();
        (await MatchesAsync(ignored, """{"bwp":{"displayLine":"a","bwp":1}}""", """{"bwp":{"displayLine":"b","bwp":2}}""")).Should().BeFalse();
    }

    [Fact]
    public async Task AnIgnoredPath_DoesNotHideTheSameNameElsewhere()
    {
        var ignored = new[] { "Body.bwp.displayLine" };

        (await MatchesAsync(ignored, """{"iob":{"displayLine":"IOB: 1U"}}""", """{"iob":{"displayLine":"IOB: 2U"}}""")).Should().BeFalse();
    }
}
