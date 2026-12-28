using FluentAssertions;
using Nocturne.Core.Models.Queries;
using Xunit;

namespace Nocturne.Core.Models.Tests.Queries;

/// <summary>
/// <see cref="FindQuery.Refusal"/>: the finds Nightscout 15.0.9 answers with 400 or 500, and those it
/// answers with whatever matches.
/// </summary>
public class FindQueryRefusalTests
{
    [Theory]
    [InlineData("find[sgv][$foo]=1", "$foo")]
    [InlineData("{\"sgv\":{\"$foo\":1}}", "$foo")]
    [InlineData("find[$foo]=1", "$foo")]
    [InlineData("{\"$foo\":1}", "$foo")]
    [InlineData("find[$gte]=1", "$gte")]
    [InlineData("find[$nor][0][sgv]=1", "$nor")]
    [InlineData("find[sgv][$not][$gte]=1", "$not")]
    [InlineData("find[a][$elemMatch][b]=1", "$elemMatch")]
    [InlineData("find[sgv][$type]=2", "$type")]
    [InlineData("find[$and][0][sgv][$foo]=1", "$foo")]
    [InlineData("find[$or][0][sgv]=1&find[$or][1][sgv][$foo]=1", "$foo")]
    [InlineData("{\"$or\":[{\"sgv\":{\"$foo\":1}}]}", "$foo")]
    [InlineData("find[$and]=1", "$and")]
    [InlineData("find[$or][0]=1", "$or")]
    [InlineData("{\"$and\":{}}", "$and")]
    [InlineData("find[notes][$options]=i", "$options")]
    [InlineData("{\"notes\":{\"$options\":\"i\"}}", "$options")]
    [InlineData("find[notes][$regex]=(", "$regex")]
    public void AnOperatorThatIsNotSupported_IsNamed(string find, string named) =>
        FindQuery.Parse(find).Refusal("created_at").Should().Contain(named);

    [Theory]
    [InlineData("find[$where]=1")]
    [InlineData("find[sgv][$where]=1")]
    [InlineData("{\"$where\":\"1\"}")]
    [InlineData("find[$function][body]=1")]
    [InlineData("find[$accumulator][init]=1")]
    public void ServerSideJavascript_IsNamedAsSuch(string find) =>
        FindQuery.Parse(find).Refusal("created_at").Should().StartWith("Server-side JavaScript");

    [Theory]
    [InlineData("find[created_at][$gte]=junk", "junk")]
    [InlineData("find[created_at]=junk", "junk")]
    [InlineData("find[created_at][$in][]=2026-12-01&find[created_at][$in][]=junk", "junk")]
    [InlineData("{\"created_at\":{\"$gte\":\"junk\"}}", "junk")]
    [InlineData("{\"created_at\":{\"$nin\":[\"2026-12-01\",\"junk\"]}}", "junk")]
    public void ADateThatCannotBeRead_IsNamed(string find, string named) =>
        FindQuery.Parse(find).Refusal("created_at").Should().Be(
            $"Cannot parse {named} as a valid ISO-8601 date in created_at");

    [Theory]
    [InlineData(null)]
    [InlineData("count=3")]
    [InlineData("find[sgv]=100")]
    [InlineData("find[sgv][$gte]=100&find[sgv][$lt]=200")]
    [InlineData("find[eventType][$in][]=Note&find[eventType][$nin][]=Exercise")]
    [InlineData("find[notes][$regex]=^a&find[notes][$options]=i")]
    [InlineData("find[insulin][$exists]=true")]
    [InlineData("find[$and][0][sgv][$gte]=100&find[$or][0][type]=sgv")]
    [InlineData("{\"payload\":{\"$eq\":{\"$where\":\"literal\"}}}")]
    [InlineData("find[created_at][$gte]=2026-12-22T10:00:00 02:00")]
    [InlineData("find[created_at][$gte]=Tue Dec 22 2026 10:00:00 GMT%2B0100 (CET)")]
    [InlineData("find[_id][$in][0]=a&find[_id][$in][1]=b")]
    [InlineData("find[created_at][$gte]=1766570400000")]
    [InlineData("find[created_at][$gte]=1766570400000.5")]
    [InlineData("find[created_at][$gte]=")]
    [InlineData("find[created_at][$regex]=^2026")]
    [InlineData("find[created_at][$exists]=true")]
    [InlineData("find[dateString][$gte]=junk")]
    [InlineData("find[$or][0][created_at][$gte]=junk")]
    [InlineData("{\"created_at\":{}}")]
    public void AFindNightscoutAnswers_IsNotRefused(string? find) =>
        FindQuery.Parse(find).Refusal("created_at").Should().BeNull();

    [Fact]
    public void OnlyTheCollectionsOwnDateField_IsReadAsADate()
    {
        var find = FindQuery.Parse("find[date][$gte]=junk");

        find.Refusal("date").Should().NotBeNull();
        find.Refusal("created_at").Should().BeNull();
    }

    [Fact]
    public void ABareTreatmentRegexThatDoesNotCompile_IsRefusedWhereOneIsRead()
    {
        FindQuery.Parse("find[notes]=/(/", FindQuery.TreatmentBareRegexFields).Refusal("created_at").Should().Contain("notes");
        FindQuery.Parse("find[notes]=/(/").Refusal("created_at").Should().BeNull();
    }
}
