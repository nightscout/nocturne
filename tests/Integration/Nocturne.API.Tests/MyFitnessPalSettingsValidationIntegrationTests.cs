using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Configuration;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A settings write the meal matcher cannot use is refused with a 400 that names the field, and
/// stores nothing.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class MyFitnessPalSettingsValidationIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Route = "/api/v4/connectors/myfitnesspal/settings";

    [Theory]
    [InlineData(0, 20, 10, "MatchTimeWindowMinutes")]
    [InlineData(1441, 20, 10, "MatchTimeWindowMinutes")]
    [InlineData(30, -1, 10, "MatchCarbTolerancePercent")]
    [InlineData(30, 101, 10, "MatchCarbTolerancePercent")]
    [InlineData(30, 20, -1, "MatchCarbToleranceGrams")]
    [InlineData(30, 20, 1001, "MatchCarbToleranceGrams")]
    public async Task AnOutOfRangeSettingIsRefusedNamingTheFieldAndStoresNothing(
        int window, int percent, int grams, string field)
    {
        using var client = CreateAuthenticatedClient();
        var before = await client.GetFromJsonAsync<MyFitnessPalMatchingSettings>(Route);

        var response = await client.PutAsJsonAsync(Route, new MyFitnessPalMatchingSettings
        {
            MatchTimeWindowMinutes = window,
            MatchCarbTolerancePercent = percent,
            MatchCarbToleranceGrams = grams,
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain(field);
        var after = await client.GetFromJsonAsync<MyFitnessPalMatchingSettings>(Route);
        after.Should().BeEquivalentTo(before);
    }
}
