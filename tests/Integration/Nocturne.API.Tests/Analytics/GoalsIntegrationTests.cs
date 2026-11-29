using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Analytics;

/// <summary>
/// A person's goals over HTTP on the tenant against the real database: an owner sets and a member with
/// <c>goals.write</c> proposes; a goal is refused with the field named; only an owner accepts; of several waiting next
/// steps only the first accepted takes effect; and a 24-hour reader sees no reached date.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class GoalsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Goals = "/api/v4/goals";

    private static object TimeInRange(double value) =>
        new { dataset = "glucose_statistics", field = "timeInRangePercent", days = 14, comparison = "AtLeast", value };

    [Fact]
    public async Task An_owner_sets_a_goal_and_a_member_proposes_one_that_the_owner_accepts()
    {
        using var owner = await OwnerClientAsync("Goal Owner");
        using var member = await MemberClientAsync("Goal Member", [Scope.GlucoseRead, Scope.ReportsRead, Scope.GoalsWrite]);

        var set = await owner.PostAsJsonAsync(Goals, TimeInRange(70));
        set.StatusCode.Should().Be(HttpStatusCode.Created);
        (await set.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString().Should().Be("Active");

        var proposed = await member.PostAsJsonAsync(Goals,
            new { dataset = "glucose_statistics", field = "cv", days = 14, comparison = "AtMost", value = 36 });
        proposed.StatusCode.Should().Be(HttpStatusCode.Created);
        var proposal = await proposed.Content.ReadFromJsonAsync<JsonElement>();
        proposal.GetProperty("state").GetString().Should().Be("Proposed");
        var proposalId = proposal.GetProperty("id").GetGuid();

        var asMember = await member.GetFromJsonAsync<JsonElement>(Goals);
        asMember.GetProperty("canSet").GetBoolean().Should().BeFalse();
        asMember.GetProperty("canPropose").GetBoolean().Should().BeTrue();
        asMember.GetProperty("goals").GetArrayLength().Should().Be(2);

        var refused = await member.PostAsync($"{Goals}/{proposalId}/accept", null);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("goal_owner_only");

        var accepted = await owner.PostAsync($"{Goals}/{proposalId}/accept", null);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString().Should().Be("Active");

        var asOwner = await owner.GetFromJsonAsync<JsonElement>(Goals);
        asOwner.GetProperty("canSet").GetBoolean().Should().BeTrue();
        asOwner.GetProperty("canPropose").GetBoolean().Should().BeFalse();
        asOwner.GetProperty("goals").EnumerateArray().Select(g => g.GetProperty("state").GetString())
            .Should().Equal("Active", "Active");
    }

    public static TheoryData<string, string, object> Refusals => new()
    {
        { "an unknown fact", "field", new { dataset = "glucose_statistics", field = "noSuchFact", days = 14, comparison = "AtLeast", value = 70 } },
        { "a live fact", "field", new { dataset = "current_status", field = "hoursSinceReading", days = 14, comparison = "AtMost", value = 2 } },
        { "no days", "days", new { dataset = "glucose_statistics", field = "timeInRangePercent", days = 0, comparison = "AtLeast", value = 70 } },
        { "more than 90 days", "days", new { dataset = "glucose_statistics", field = "timeInRangePercent", days = 91, comparison = "AtLeast", value = 70 } },
        { "a percent over 100", "value", new { dataset = "glucose_statistics", field = "timeInRangePercent", days = 14, comparison = "AtLeast", value = 101 } },
        { "a negative value", "value", new { dataset = "glucose_statistics", field = "mean", days = 14, comparison = "AtMost", value = -1 } },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task A_refused_goal_names_its_field_and_is_not_stored(string because, string key, object body)
    {
        using var owner = await OwnerClientAsync("Goal Refused");

        var response = await owner.PostAsJsonAsync(Goals, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, because);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").EnumerateObject()
            .Select(p => p.Name).Should().Equal([key], because);
        (await owner.GetFromJsonAsync<JsonElement>(Goals)).GetProperty("goals").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_member_without_goals_write_cannot_propose()
    {
        using var member = await MemberClientAsync("Goal Reader", [Scope.GlucoseRead, Scope.ReportsRead]);

        (await member.PostAsJsonAsync(Goals, TimeInRange(70))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var listed = await member.GetFromJsonAsync<JsonElement>(Goals);
        listed.GetProperty("canSet").GetBoolean().Should().BeFalse();
        listed.GetProperty("canPropose").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Of_two_waiting_next_steps_only_the_first_accepted_takes_effect()
    {
        using var owner = await OwnerClientAsync("Goal Steps Owner");
        using var member = await MemberClientAsync("Goal Steps Member", [Scope.GlucoseRead, Scope.ReportsRead, Scope.GoalsWrite]);

        var first = await IdOfAsync(await owner.PostAsJsonAsync(Goals, TimeInRange(70)));

        var plain = await member.PostAsJsonAsync(Goals, TimeInRange(75));
        plain.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await plain.Content.ReadAsStringAsync()).Should().Contain("goal_active_for_fact");

        object Step(double value) => new { days = 14, comparison = "AtLeast", value };
        var stepA = await IdOfAsync(await member.PostAsJsonAsync($"{Goals}/{first}/next-step", Step(72)));
        var stepB = await IdOfAsync(await member.PostAsJsonAsync($"{Goals}/{first}/next-step", Step(75)));

        (await owner.PostAsync($"{Goals}/{stepA}/accept", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var second = await owner.PostAsync($"{Goals}/{stepB}/accept", null);

        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await second.Content.ReadAsStringAsync()).Should().Contain("goal_predecessor_replaced");
        var states = (await owner.GetFromJsonAsync<JsonElement>(Goals)).GetProperty("goals").EnumerateArray()
            .ToDictionary(g => g.GetProperty("id").GetGuid(), g => g.GetProperty("state").GetString());
        states.Should().Equal(new Dictionary<Guid, string?>
        {
            [first] = "Retired",
            [stepA] = "Active",
            [stepB] = "Proposed",
        });
    }

    [Fact]
    public async Task A_24_hour_reader_sees_no_reached_date_and_no_progress()
    {
        using var owner = await OwnerClientAsync("Goal Clamp Owner");
        var goal = await IdOfAsync(await owner.PostAsJsonAsync(Goals, TimeInRange(70)));
        await WithTenantScopeAsync(sp => sp.GetRequiredService<IGoalRepository>()
            .RecordReachedAsync(goal, DateTime.UtcNow, CancellationToken.None));
        using var clamped = await CreateHistoryClampedClientAsync("Goal Clamped Reader");

        var asOwner = (await owner.GetFromJsonAsync<JsonElement>(Goals)).GetProperty("goals")[0];
        var asClamped = (await clamped.GetFromJsonAsync<JsonElement>(Goals)).GetProperty("goals")[0];

        asOwner.GetProperty("reachedAt").ValueKind.Should().Be(JsonValueKind.String);
        Kinds(asOwner).Should().Contain("Reached");
        asClamped.GetProperty("state").GetString().Should().Be("Active");
        asClamped.GetProperty("reachedAt").ValueKind.Should().Be(JsonValueKind.Null);
        Kinds(asClamped).Should().NotContain("Reached");
        asClamped.GetProperty("uncheckable").GetString().Should().Be("HistoryLimited");
        asClamped.GetProperty("progress").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static IEnumerable<string?> Kinds(JsonElement goal) =>
        goal.GetProperty("record").EnumerateArray().Select(e => e.GetProperty("kind").GetString());

    private static async Task<Guid> IdOfAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>A member holding the site's Owner role, whose token carries every scope.</summary>
    private async Task<HttpClient> OwnerClientAsync(string name)
    {
        await using var conn = await OpenPostgresAsync();
        var (subject, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, name);
        var ownerRole = await AuthTestHelpers.GetTenantRoleIdAsync(conn, Fixture.TenantId, RoleSeeds.Owner);
        await conn.ExecuteAsync(
            """
            INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id)
            SELECT gen_random_uuid(), id, @roleId FROM tenant_members WHERE tenant_id = @tenantId AND subject_id = @subjectId;
            """,
            ("subjectId", subject), ("tenantId", Fixture.TenantId), ("roleId", ownerRole));
        return AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
    }

    private async Task<HttpClient> MemberClientAsync(string name, IReadOnlyList<string> permissions)
    {
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, name, permissions);
        return AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
    }
}
