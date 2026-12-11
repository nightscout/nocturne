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

    private static async Task ShouldBeRefusedByModelValidationAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonDocument.Parse(body).RootElement.TryGetProperty("errors", out var errors).Should().BeTrue("the value is refused before the action reads it: {0}", body);
        errors.EnumerateObject().Select(e => e.Name)
            .Should().Contain(name => name.Contains("population", StringComparison.OrdinalIgnoreCase), "the population is what is refused: {0}", body);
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
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(99)]
    public async Task A_value_a_person_cannot_choose_is_a_bad_request_and_changes_nothing(int group)
    {
        var client = CreateAuthenticatedClient();

        var refused = await client.PutAsJsonAsync(TargetGroup, new { group });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
        (await ReadAsync(await client.GetAsync(TargetGroup))).Group.Should().Be(TargetGroups.Default);
    }

    [Theory]
    [InlineData("/api/v4/statistics/clinical-targets/1")]
    [InlineData("/api/v4/statistics/clinical-targets/2")]
    [InlineData("/api/v4/statistics/clinical-targets/99")]
    [InlineData("/api/v4/statistics/clinical-targets/Type2Adult")]
    [InlineData("/api/v4/statistics/clinical-targets/Type1Pediatric")]
    [InlineData("/api/v4/statistics/range-analytics?startDate=2026-01-01T00:00:00Z&endDate=2026-01-02T00:00:00Z&population=1")]
    [InlineData("/api/v4/statistics/range-analytics?startDate=2026-01-01T00:00:00Z&endDate=2026-01-02T00:00:00Z&population=99")]
    public async Task A_population_that_is_not_defined_is_a_bad_request_in_a_route_or_a_query(string url)
    {
        var refused = await CreateAuthenticatedClient().GetAsync(url);

        await ShouldBeRefusedByModelValidationAsync(refused);
    }

    [Theory]
    [InlineData("/api/v4/statistics/extended-analytics", 1)]
    [InlineData("/api/v4/statistics/extended-analytics", 99)]
    public async Task A_population_that_is_not_defined_is_a_bad_request_in_a_body(string url, int population)
    {
        var refused = await CreateAuthenticatedClient().PostAsJsonAsync(url, new { population });

        await ShouldBeRefusedByModelValidationAsync(refused);
    }

    [Fact]
    public async Task A_population_in_the_clinical_assessment_body_is_ignored()
    {
        var response = await CreateAuthenticatedClient().PostAsJsonAsync(
            "/api/v4/statistics/clinical-assessment", new { population = 99 });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("3")]
    [InlineData("Elderly")]
    public async Task A_defined_population_is_read_by_number_and_by_name(string population)
    {
        var response = await CreateAuthenticatedClient().GetAsync($"/api/v4/statistics/clinical-targets/{population}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var targets = JsonSerializer.Deserialize<ClinicalTargets>(body, Json)!;
        targets.Should().BeEquivalentTo(ClinicalTargets.ForPopulation(DiabetesPopulation.Elderly));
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
