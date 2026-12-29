using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Timezones;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>What the timezone history asks a person about, and that saving a choice on the first entry answers it.</summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class TimezoneQuestionIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Timeline = "/api/v4/timezone-timeline";

    [Theory]
    [InlineData("Australia/Sydney")]
    [InlineData("Australia/Brisbane")]
    public async Task AGuess_IsAskedAbout_UntilAChoiceIsSaved(string chosen)
    {
        (await QuestionAsync()).ValueKind.Should().Be(JsonValueKind.Null);
        await WithTenantScopeAsync(services => services.GetRequiredService<ITimezoneTimelineService>()
            .EnsureGuessedOriginAsync("Australia/Sydney", "Australia/Brisbane"));

        var question = await QuestionAsync();
        question.GetProperty("isGuess").GetBoolean().Should().BeTrue();
        Choices(question).Should().Equal("Australia/Sydney", "Australia/Brisbane");

        await SaveAsync(question, chosen);

        (await QuestionAsync()).ValueKind.Should().Be(JsonValueKind.Null);
        await StoredZoneIsAsync(chosen);
    }

    [Theory]
    [InlineData("Australia/Sydney")]
    [InlineData("Australia/Brisbane")]
    public async Task AStoredZoneThatDiffersFromTheSettings_IsAskedAbout_UntilOneIsSaved(string chosen)
    {
        await WithTenantScopeAsync(async services =>
        {
            var records = services.GetRequiredService<IPatientRecordRepository>();
            var record = await records.GetOrCreateAsync();
            record.Timezone = "Australia/Brisbane";
            await records.UpdateAsync(record, WriteOrigin.Live);
            return await services.GetRequiredService<ITimezoneTimelineService>().EnsureOriginAsync("Australia/Sydney");
        });

        var question = await QuestionAsync();
        question.GetProperty("isGuess").GetBoolean().Should().BeFalse();
        Choices(question).Should().Equal("Australia/Sydney", "Australia/Brisbane");
        await StoredZoneIsAsync("Australia/Sydney");

        await SaveAsync(question, chosen);

        (await QuestionAsync()).ValueKind.Should().Be(JsonValueKind.Null);
        await StoredZoneIsAsync(chosen);
    }

    private static IEnumerable<string?> Choices(JsonElement question) =>
        question.GetProperty("choices").EnumerateArray().Select(choice => choice.GetString());

    private async Task<JsonElement> QuestionAsync() =>
        (await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"{Timeline}/question")).GetProperty("question");

    private async Task SaveAsync(JsonElement question, string timezone) =>
        (await AuthenticatedClient.PutAsJsonAsync(Timeline, new
        {
            id = question.GetProperty("entryId").GetGuid(),
            effectiveFrom = "0001-01-01T00:00:00Z",
            timezone,
        })).EnsureSuccessStatusCode();

    private async Task StoredZoneIsAsync(string timezone)
    {
        var entry = (await AuthenticatedClient.GetFromJsonAsync<JsonElement>(Timeline)).EnumerateArray().Should().ContainSingle().Subject;
        entry.GetProperty("timezone").GetString().Should().Be(timezone);
        entry.GetProperty("effectiveFrom").GetString().Should().StartWith("0001-01-01T00:00:00");
    }
}
