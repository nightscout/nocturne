using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Helpers;
using Xunit;

namespace Nocturne.API.Tests.Helpers;

[Trait("Category", "Unit")]
public class LegacyFindQueryStringTests
{
    [Theory]
    [InlineData("?find[type]=sgv&count=5", "find[type]=sgv&count=5")]
    [InlineData("?find%5Btype%5D=sgv", "find%5Btype%5D=sgv")]
    [InlineData("?find%5btype%5d=sgv", "find%5btype%5d=sgv")]
    public void Resolve_BracketedFind_ReturnsTheQueryString(string queryString, string expected)
    {
        LegacyFindQueryString.Resolve(Request(queryString), boundFind: null).Should().Be(expected);
    }

    [Theory]
    [InlineData("", null, null)]
    [InlineData("?count=5", null, null)]
    [InlineData("?count=5", "", null)]
    [InlineData("?find={\"type\":\"sgv\"}", "{\"type\":\"sgv\"}", "{\"type\":\"sgv\"}")]
    public void Resolve_NoBracketedFind_ReturnsTheBoundFind(string queryString, string? bound, string? expected)
    {
        LegacyFindQueryString.Resolve(Request(queryString), bound).Should().Be(expected);
    }

    [Fact]
    public void Resolve_NoRequest_ReturnsTheBoundFind()
    {
        LegacyFindQueryString.Resolve(null, "{}").Should().Be("{}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("%7B%7D")]
    [InlineData("count=5&token=x")]
    [InlineData("{\"type\":")]
    public void HasConditions_NoConditions_IsFalse(string? find)
    {
        LegacyFindQueryString.HasConditions(find).Should().BeFalse();
    }

    [Theory]
    [InlineData("find[type]=sgv")]
    [InlineData("find%5Btype%5D=sgv&token=x")]
    [InlineData("{\"type\":\"sgv\"}")]
    [InlineData("{\"date\":{\"$gte\":1704067200000}}")]
    public void HasConditions_AnyCondition_IsTrue(string find)
    {
        LegacyFindQueryString.HasConditions(find).Should().BeTrue();
    }

    [Theory]
    [InlineData(10, 10, null)]
    [InlineData(11, 10, "[10]")]
    [InlineData(12, 10, "[10][11]")]
    [InlineData(4_000, 10, null)]
    public void ToObject_NestsAKeyToTheDeepestLevel_AndKeepsTheRestAsOneName(int segments, int nested, string? rest)
    {
        var key = "find" + string.Concat(Enumerable.Range(0, segments).Select(i => $"[f{i}]"));

        object node = LegacyFindQueryString.ToObject([new(key, "1")])["find"];

        for (var i = 0; i < nested; i++)
            node = node.Should().BeOfType<Dictionary<string, object>>().Which.Should().ContainKey($"f{i}").WhoseValue;
        if (segments == nested)
            node.Should().Be("1");
        else
            node.Should().BeOfType<Dictionary<string, object>>().Which.Keys.Should().ContainSingle()
                .Which.Should().StartWith(rest?.Replace("[", "[f") ?? "[f10][f11]");
    }

    private static HttpRequest Request(string queryString)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString(queryString.Length == 0 ? null : queryString);
        return context.Request;
    }
}
