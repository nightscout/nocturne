using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The v1 routes, methods and file extensions Nightscout 15.0.9 answers beside its plain reads.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class V1ReadRoutesIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static readonly DateTimeOffset Recent =
        DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeSeconds());

    [Theory]
    [InlineData("/api/v1/status.json")]
    [InlineData("/api/v1/entries.json")]
    [InlineData("/api/v1/entries.csv")]
    [InlineData("/api/v1/treatments")]
    [InlineData("/api/v2/entries")]
    [InlineData("/api/v3/version")]
    public async Task Head_AnswersTheHeadersOfTheGetAndNoBody(string path)
    {
        await PostEntryAsync();
        using var get = await AuthenticatedClient.GetAsync(path);
        var body = await get.Content.ReadAsByteArrayAsync();

        using var head = await AuthenticatedClient.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));

        head.StatusCode.Should().Be(HttpStatusCode.OK);
        (await head.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        head.Content.Headers.ContentType.Should().Be(get.Content.Headers.ContentType);
        if (path != "/api/v1/status.json")
            head.Content.Headers.ContentLength.Should().Be(body.Length);
    }

    [Fact]
    public async Task Head_KeepsTheStatusOfTheGet()
    {
        using var refused = await AuthenticatedClient.SendAsync(
            new HttpRequestMessage(HttpMethod.Head, "/api/v1/entries?find[sgv][$foo]=1"));
        using var anonymous = await ApiClient.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/api/v1/entries"));

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        anonymous.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Head_DoesNotSilenceAnAlarm()
    {
        using var response = await AuthenticatedClient.SendAsync(
            new HttpRequestMessage(HttpMethod.Head, "/api/v1/notifications/ack?level=2"));

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Echo_ShowsTheQueryAndRunsNothing()
    {
        var echo = await GetAsync("/api/v1/echo/entries/sgv.json?find[sgv][$gte]=100&find[type]=mbg&count=3&token=t");

        echo.GetProperty("storage").GetString().Should().Be("entries");
        echo.GetProperty("params").GetRawText().Should().Be("{\"echo\":\"entries\",\"model\":\"sgv\"}");
        var input = echo.GetProperty("input");
        input.GetProperty("count").GetString().Should().Be("3");
        input.TryGetProperty("token", out _).Should().BeFalse();
        input.GetProperty("find").GetProperty("sgv").GetProperty("$gte").GetString().Should().Be("100");
        input.GetProperty("find").GetProperty("type").GetString().Should().Be("sgv");
        var query = echo.GetProperty("query");
        query.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("sgv", "type", "date");
        query.GetProperty("sgv").GetRawText().Should().Be("{\"$gte\":\"100\"}");
        query.GetProperty("type").GetString().Should().Be("sgv");
        query.GetProperty("date").GetProperty("$gte").GetDateTimeOffset()
            .Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(-4), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Echo_ReadsAnIdAsTheWholeFind()
    {
        var echo = await GetAsync("/api/v1/echo/treatments/any/0123456789abcdef01234567?find[eventType]=Note");

        echo.GetProperty("input").GetRawText().Should().Be("{\"find\":{\"_id\":\"0123456789abcdef01234567\"}}");
        echo.GetProperty("query").GetRawText().Should().Be("{\"_id\":\"0123456789abcdef01234567\"}");
    }

    [Theory]
    [InlineData("/api/v1/echo/treatments?find={bad")]
    [InlineData("/api/v1/echo/treatments/Note?find={bad}")]
    [InlineData("/api/v1/echo/entries?find={bad")]
    public async Task Echo_AnswersAFindThatDoesNotParse(string path) =>
        (await GetAsync(path)).GetProperty("query").ValueKind.Should().Be(JsonValueKind.Object);

    [Theory]
    [InlineData("/api/v1/echo/entries?find[sgv][$foo]=1")]
    [InlineData("/api/v1/echo/unknown")]
    public async Task Echo_RefusesWhatARead_Refuses(string path)
    {
        using var response = await AuthenticatedClient.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Preview_AnswersTheEntriesAndStoresNothing()
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync(
            "/api/v1/entries/preview", new[] { Entry(120), Entry(130) });
        var previewed = await ReadAsync(response);

        previewed.EnumerateArray().Select(e => e.GetProperty("sgv").GetDouble()).Should().Equal(120, 130);
        (await GetAsync("/api/v1/entries")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Preview_RefusesABodyThatIsNoEntry()
    {
        using var response = await AuthenticatedClient.PostAsync(
            "/api/v1/entries/preview", new StringContent("1", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task TimesWithNoPrefix_AnswersTheNewestEntries()
    {
        await PostEntryAsync();

        (await GetAsync("/api/v1/times/")).GetArrayLength().Should().Be(1);
        using var withoutSlash = await AuthenticatedClient.GetAsync("/api/v1/times");
        withoutSlash.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/api/v1/times/20.json")]
    [InlineData("/api/v1/slice/entries/dateString/sgv/20.json")]
    public async Task TimesAndSlice_AnswerNotModifiedToAClientThatHoldsTheNewestEntry(string path)
    {
        await PostEntryAsync();
        using var first = await AuthenticatedClient.GetAsync(path);
        first.Content.Headers.LastModified.Should().Be(Recent);

        using var again = new HttpRequestMessage(HttpMethod.Get, path);
        again.Headers.IfModifiedSince = Recent;
        using var second = await AuthenticatedClient.SendAsync(again);
        using var older = new HttpRequestMessage(HttpMethod.Get, path);
        older.Headers.IfModifiedSince = Recent.AddSeconds(-1);
        using var third = await AuthenticatedClient.SendAsync(older);

        second.StatusCode.Should().Be(HttpStatusCode.NotModified);
        third.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ATimeQueryThatFindsNothing_HasNoLastModified()
    {
        using var response = await AuthenticatedClient.GetAsync("/api/v1/times/1999");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.LastModified.Should().BeNull();
    }

    [Theory]
    [InlineData("/api/v1/treatments.csv")]
    [InlineData("/api/v1/treatments.html")]
    [InlineData("/api/v1/devicestatus.csv")]
    [InlineData("/api/v1/activity.tsv")]
    [InlineData("/api/v1/entries.html")]
    [InlineData("/api/v1/entries.svg")]
    [InlineData("/api/v1/entries.png")]
    [InlineData("/api/v2/treatments.csv")]
    public async Task AnExtensionARouteHasNoFormatFor_IsAnsweredWithJson(string path) =>
        (await GetAsync(path)).ValueKind.Should().Be(JsonValueKind.Array);

    private static object Entry(int sgv) =>
        new { type = "sgv", sgv, date = Recent.ToUnixTimeMilliseconds(), dateString = Recent.ToString("O") };

    private async Task PostEntryAsync()
    {
        using var response = await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", new[] { Entry(120) });
        await ReadAsync(response);
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await AuthenticatedClient.GetAsync(path);
        return await ReadAsync(response);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }
}
