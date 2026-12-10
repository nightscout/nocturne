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
}
