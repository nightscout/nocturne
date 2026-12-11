using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Middleware;

namespace Nocturne.API.Tests.Middleware;

/// <summary>
/// The rule Nightscout 15.0.9 applies to <c>count</c> on every v1 request, decided without a pipeline.
/// The pipeline order and the real routes are pinned in the API integration tests.
/// </summary>
[Trait("Category", "Unit")]
public class LegacyCountMiddlewareTests
{
    private const string ReadDescription = "count must be a whole number of documents, 0 or greater";
    private const string DeleteDescription = "count must be a whole number of documents, 1 or greater";

    private static async Task<(int Status, string Body, bool NextCalled, string? Count)> Run(
        string method, string path, string query)
    {
        var nextCalled = false;
        string? countSeenByNext = null;
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = new MemoryStream();

        await new LegacyCountMiddleware(ctx =>
        {
            nextCalled = true;
            countSeenByNext = ctx.Request.Query["count"];
            return Task.CompletedTask;
        }).InvokeAsync(context);

        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, new StreamReader(context.Response.Body).ReadToEnd(), nextCalled, countSeenByNext);
    }

    [Theory]
    [InlineData("?count=-1")]
    [InlineData("?count=-0")]
    [InlineData("?count=abc")]
    [InlineData("?count=1e2")]
    [InlineData("?count=1.5")]
    [InlineData("?count=10abc")]
    [InlineData("?count=0x10")]
    [InlineData("?count=%2B5")]
    [InlineData("?count=9007199254740992")]
    [InlineData("?count=1&count=2")]
    [InlineData("?count=1&count=")]
    [InlineData("?count=99999999999999999999999999999999")]
    [InlineData("?count=%D9%A3")]
    [InlineData("?count=%D9%A3%3Fx")]
    [InlineData("?count=99999999999999999999999999999999%3Fx")]
    public async Task A_ReadWithACountThatIsNotAWholeNumber_AnswersBadCount(string query)
    {
        var (status, body, nextCalled, _) = await Run("GET", "/api/v1/entries", query);

        status.Should().Be(400);
        nextCalled.Should().BeFalse();
        var json = JsonDocument.Parse(body).RootElement;
        json.GetProperty("status").GetInt32().Should().Be(400);
        json.GetProperty("message").GetString().Should().Be("Bad count");
        json.GetProperty("description").GetString().Should().Be(ReadDescription);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?count=")]
    [InlineData("?count=0")]
    [InlineData("?count=00")]
    [InlineData("?count=0000000000000000000000005")]
    [InlineData("?count=1")]
    [InlineData("?count=%2010%20")]
    [InlineData("?count=9007199254740991")]
    [InlineData("?find[type]=sgv")]
    public async Task A_ReadWithNoCountOrAWholeOne_Continues(string query)
    {
        var (status, _, nextCalled, _) = await Run("GET", "/api/v1/entries", query);

        status.Should().Be(200);
        nextCalled.Should().BeTrue();
    }

    [Theory]
    [InlineData("/api/v1/entries")]
    [InlineData("/api/v1/entries/sgv")]
    [InlineData("/api/v1/treatments")]
    [InlineData("/api/v1/devicestatus")]
    [InlineData("/api/v1/food")]
    [InlineData("/api/v1/profile")]
    [InlineData("/api/v1/activity")]
    [InlineData("/api/v1/times/2024-01/T12")]
    [InlineData("/api/v1/slice/entries/dateString")]
    [InlineData("/api/v1/echo/entries/sgv")]
    [InlineData("/API/V1/entries")]
    public async Task EveryV1Route_RefusesANegativeCount(string path)
    {
        var (status, _, nextCalled, _) = await Run("GET", path, "?count=-1");

        status.Should().Be(400);
        nextCalled.Should().BeFalse();
    }

    [Theory]
    [InlineData("/api/v2/properties")]
    [InlineData("/api/v2/summary")]
    public async Task AV2Route_RefusesANegativeCount(string path)
    {
        var (status, _, nextCalled, _) = await Run("GET", path, "?count=-1");

        status.Should().Be(400);
        nextCalled.Should().BeFalse();
    }

    [Theory]
    [InlineData("/api/v3/entries")]
    [InlineData("/api/v4/glucose")]
    [InlineData("/pebble")]
    [InlineData("/api/v10/entries")]
    public async Task ARouteOutsideV1AndV2_IsLeftAlone(string path)
    {
        var (status, _, nextCalled, _) = await Run("GET", path, "?count=-1");

        status.Should().Be(200);
        nextCalled.Should().BeTrue();
    }

    [Fact]
    public async Task A_HeadReadWithABadCount_IsRefusedToo()
    {
        var (status, _, nextCalled, _) = await Run("HEAD", "/api/v1/entries", "?count=-1");

        status.Should().Be(400);
        nextCalled.Should().BeFalse();
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("OPTIONS")]
    public async Task ASaveOrUpdateCarryingABadCount_IsNotRefused(string method)
    {
        var (status, _, nextCalled, _) = await Run(method, "/api/v1/entries", "?count=-1");

        status.Should().Be(200);
        nextCalled.Should().BeTrue();
    }

    [Theory]
    [InlineData("?count=0")]
    [InlineData("?count=00")]
    [InlineData("?count=-1")]
    [InlineData("?count=abc")]
    public async Task A_DeleteWithACountThatIsNotOneOrMore_AnswersBadCount(string query)
    {
        var (status, body, nextCalled, _) = await Run("DELETE", "/api/v1/treatments", query);

        status.Should().Be(400);
        nextCalled.Should().BeFalse();
        JsonDocument.Parse(body).RootElement.GetProperty("description").GetString().Should().Be(DeleteDescription);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?count=")]
    [InlineData("?count=1")]
    [InlineData("?count=5")]
    public async Task A_DeleteWithNoCountOrAPositiveOne_Continues(string query)
    {
        var (status, _, nextCalled, _) = await Run("DELETE", "/api/v1/treatments", query);

        status.Should().Be(200);
        nextCalled.Should().BeTrue();
    }

    [Theory]
    [InlineData("?count=1%3Ftoken%3Dabc", "1")]
    [InlineData("?count=15?token=abc", "15")]
    [InlineData("?count=%203%3Fx", "3")]
    public async Task ACountFollowedByAQuestionMark_IsReadAsThatNumber(string query, string expected)
    {
        var (status, _, nextCalled, count) = await Run("GET", "/api/v1/entries", query);

        status.Should().Be(200);
        nextCalled.Should().BeTrue();
        count.Should().Be(expected);
    }

    [Fact]
    public async Task ACountFollowedByAQuestionMark_KeepsTheOtherQueryValues()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/v1/entries";
        context.Request.QueryString = new QueryString("?find[type]=sgv&count=2%3Ftoken%3Dabc&skip=4");
        string? type = null, skip = null;

        await new LegacyCountMiddleware(ctx =>
        {
            type = ctx.Request.Query["find[type]"];
            skip = ctx.Request.Query["skip"];
            return Task.CompletedTask;
        }).InvokeAsync(context);

        type.Should().Be("sgv");
        skip.Should().Be("4");
    }

    [Fact]
    public async Task ACountFollowedByAQuestionMark_OnADelete_IsStillRefusedUnlessWhole()
    {
        var (status, _, _, _) = await Run("DELETE", "/api/v1/treatments", "?count=1%3Fx");

        status.Should().Be(400);
    }

    private const string LeadingWarning =
        "299 - \"a count followed by other text is deprecated (API_V1_COUNT_LEADING_NUMBER) and may be refused by a future major release; send count as a whole number only\"";
    private const string ZeroWarning =
        "299 - \"count=0 is deprecated (API_V1_COUNT_ZERO_WINDOW) and may be refused by a future major release; send a whole number of documents, 1 or greater\"";

    private static async Task<(string? Count, string? Deprecation, string? Warning, bool CountPresent)> Read(
        string method, string path, string query)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);
        context.Response.Body = new MemoryStream();
        string? count = null;
        var present = false;

        await new LegacyCountMiddleware(ctx =>
        {
            present = ctx.Request.Query.ContainsKey("count");
            count = ctx.Request.Query["count"];
            return Task.CompletedTask;
        }).InvokeAsync(context);

        return (count, context.Response.Headers["Deprecation"].ToString(), context.Response.Headers.Warning.ToString(), present);
    }

    [Theory]
    [InlineData("?count=0&find[date][$gte]=1&find[date][$lte]=2")]
    [InlineData("?count=0&find[date][$gt]=1&find[date][$lt]=2")]
    [InlineData("?count=0&find[date][$gte]=1&find[date][$lt]=2")]
    [InlineData("?count=0&find[date][$gt]=1&find[date][$lte]=2")]
    [InlineData("?count=00&find[created_at][$gte]=1&find[created_at][$lte]=2")]
    [InlineData("?count=%200%20&find[dateString][$gte]=a&find[dateString][$lte]=b")]
    [InlineData("?find%5Bmills%5D%5B$gte%5D=1&find%5Bmills%5D%5B$lte%5D=2&count=0")]
    [InlineData("?count=0&find[sysTime][$gte]=1&find[sysTime][$lte]=2")]
    [InlineData("?count=0&find[startDate][$gte]=1&find[startDate][$lte]=2")]
    [InlineData("?count=0&find[srvCreated][$gte]=1&find[srvCreated][$lte]=2")]
    [InlineData("?count=0&find[srvModified][$gte]=1&find[srvModified][$lte]=2")]
    public async Task AZeroCountWithAWindowOnADateField_IsReadAsNoLimit(string query)
    {
        var (count, _, _, _) = await Read("GET", "/api/v1/entries", query);

        count.Should().Be(LegacyCountMiddleware.NoLimitCount);
    }

    [Theory]
    [InlineData("?count=0&find[date][$gte]=1")]
    [InlineData("?count=0&find[date][$lte]=2")]
    [InlineData("?count=0&find[date][$gte]=1&find[mills][$lte]=2")]
    [InlineData("?count=0&find[date][$gte]=1&find[date][$gt]=2")]
    [InlineData("?count=0&find[type]=sgv")]
    [InlineData("?count=0&find[glucose][$gte]=1&find[glucose][$lte]=2")]
    [InlineData("?count=0&find[Date][$gte]=1&find[Date][$lte]=2")]
    [InlineData("?count=0&find[$or][0][date][$gte]=1&find[$or][0][date][$lte]=2")]
    [InlineData("?count=0")]
    [InlineData("?count=00")]
    public async Task AZeroCountWithoutAWindow_IsReadAsNoCount(string query)
    {
        var (_, _, _, present) = await Read("GET", "/api/v1/treatments", query);

        present.Should().BeFalse();
    }

    [Theory]
    [InlineData("/api/v1/entries")]
    [InlineData("/api/v1/entries/sgv")]
    [InlineData("/api/v1/treatments")]
    [InlineData("/api/v1/devicestatus")]
    [InlineData("/api/v1/activity")]
    [InlineData("/api/v1/profile")]
    [InlineData("/api/v1/profiles")]
    [InlineData("/api/v1/times/2024")]
    [InlineData("/api/v1/times/2024-01/T12")]
    [InlineData("/api/v1/slice/entries/dateString")]
    [InlineData("/api/v1/slice/entries/dateString/sgv/2024")]
    public async Task AZeroCountWithAWindow_OnEachV1CountRoute_IsReadAsNoLimit(string path)
    {
        var (count, _, _, _) = await Read("GET", path, "?count=0&find[date][$gte]=1&find[date][$lte]=2");

        count.Should().Be(LegacyCountMiddleware.NoLimitCount);
    }

    [Theory]
    [InlineData("/api/v1/entries")]
    [InlineData("/api/v1/entries/sgv")]
    [InlineData("/api/v1/treatments")]
    [InlineData("/api/v1/devicestatus")]
    [InlineData("/api/v1/activity")]
    [InlineData("/api/v1/profile")]
    [InlineData("/api/v1/profiles")]
    [InlineData("/api/v1/times/2024")]
    [InlineData("/api/v1/times/2024-01/T12")]
    [InlineData("/api/v1/slice/entries/dateString")]
    [InlineData("/api/v1/slice/entries/dateString/sgv/2024")]
    public async Task AZeroCountWithoutAWindow_OnEachV1CountRoute_IsReadAsNoCount(string path)
    {
        var (_, _, _, present) = await Read("GET", path, "?count=0&find[date][$gte]=1");

        present.Should().BeFalse();
    }

    [Fact]
    public async Task AZeroCountWithAWindow_OnAV2Route_IsReadAsNoLimit()
    {
        var (count, _, _, _) = await Read("GET", "/api/v2/summary", "?count=0&find[date][$gte]=1&find[date][$lte]=2");

        count.Should().Be(LegacyCountMiddleware.NoLimitCount);
    }

    [Fact]
    public async Task AZeroCountWithAWindow_OnAHead_IsReadAsNoLimit()
    {
        var (count, _, _, _) = await Read("HEAD", "/api/v1/entries", "?count=0&find[date][$gte]=1&find[date][$lte]=2");

        count.Should().Be(LegacyCountMiddleware.NoLimitCount);
    }

    [Fact]
    public async Task AZeroCountOnAPost_IsLeftAloneWithNoHeaders()
    {
        var (count, deprecation, warning, _) = await Read("POST", "/api/v1/entries", "?count=0&find[date][$gte]=1&find[date][$lte]=2");

        count.Should().Be("0");
        deprecation.Should().BeEmpty();
        warning.Should().BeEmpty();
    }

    [Theory]
    [InlineData("?count=0")]
    [InlineData("?count=0&find[date][$gte]=1&find[date][$lte]=2")]
    [InlineData("?count=0&find[date][$gte]=1")]
    public async Task AZeroCount_IsAnsweredWithTheDeprecationHeaders(string query)
    {
        var (_, deprecation, warning, _) = await Read("GET", "/api/v1/entries", query);

        deprecation.Should().Be("true");
        warning.Should().Be(ZeroWarning);
    }

    [Theory]
    [InlineData("?count=1%3Ftoken%3Dabc", "1")]
    [InlineData("?count=15?token=abc", "15")]
    public async Task ALeadingNumberCount_IsAnsweredWithTheDeprecationHeaders(string query, string expected)
    {
        var (count, deprecation, warning, _) = await Read("GET", "/api/v1/entries", query);

        count.Should().Be(expected);
        deprecation.Should().Be("true");
        warning.Should().Be(LeadingWarning);
    }

    [Fact]
    public async Task AZeroLeadingNumberCount_IsAnsweredWithTheZeroWarning()
    {
        var (_, deprecation, warning, present) = await Read("GET", "/api/v1/entries", "?count=0%3Ftoken%3Dabc");

        present.Should().BeFalse();
        deprecation.Should().Be("true");
        warning.Should().Be(ZeroWarning);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?count=")]
    [InlineData("?count=5")]
    [InlineData("?count=%205%20")]
    public async Task AWholeOrAbsentCount_SendsNoDeprecationHeaders(string query)
    {
        var (_, deprecation, warning, _) = await Read("GET", "/api/v1/entries", query);

        deprecation.Should().BeEmpty();
        warning.Should().BeEmpty();
    }

    [Fact]
    public async Task ADeleteWithZeroCountAndAWindow_IsStillRefused_WithNoHeaders()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "DELETE";
        context.Request.Path = "/api/v1/treatments";
        context.Request.QueryString = new QueryString("?count=0&find[created_at][$gte]=1&find[created_at][$lte]=2");
        context.Response.Body = new MemoryStream();
        var nextCalled = false;

        await new LegacyCountMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        }).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(400);
        nextCalled.Should().BeFalse();
        context.Response.Headers["Deprecation"].ToString().Should().BeEmpty();
        context.Response.Headers["Warning"].ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task ALeadingNumberCountOutOfRange_IsRefusedWithTheLeadingNumberHeaders()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/v1/entries";
        context.Request.QueryString = new QueryString("?count=99999999999999999%3Fx");
        context.Response.Body = new MemoryStream();

        await new LegacyCountMiddleware(_ => Task.CompletedTask).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(400);
        context.Response.Headers["Deprecation"].ToString().Should().Be("true");
        context.Response.Headers["Warning"].ToString().Should().Be(LeadingWarning);
    }

    [Fact]
    public async Task ARefusedCount_SendsNoDeprecationHeaders()
    {
        var (_, deprecation, _, _) = await Read("GET", "/api/v1/entries", "?count=-1");

        deprecation.Should().BeEmpty();
    }
}
