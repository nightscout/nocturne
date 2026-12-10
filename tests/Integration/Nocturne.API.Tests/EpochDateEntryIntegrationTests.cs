using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v1 entry whose only data is a <c>dateString</c> at or before the Unix epoch has no usable time, so
/// it is answered but not stored.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class EpochDateEntryIntegrationTests : ApiIntegrationTestBase
{
    public EpochDateEntryIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Theory]
    [InlineData("1970-01-01T00:00:00Z")]
    [InlineData("1969-12-31T23:59:59Z")]
    public async Task AnEntryWithOnlyADateStringAtOrBeforeTheEpoch_IsNotStored(string dateString)
    {
        var client = CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync(
            "/api/v1/entries", new JsonArray(new JsonObject { ["dateString"] = dateString }));

        response.IsSuccessStatusCode.Should().BeTrue();
        var stored = JsonNode.Parse(await client.GetStringAsync("/api/v1/entries?count=100"))!.AsArray();
        stored.Where(entry => entry!["mills"]!.GetValue<long>() <= 0).Should().BeEmpty();
    }
}
