using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Health;

/// <summary>
/// The person's target group over HTTP against the real database: it is stored and read back with the groups a person
/// may choose, an unset group reads as the default, a value a person cannot choose is refused as a bad request, and a
/// report reader may read it but not change it.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class TargetGroupEndpointIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string TargetGroup = "/api/v4/patient-record/target-group";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static async Task<TargetGroupState> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<TargetGroupState>(body, Json)!;
    }

    [Fact]
    public async Task A_group_is_stored_and_read_back_and_an_unset_group_reads_as_the_default()
    {
        var client = CreateAuthenticatedClient();
        try
        {
            var cleared = await ReadAsync(await client.PutAsJsonAsync(TargetGroup, new { group = (int?)null }));
            cleared.Group.Should().Be(TargetGroups.Default);
            cleared.Default.Should().Be(TargetGroups.Default);
            cleared.Choices.Select(c => c.Group).Should().Equal(TargetGroups.Choices);

            var stored = await ReadAsync(await client.PutAsJsonAsync(TargetGroup, new { group = (int)DiabetesPopulation.PregnancyType1 }));
            stored.Group.Should().Be(DiabetesPopulation.PregnancyType1);

            var read = await ReadAsync(await client.GetAsync(TargetGroup));
            read.Group.Should().Be(DiabetesPopulation.PregnancyType1);
            var pregnancy = read.Choices.Single(c => c.Group == DiabetesPopulation.PregnancyType1).Targets;
            (pregnancy.TargetLow, pregnancy.TargetHigh, pregnancy.TargetTIR).Should().Be((63, 140, 70));
        }
        finally
        {
            await client.PutAsJsonAsync(TargetGroup, new { group = (int?)null });
        }
    }

    [Theory]
    [InlineData((int)DiabetesPopulation.Type2Adult)]
    [InlineData((int)DiabetesPopulation.Type1Pediatric)]
    [InlineData(99)]
    public async Task A_value_a_person_cannot_choose_is_a_bad_request_and_changes_nothing(int group)
    {
        var client = CreateAuthenticatedClient();

        var refused = await client.PutAsJsonAsync(TargetGroup, new { group });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
        (await ReadAsync(await client.GetAsync(TargetGroup))).Group.Should().Be(TargetGroups.Default);
    }

    [Fact]
    public async Task A_report_reader_reads_the_group_but_cannot_change_it()
    {
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, Fixture.TenantId, "Target Group Reader", [Scope.GlucoseRead, Scope.ReportsRead]);
        using var reader = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);

        (await ReadAsync(await reader.GetAsync(TargetGroup))).Group.Should().Be(TargetGroups.Default);
        (await reader.PutAsJsonAsync(TargetGroup, new { group = (int)DiabetesPopulation.Elderly }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ReadAsync(await CreateAuthenticatedClient().GetAsync(TargetGroup))).Group.Should().Be(TargetGroups.Default);
    }
}
