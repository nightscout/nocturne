using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v1 entry whose only data is a time at or before the Unix epoch, or a <c>dateString</c> that does not
/// parse, has no usable time, so it is answered but not stored (before, it was stored at the time of the upload).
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
    [InlineData("not a date")]
    public async Task AnEntryWithOnlyADateStringWithNoUsableTime_IsNotStored(string dateString)
    {
        var client = CreateAuthenticatedClient();
        var device = $"epoch-test-{Guid.NewGuid():N}";

        var response = await client.PostAsJsonAsync(
            "/api/v1/entries",
            new JsonArray(new JsonObject { ["dateString"] = dateString, ["device"] = device }));

        response.IsSuccessStatusCode.Should().BeTrue();
        var stored = JsonNode.Parse(await client.GetStringAsync("/api/v1/entries?count=1000"))!.AsArray();
        stored.Where(entry => entry?["device"]?.GetValue<string>() == device).Should().BeEmpty();
    }
}
