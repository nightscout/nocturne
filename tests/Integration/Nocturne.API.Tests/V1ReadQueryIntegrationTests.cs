using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// What Nightscout 15.0.9 does with the query of a v1 read: <c>sort</c> chooses the records, a find it
/// refuses is a 400 and not an empty list, and an id finds the record its client sent under it.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class V1ReadQueryIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTimeOffset Newest =
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeSeconds());

    [Theory]
    [InlineData("/api/v1/entries?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/entries.json?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v2/entries?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/entries/sgv?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/treatments?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/devicestatus?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/activity?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/profiles?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/times/2026?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/times/2026/T10?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/slice/entries/dateString?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/slice/treatments/created_at?find[created_at][$gte]=junk", "junk")]
    [InlineData("/api/v1/slice/entries/dateString/sgv?find[date][$gte]=junk", "junk")]
    [InlineData("/api/v1/slice/entries/dateString/sgv/2026?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/slice/entries/dateString/sgv/2026/T10?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/count/entries/where?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/count/treatments/where?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/count/devicestatus/where?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/count/activity/where?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/count/food/where?find[sgv][$foo]=1", "$foo")]
    [InlineData("/api/v1/treatments?find[$where]=1", "JavaScript")]
    [InlineData("/api/v1/entries?find={\"sgv\":{\"$foo\":1}}", "$foo")]
    [InlineData("/api/v1/count/entries/where?pipeline=1", "pipeline")]
    [InlineData("/api/v1/count/entries/where?pipeline[0][$match][sgv]=1", "pipeline")]
    [InlineData("/api/v1/count/treatments/where?pipeline=", "pipeline")]
    [InlineData("/api/v1/treatments?find[created_at][$gte]=junk", "junk")]
    [InlineData("/api/v1/devicestatus?find[created_at][$gte]=junk", "junk")]
    [InlineData("/api/v1/activity?find[created_at][$gte]=junk", "junk")]
    [InlineData("/api/v1/entries?find[date][$gte]=junk", "junk")]
    [InlineData("/api/v1/profiles?find[startDate][$lte]=junk", "junk")]
    [InlineData("/api/v1/treatments?sort[eventType]=1", "eventType")]
    [InlineData("/api/v1/devicestatus?sort[device]=1", "device")]
    [InlineData("/api/v1/activity?sort[type]=1", "type")]
    [InlineData("/api/v1/entries?sort[device]=1&find[sgv]=1", "device")]
    public async Task AQueryThatCannotBeAnswered_IsRefusedWithTheReason(string path, string named) =>
        await ShouldBeRefusedAsync(HttpMethod.Get, path, named);

    [Theory]
    [InlineData("/api/v1/entries?find[sgv][$foo]=1")]
    [InlineData("/api/v1/entries/sgv?find[sgv][$foo]=1")]
    [InlineData("/api/v1/treatments?find[sgv][$foo]=1")]
    [InlineData("/api/v1/treatments/*?find[sgv][$foo]=1")]
    [InlineData("/api/v1/treatments/0123456789abcdef01234567?find[sgv][$foo]=1")]
    [InlineData("/api/v1/devicestatus/0123456789abcdef01234567?find[sgv][$foo]=1")]
    [InlineData("/api/v1/devicestatus?find[sgv][$foo]=1")]
    [InlineData("/api/v1/devicestatus/*?find[sgv][$foo]=1")]
    public async Task ADeleteThatCannotBeRead_IsRefusedWithTheReason(string path) =>
        await ShouldBeRefusedAsync(HttpMethod.Delete, path, "$foo");

    [Theory]
    [InlineData("/api/v1/entries/current?find[sgv][$foo]=1")]
    [InlineData("/api/v1/entries?pipeline=1")]
    [InlineData("/api/v1/entries/0123456789abcdef01234567?find[sgv][$foo]=1")]
    [InlineData("/api/v1/count/entries/where?sort[device]=1")]
    public async Task AParameterARouteDoesNotRead_IsNotRefused(string path) =>
        (await GetAsync(path)).ValueKind.Should().Be(JsonValueKind.Array);

    [Fact]
    public async Task ActivityLastModified_IsTheNewestOfAnAscendingPage()
    {
        await SeedFiveAsync();

        using var response = await AuthenticatedClient.GetAsync("/api/v1/activity?count=3&sort[created_at]=1");

        response.Content.Headers.LastModified.Should().Be(At(2));
    }

    [Theory]
    [InlineData("/api/v1/entries?find[sgv][$foo]=1")]
    [InlineData("/api/v1/slice/treatments/created_at?find[sgv][$foo]=1")]
    [InlineData("/api/v1/count/treatments/where?find[sgv][$foo]=1")]
    [InlineData("/api/v1/count/activity/where?find[sgv][$foo]=1")]
    [InlineData("/api/v1/echo/treatments?find[sgv][$foo]=1")]
    public async Task ACallerWithoutAGrant_IsNotToldAboutTheQuery(string path)
    {
        using var response = await ApiClient.GetAsync(path);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("treatments", "sort[created_at]=1", "0,1,2")]
    [InlineData("treatments", "sort=created_at", "0,1,2")]
    [InlineData("treatments", "sort[created_at]=1&find[notes][$exists]=true", "0,1,2")]
    [InlineData("treatments", "sort[created_at]=-1", "4,3,2")]
    [InlineData("treatments", "", "4,3,2")]
    [InlineData("devicestatus", "sort[created_at]=1", "0,1,2")]
    [InlineData("devicestatus", "sort[created_at]=1&find[device][$ne]=x", "0,1,2")]
    [InlineData("devicestatus", "", "4,3,2")]
    [InlineData("activity", "sort[created_at]=1", "0,1,2")]
    [InlineData("activity", "", "4,3,2")]
    [InlineData("entries", "sort[date]=1", "4,3,2")]
    [InlineData("entries/sgv", "sort[date]=1", "4,3,2")]
    [InlineData("entries", "sort[date]=1&find[type]=sgv", "4,3,2")]
    [InlineData("entries", "sort[device]=1", "4,3,2")]
    [InlineData("entries", "sort[date]=1&find[sgv][$gte]=1", "2,1,0")]
    [InlineData("entries/sgv", "sort[sysTime]=1&find[sgv][$gte]=1", "2,1,0")]
    [InlineData("entries", "sort[sgv]=1&find[sgv][$gte]=1", "4,3,2")]
    [InlineData("entries", "sort[sgv]=-1&find[sgv][$gte]=1", "2,1,0")]
    [InlineData("entries", "", "4,3,2")]
    [InlineData("times/20", "sort[date]=1", "2,1,0")]
    [InlineData("slice/entries/dateString/sgv/20", "sort[date]=1", "2,1,0")]
    [InlineData("slice/treatments/created_at/Note/20", "sort[created_at]=1", "")]
    [InlineData("slice/treatments/created_at", "sort[created_at]=1", "2,1,0")]
    public async Task Sort_ChoosesWhichRecordsAPageHolds(string route, string sort, string expected)
    {
        await SeedFiveAsync();

        var served = await GetAsync($"/api/v1/{route}?count=3&{sort}");

        string.Join(',', served.EnumerateArray().Select(PositionOf)).Should().Be(expected);
    }

    /// <summary>The answer to a read with the default order is cached; one with another order must not be it.</summary>
    [Fact]
    public async Task AnAscendingRead_IsNotAnsweredFromTheNewestFirstCache()
    {
        await SeedFiveAsync();

        await GetAsync("/api/v1/treatments?count=10");
        var ascending = await GetAsync("/api/v1/treatments?count=10&sort[created_at]=1");
        var descending = await GetAsync("/api/v1/treatments?count=10");

        ascending.EnumerateArray().Select(PositionOf).Should().BeInAscendingOrder();
        descending.EnumerateArray().Select(PositionOf).Should().BeInDescendingOrder();
    }

    [Theory]
    [InlineData("treatments", "{\"eventType\":\"Note\",\"notes\":\"n\"}")]
    [InlineData("treatments", "{\"eventType\":\"Meal Bolus\",\"insulin\":1,\"carbs\":10}")]
    [InlineData("treatments", "{\"eventType\":\"Temporary Target\",\"duration\":30,\"targetTop\":100,\"targetBottom\":100}")]
    [InlineData("devicestatus", "{\"device\":\"d\",\"uploader\":{\"battery\":50}}")]
    [InlineData("entries", "{\"type\":\"sgv\",\"sgv\":100}")]
    [InlineData("activity", "{\"type\":\"exercise\",\"duration\":30}")]
    public async Task FindById_FindsTheRecordItsClientSent(string collection, string body)
    {
        const string id = "0123456789abcdef01234567";
        const string other = "0123456789abcdef01234568";
        await PostAsync(collection, body, id, 0);
        await PostAsync(collection, body, other, 1);

        (await GetAsync($"/api/v1/{collection}?find[_id]={id}")).GetArrayLength().Should().Be(1);
        (await GetAsync($"/api/v1/{collection}?find[_id][$in][]={id}&find[_id][$in][]={other}")).GetArrayLength().Should().Be(2);
        (await GetAsync($"/api/v1/{collection}?find[_id][$in][0]={id}&find[_id][$in][1]={other}")).GetArrayLength().Should().Be(2);
        (await GetAsync($"/api/v1/{collection}?find[_id]=0123456789abcdef01234569")).GetArrayLength().Should().Be(0);
        (await GetAsync($"/api/v1/count/{collection}/where?find[_id]={id}"))[0].GetProperty("count").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task FindById_ServesARecordNamedByTwoOfItsIdsOnce()
    {
        const string id = "0123456789abcdef01234567";
        await PostAsync("treatments", "{\"eventType\":\"Note\",\"notes\":\"n\"}", id, 0);
        var served = (await GetAsync($"/api/v1/treatments?find[_id]={id}"))[0].GetProperty("_id").GetString();
        served.Should().NotBe(id);

        (await GetAsync($"/api/v1/treatments?find[_id][$in][]={id}&find[_id][$in][]={served}")).GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task FindById_StillAppliesTheOtherConditions()
    {
        const string id = "0123456789abcdef01234567";
        await PostAsync("treatments", "{\"eventType\":\"Note\",\"notes\":\"n\"}", id, 0);

        (await GetAsync($"/api/v1/treatments?find[_id]={id}&find[eventType]=Note")).GetArrayLength().Should().Be(1);
        (await GetAsync($"/api/v1/treatments?find[_id]={id}&find[eventType]=Exercise")).GetArrayLength().Should().Be(0);
    }

    private async Task ShouldBeRefusedAsync(HttpMethod method, string path, string named)
    {
        using var request = new HttpRequestMessage(method, path);
        using var response = await AuthenticatedClient.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var answer = JsonSerializer.Deserialize<JsonElement>(body);
        answer.GetProperty("status").GetInt32().Should().Be(400);
        answer.GetProperty("message").GetString().Should().Contain(named);
    }

    /// <summary>Five records of each kind a minute apart, the oldest at position 0, with the highest reading oldest.</summary>
    private async Task SeedFiveAsync()
    {
        for (var i = 0; i < 5; i++)
        {
            await PostAsync("treatments", "{\"eventType\":\"Note\",\"notes\":\"n\"}", null, i);
            await PostAsync("devicestatus", "{\"device\":\"d\",\"uploader\":{\"battery\":50}}", null, i);
            await PostAsync("activity", "{\"type\":\"exercise\",\"duration\":1}", null, i);
            await PostAsync("entries", $"{{\"type\":\"sgv\",\"sgv\":{200 - 10 * i}}}", null, i);
        }
    }

    private async Task PostAsync(string collection, string body, string? id, int position)
    {
        var document = JsonSerializer.Deserialize<Dictionary<string, object>>(body)!;
        var at = At(position);
        document[collection == "entries" ? "date" : "created_at"] =
            collection == "entries" ? at.ToUnixTimeMilliseconds() : at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        if (id is not null)
            document["_id"] = id;

        using var response = await AuthenticatedClient.PostAsJsonAsync($"/api/v1/{collection}", new[] { document });
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
    }

    private static DateTimeOffset At(int position) => Newest.AddMinutes(position - 4);

    private static int PositionOf(JsonElement served)
    {
        var at = served.TryGetProperty("date", out var date) && date.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeMilliseconds(date.GetInt64())
            : served.GetProperty("created_at").GetDateTimeOffset();
        return (int)Math.Round((at - At(0)).TotalMinutes);
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await AuthenticatedClient.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }
}
