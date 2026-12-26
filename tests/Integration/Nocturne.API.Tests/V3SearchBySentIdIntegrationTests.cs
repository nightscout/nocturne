using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A record sent with an id of its own is served under another one. A v3 search finds it by the id it was sent with,
/// by <c>identifier</c> as by <c>_id</c>.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class V3SearchBySentIdIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string First = "0b6f7e4a-1c2d-4e3f-8a9b-0c1d2e3f4a5b";
    private const string Second = "c4b3a2f1-0e9d-4c8b-9a7f-6e5d4c3b2a10";

    [Theory]
    [InlineData("treatments", """{"eventType":"Note","notes":"x"}""", "_id")]
    [InlineData("treatments", """{"eventType":"Note","notes":"x"}""", "identifier")]
    [InlineData("entries", """{"type":"sgv","sgv":120}""", "_id")]
    [InlineData("entries", """{"type":"sgv","sgv":120}""", "identifier")]
    public async Task ASearchByTheSentIdFindsTheRecordUnderEitherName(string collection, string document, string field)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds();
        foreach (var (id, index) in new[] { First, Second, "7d3c2b1a-9e8f-4a6b-8c5d-4e3f2a1b0c9d" }.Select((id, index) => (id, index)))
        {
            var sent = JsonNode.Parse(document)!.AsObject();
            sent["identifier"] = id;
            sent["date"] = at + index * 600_000;
            sent["app"] = "it";
            sent["device"] = "it";
            var created = await AuthenticatedClient.PostAsJsonAsync($"/api/v3/{collection}", sent);
            created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        }

        (await DatesAsync($"{field}$eq={First}")).Should().Equal(at);
        (await DatesAsync($"{field}={First}")).Should().Equal(at);
        (await DatesAsync($"{field}$in={First}|{Second}")).Should().BeEquivalentTo([at, at + 600_000]);
        (await DatesAsync($"{field}$eq={First}&date$gt={at}")).Should().BeEmpty();

        async Task<List<long>> DatesAsync(string search) =>
            JsonNode.Parse(await AuthenticatedClient.GetStringAsync($"/api/v3/{collection}?{search}"))!["result"]!
                .AsArray().Select(found => found!["date"]!.GetValue<long>()).ToList();
    }
}
