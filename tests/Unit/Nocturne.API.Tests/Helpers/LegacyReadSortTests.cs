using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Helpers;
using Nocturne.Core.Contracts;
using Xunit;

namespace Nocturne.API.Tests.Helpers;

[Trait("Category", "Unit")]
public class LegacyReadSortTests
{
    [Theory]
    [InlineData("", "treatments", ReadSortField.Time, true)]
    [InlineData("?sort[created_at]=", "treatments", ReadSortField.Time, true)]
    [InlineData("?sort$desc=eventType", "treatments", ReadSortField.Time, true)]
    [InlineData("?sort[created_at]=1", "treatments", ReadSortField.Time, false)]
    [InlineData("?sort%5Bcreated_at%5D=1", "devicestatus", ReadSortField.Time, false)]
    [InlineData("?sort[created_at]=asc", "treatments", ReadSortField.Time, false)]
    [InlineData("?sort[created_at]=ascending", "treatments", ReadSortField.Time, false)]
    [InlineData("?sort[created_at]=-1", "treatments", ReadSortField.Time, true)]
    [InlineData("?sort[created_at]=DESC", "treatments", ReadSortField.Time, true)]
    [InlineData("?sort[created_at]=descending", "treatments", ReadSortField.Time, true)]
    [InlineData("?sort=created_at", "treatments", ReadSortField.Time, false)]
    [InlineData("?sort[date]=1&sort[_id]=-1", "entries", ReadSortField.Time, false)]
    [InlineData("?sort[sgv]=1", "entries", ReadSortField.Sgv, false)]
    [InlineData("?sort[sgv]=-1", "Entries", ReadSortField.Sgv, true)]
    [InlineData("?sort[startDate]=1", "profile", ReadSortField.Time, false)]
    public void ASupportedSort_IsReadAsTheMongoDriverReadsIt(
        string query, string collection, ReadSortField field, bool descending)
    {
        LegacyReadSort.Refusal(Request(query), collection).Should().BeNull();
        LegacyReadSort.Of(Request(query), collection).Should().Be(new LegacyReadSort(field, descending));
    }

    [Theory]
    [InlineData("?sort[eventType]=1", "treatments", "eventType")]
    [InlineData("?sort=insulin", "treatments", "insulin")]
    [InlineData("?sort[sgv]=1", "treatments", "sgv")]
    [InlineData("?sort[startDate]=1", "entries", "startDate")]
    [InlineData("?sort[a][b]=1", "treatments", "not supported")]
    [InlineData("?sort[created_at]=junk", "treatments", "junk")]
    [InlineData("?sort[created_at]=0", "treatments", "direction")]
    public void AnotherSort_IsRefused(string query, string collection, string named) =>
        LegacyReadSort.Refusal(Request(query), collection).Should().Contain(named);

    [Fact]
    public void NoRequest_IsNewestFirst() =>
        LegacyReadSort.Of(null, "treatments").Should().Be(LegacyReadSort.Default);

    private static HttpRequest Request(string query) =>
        new DefaultHttpContext { Request = { QueryString = new QueryString(query) } }.Request;
}
