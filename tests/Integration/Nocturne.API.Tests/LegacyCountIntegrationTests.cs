using System.Net;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v1 read whose <c>count</c> is not a whole number of documents answers 400 "Bad count", as
/// Nightscout 15.0.9 does, through the real pipeline and the real routes.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class LegacyCountIntegrationTests : ApiIntegrationTestBase
{
    public LegacyCountIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Theory]
    [InlineData("/api/v1/entries?count=-1")]
    [InlineData("/api/v1/entries/sgv?count=abc")]
    [InlineData("/api/v1/entries.json?count=1e2")]
    [InlineData("/api/v1/treatments?count=-1")]
    [InlineData("/api/v1/treatments?count=3x")]
    [InlineData("/api/v1/devicestatus?count=-1")]
    [InlineData("/api/v1/profile?count=-1")]
    [InlineData("/api/v1/food?count=-1")]
    [InlineData("/api/v1/activity?count=-1")]
    [InlineData("/api/v1/times/2024-01/T12?count=-1")]
    [InlineData("/api/v1/slice/entries/dateString?count=-1")]
    [InlineData("/api/v2/entries?count=-1")]
    public async Task A_ReadWithABadCount_AnswersBadCount(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("status").GetInt32().Should().Be(400);
        body.RootElement.GetProperty("message").GetString().Should().Be("Bad count");
        body.RootElement.GetProperty("description").GetString()
            .Should().Be("count must be a whole number of documents, 0 or greater");
    }

    [Theory]
    [InlineData("/api/v1/entries?count=0")]
    [InlineData("/api/v1/entries?count=2")]
    [InlineData("/api/v1/treatments?count=0")]
    [InlineData("/api/v1/entries?count=")]
    public async Task A_ReadWithAWholeCount_IsAnswered(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
