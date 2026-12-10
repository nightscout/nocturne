using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Reports;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// The People overview's goals over HTTP on the apex against the real database, for a caregiver who follows two
/// people: each person carries only the goals of their own site, judged on their own readings, a site the caregiver does
/// not follow gives nothing, a caregiver limited to 24 hours gets the goals with the reason and no progress, and one
/// without reports read gets none.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class PeopleGoalsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    /// <summary>Thirty days of five-minute readings: the 14 days of a goal and the 14 before are both full.</summary>
    private const int ReadingsEach = 30 * 288;

    private static readonly string[] Caretaker = [.. RoleSeeds.Permissions[RoleSeeds.Caretaker]];

    [Fact]
    public async Task The_overview_across_two_tenants_keeps_each_tenants_goals_apart()
    {
        var owner = await SeedOwnerAsync();
        var caregiver = await SeedBareSubjectAsync("Goals Caregiver");
        var inRange = await SeedSiteAsync(owner, "steady", mgdl: 120);
        var low = await SeedSiteAsync(owner, "low", mgdl: 60);
        var unfollowed = await SeedSiteAsync(owner, "unfollowed", mgdl: 120);
        await FollowAsync(caregiver, inRange, Caretaker);
        await FollowAsync(caregiver, low, Caretaker);
        var steadyGoal = await SetGoalAsync(inRange, owner, "timeInRangePercent", GoalComparison.AtLeast, 70);
        var lowTimeBelow = await SetGoalAsync(low, owner, "timeBelow", GoalComparison.AtMost, 4);
        var lowTimeInRange = await SetGoalAsync(low, owner, "timeInRangePercent", GoalComparison.AtLeast, 70);
        var strangerGoal = await SetGoalAsync(unfollowed, owner, "timeInRangePercent", GoalComparison.AtLeast, 70);
        using var client = await SessionAtApexAsync(caregiver);

        var cold = await OverviewAsync(client, goals: true);
        await Fixture.Services.GetRequiredService<FlagFactReads>().WhenIdleAsync();
        var warm = await OverviewAsync(client, goals: true);
        var without = await OverviewAsync(client, goals: false);

        cold.GetProperty("peopleWithRulesPending").GetInt32().Should().Be(0, "goals still being read are not rules still being checked");
        GoalsOf(cold, inRange).GetProperty("state").GetString().Should().Be("Pending", "a cold read answers before any figure is read");
        GoalsOf(cold, low).GetProperty("state").GetString().Should().Be("Pending");
        warm.GetProperty("peopleWithRulesPending").GetInt32().Should().Be(0);

        var steady = GoalsOf(warm, inRange);
        steady.GetProperty("state").GetString().Should().Be("Judged");
        Ids(steady).Should().Equal(steadyGoal);
        (steady.GetProperty("met").GetInt32(), steady.GetProperty("judged").GetInt32(), steady.GetProperty("notJudged").GetInt32())
            .Should().Be((1, 1, 0));
        var steadyProgress = steady.GetProperty("goals")[0].GetProperty("progress");
        steadyProgress.GetProperty("value").GetDouble().Should().Be(100);
        steadyProgress.GetProperty("distance").GetDouble().Should().Be(30);
        steadyProgress.GetProperty("change").GetDouble().Should().Be(0);

        var other = GoalsOf(warm, low);
        Ids(other).Should().Equal(lowTimeBelow, lowTimeInRange);
        (other.GetProperty("met").GetInt32(), other.GetProperty("judged").GetInt32()).Should().Be((0, 2));
        other.GetProperty("goals")[0].GetProperty("progress").GetProperty("value").GetDouble().Should().Be(100, "every reading of the site is low");
        other.GetProperty("goals")[1].GetProperty("progress").GetProperty("distance").GetDouble().Should().Be(-70);

        warm.GetRawText().Should().NotContain(strangerGoal.ToString(), "a site the caregiver does not follow gives nothing");
        without.GetProperty("tenants").EnumerateArray().Select(HasGoals).Should().Equal(false, false);

        var person = await client.GetFromJsonAsync<JsonElement>($"/api/v4/me/tenants/overview/person?tenantId={low}&goals=true");
        Ids(person.GetProperty("person").GetProperty("goals")).Should().Equal(lowTimeBelow, lowTimeInRange);
    }

    [Fact]
    public async Task A_caregiver_limited_to_24_hours_gets_the_goals_with_the_reason_and_one_without_reports_read_gets_none()
    {
        var owner = await SeedOwnerAsync();
        var limited = await SeedBareSubjectAsync("Goals Limited");
        var glucoseOnly = await SeedBareSubjectAsync("Goals Glucose Only");
        var site = await SeedSiteAsync(owner, "clamped", mgdl: 120);
        await FollowAsync(limited, site, Caretaker, limitTo24Hours: true);
        await FollowAsync(glucoseOnly, site, [Scope.GlucoseRead]);
        var goal = await SetGoalAsync(site, owner, "timeInRangePercent", GoalComparison.AtLeast, 70);
        using var limitedClient = await SessionAtApexAsync(limited);
        using var glucoseClient = await SessionAtApexAsync(glucoseOnly);

        var asLimited = await OverviewAsync(limitedClient, goals: true);
        await Fixture.Services.GetRequiredService<FlagFactReads>().WhenIdleAsync();
        var asGlucoseOnly = await OverviewAsync(glucoseClient, goals: true);

        asLimited.GetProperty("peopleWithRulesPending").GetInt32().Should().Be(0, "nothing is read for a reader limited to 24 hours");
        var goals = GoalsOf(asLimited, site);
        Ids(goals).Should().Equal(goal);
        var view = goals.GetProperty("goals")[0];
        view.GetProperty("uncheckable").GetString().Should().Be("HistoryLimited");
        view.GetProperty("progress").ValueKind.Should().Be(JsonValueKind.Null);
        (goals.GetProperty("met").GetInt32(), goals.GetProperty("judged").GetInt32(), goals.GetProperty("notJudged").GetInt32())
            .Should().Be((0, 0, 1));

        var item = asGlucoseOnly.GetProperty("tenants").EnumerateArray().Single(t => t.GetProperty("tenantId").GetGuid() == site);
        HasGoals(item).Should().BeFalse();
        asGlucoseOnly.GetRawText().Should().NotContain(goal.ToString());
    }

    private static async Task<JsonElement> OverviewAsync(HttpClient client, bool goals)
    {
        var response = await client.PostAsJsonAsync("/api/v4/me/tenants/overview", new { rules = "Fixed", goals });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static bool HasGoals(JsonElement item) =>
        item.TryGetProperty("goals", out var goals) && goals.ValueKind != JsonValueKind.Null;

    private static JsonElement GoalsOf(JsonElement overview, Guid site) =>
        overview.GetProperty("tenants").EnumerateArray().Single(t => t.GetProperty("tenantId").GetGuid() == site).GetProperty("goals");

    private static IEnumerable<Guid> Ids(JsonElement goals) =>
        goals.GetProperty("goals").EnumerateArray().Select(g => g.GetProperty("id").GetGuid());

    /// <summary>A site of <paramref name="owner"/> whose every reading of the last 30 days is <paramref name="mgdl"/>.</summary>
    private async Task<Guid> SeedSiteAsync(Guid owner, string name, int mgdl)
    {
        var slug = $"{name}-{Guid.NewGuid().ToString("N")[..6]}";
        Guid site;
        using (var scope = Fixture.Services.CreateScope())
            site = (await scope.ServiceProvider.GetRequiredService<ITenantService>().CreateWithOwnerAsync(slug, slug, owner, null, default)).Id;

        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(site);
        await conn.ExecuteAsync("""
            INSERT INTO sensor_glucose (id, tenant_id, "timestamp", mgdl)
            SELECT gen_random_uuid(), @site, @newest - make_interval(mins => 5 * g), @mgdl
            FROM generate_series(0, @count - 1) AS g;
            """,
            ("site", site), ("newest", DateTime.UtcNow.AddMinutes(-10)), ("mgdl", mgdl), ("count", ReadingsEach));
        return site;
    }

    /// <summary>A goal on <paramref name="site"/>, set by its owner through the site's own goal store, in force at once.</summary>
    private async Task<Guid> SetGoalAsync(Guid site, Guid owner, string field, GoalComparison comparison, double value)
    {
        await using var scope = TenantJobScope.Open(Fixture.Services, new TenantContext(site, "site", "Site", true, false), "test");
        var written = await scope.ServiceProvider.GetRequiredService<IGoalRepository>().CreateAsync(
            new GoalDraft("glucose_statistics", field, 14, comparison, value, null, null), owner, byOwner: true, DateTime.UtcNow, default);
        written.Change.Should().Be(GoalChange.Changed);
        return written.Goal!.Id;
    }

    private async Task FollowAsync(Guid subject, Guid site, string[] permissions, bool limitTo24Hours = false)
    {
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync("""
            INSERT INTO tenant_members (id, tenant_id, subject_id, direct_permissions, sys_created_at, sys_updated_at, limit_to_24_hours)
            VALUES (gen_random_uuid(), @site, @subject, @permissions::jsonb, now(), now(), @limited);
            """,
            ("site", site), ("subject", subject), ("permissions", JsonSerializer.Serialize(permissions)), ("limited", limitTo24Hours));
    }

    private async Task<HttpClient> SessionAtApexAsync(Guid subject)
    {
        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject));
        return client;
    }

    /// <summary>The owner of every site, with a passkey, without which their sites answer only with the setup gate.</summary>
    private async Task<Guid> SeedOwnerAsync()
    {
        var owner = await SeedBareSubjectAsync("Goals Site Owner");
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync("""
            INSERT INTO passkey_credentials (id, subject_id, credential_id, public_key, sign_count, transports, label, created_at)
            VALUES (@id, @subject, @credential, @credential, 0, '{}', 'goals owner', now());
            """, ("id", Guid.CreateVersion7()), ("subject", owner), ("credential", Guid.NewGuid().ToByteArray()));
        return owner;
    }

    private async Task<Guid> SeedBareSubjectAsync(string name)
    {
        var subject = Guid.CreateVersion7();
        await using var conn = await OpenPostgresAsync();
        await conn.ExecuteAsync("""
            INSERT INTO subjects (id, name, is_active, is_system_subject, created_at, updated_at, approval_status)
            VALUES (@id, @name, true, false, now(), now(), 'Approved');
            """, ("id", subject), ("name", name));
        return subject;
    }
}
