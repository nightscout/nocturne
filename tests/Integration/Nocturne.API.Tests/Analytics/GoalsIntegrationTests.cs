using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// <c>goals.write</c> proposes, as does an owner's credential that holds it without full access; a goal is refused with
/// the field named; only an owner accepts; of several waiting next steps only the first accepted takes effect; a 24-hour
/// reader sees no reached date and a replaced goal as replaced; the facts say which the caller may check and which
/// have a goal in force; a share link and a guest link are refused the figure; a custom
/// report draws the goals as steps; and the Goals page's spec draws a fact each week and its goal on one chart.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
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
    public async Task An_owners_credential_holding_goals_write_without_full_access_only_proposes()
    {
        using var owner = await OwnerClientAsync("Goal Narrow Owner Setter");
        using var narrow = await OwnerClientAsync(
            "Goal Narrow Owner", [Scope.GlucoseRead, Scope.ReportsRead, Scope.GoalsWrite]);
        var active = await IdOfAsync(await owner.PostAsJsonAsync(Goals, TimeInRange(70)));

        var proposed = await narrow.PostAsJsonAsync(Goals,
            new { dataset = "glucose_statistics", field = "cv", days = 14, comparison = "AtMost", value = 36 });
        proposed.StatusCode.Should().Be(HttpStatusCode.Created);
        var proposal = await proposed.Content.ReadFromJsonAsync<JsonElement>();
        proposal.GetProperty("state").GetString().Should().Be("Proposed");
        var proposalId = proposal.GetProperty("id").GetGuid();

        foreach (var answer in new[] { $"{proposalId}/accept", $"{proposalId}/decline", $"{active}/retire" })
        {
            var refused = await narrow.PostAsync($"{Goals}/{answer}", null);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, answer);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("goal_owner_only", answer);
        }

        var listed = await narrow.GetFromJsonAsync<JsonElement>(Goals);
        listed.GetProperty("canSet").GetBoolean().Should().BeFalse();
        listed.GetProperty("canPropose").GetBoolean().Should().BeTrue();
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

    [Fact]
    public async Task A_24_hour_reader_sees_a_goal_replaced_by_a_next_step_as_replaced_whether_or_not_it_was_reached()
    {
        using var owner = await OwnerClientAsync("Goal Replaced Owner");
        var reached = await IdOfAsync(await owner.PostAsJsonAsync(Goals, TimeInRange(70)));
        var unreached = await IdOfAsync(await owner.PostAsJsonAsync(Goals,
            new { dataset = "glucose_statistics", field = "cv", days = 14, comparison = "AtMost", value = 36 }));
        await WithTenantScopeAsync(sp => sp.GetRequiredService<IGoalRepository>()
            .RecordReachedAsync(reached, DateTime.UtcNow, CancellationToken.None));
        object Step(string comparison, double value) => new { days = 14, comparison, value };
        await IdOfAsync(await owner.PostAsJsonAsync($"{Goals}/{reached}/next-step", Step("AtLeast", 75)));
        await IdOfAsync(await owner.PostAsJsonAsync($"{Goals}/{unreached}/next-step", Step("AtMost", 33)));
        using var clamped = await CreateHistoryClampedClientAsync("Goal Replaced Clamped Reader");

        JsonElement ById(JsonElement list, Guid id) =>
            list.GetProperty("goals").EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == id);
        var asOwner = await owner.GetFromJsonAsync<JsonElement>(Goals);
        var asClamped = await clamped.GetFromJsonAsync<JsonElement>(Goals);

        ById(asOwner, reached).GetProperty("state").GetString().Should().Be("Reached");
        ById(asOwner, unreached).GetProperty("state").GetString().Should().Be("Retired");
        foreach (var id in new[] { reached, unreached })
        {
            var goal = ById(asClamped, id);
            goal.GetProperty("state").GetString().Should().Be("Replaced");
            Kinds(goal).Should().Equal("Replaced", "Set");
            goal.GetProperty("reachedAt").ValueKind.Should().Be(JsonValueKind.Null);
        }
    }

    [Fact]
    public async Task The_facts_say_which_fields_the_caller_may_check()
    {
        using var reader = await MemberClientAsync("Goal Facts Reader", [Scope.ReportsRead]);
        using var clamped = await CreateHistoryClampedClientAsync("Goal Facts Clamped");

        var facts = await reader.GetFromJsonAsync<JsonElement>($"{Goals}/facts");
        var timeInRange = facts.GetProperty("facts").EnumerateArray().Single(f =>
            f.GetProperty("fact").GetProperty("dataset").GetString() == "glucose_statistics"
            && f.GetProperty("fact").GetProperty("field").GetProperty("name").GetString() == "timeInRangePercent").GetProperty("fact");

        timeInRange.GetProperty("field").GetProperty("permitted").GetBoolean().Should().BeFalse();
        timeInRange.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).Should().Contain(Scope.GlucoseRead);
        facts.GetProperty("historyLimited").GetBoolean().Should().BeFalse();
        (await clamped.GetFromJsonAsync<JsonElement>($"{Goals}/facts")).GetProperty("historyLimited").GetBoolean()
            .Should().BeTrue();
    }

    [Fact]
    public async Task The_facts_name_the_goal_in_force_on_each_and_the_list_says_why_a_reader_cannot_set_or_accept()
    {
        using var owner = await OwnerClientAsync("Goal In Force Owner");
        using var narrow = await OwnerClientAsync("Goal In Force Narrow Owner", [Scope.GlucoseRead, Scope.ReportsRead, Scope.GoalsWrite]);
        using var member = await MemberClientAsync("Goal In Force Member", [Scope.GlucoseRead, Scope.ReportsRead, Scope.GoalsWrite]);
        var active = await IdOfAsync(await owner.PostAsJsonAsync(Goals, TimeInRange(70)));
        var proposal = await IdOfAsync(await member.PostAsJsonAsync(Goals,
            new { dataset = "glucose_statistics", field = "cv", days = 14, comparison = "AtMost", value = 36 }));

        var facts = (await member.GetFromJsonAsync<JsonElement>($"{Goals}/facts")).GetProperty("facts").EnumerateArray()
            .Where(f => f.GetProperty("fact").GetProperty("dataset").GetString() == "glucose_statistics")
            .ToDictionary(f => f.GetProperty("fact").GetProperty("field").GetProperty("name").GetString()!, f => f.GetProperty("goalInForceId"));
        var asOwner = await owner.GetFromJsonAsync<JsonElement>(Goals);
        var asNarrow = await narrow.GetFromJsonAsync<JsonElement>(Goals);
        var asMember = await member.GetFromJsonAsync<JsonElement>(Goals);

        facts["timeInRangePercent"].GetGuid().Should().Be(active);
        facts["cv"].ValueKind.Should().Be(JsonValueKind.Null, "a proposal is not in force");
        asOwner.GetProperty("cannotSet").ValueKind.Should().Be(JsonValueKind.Null);
        asNarrow.GetProperty("cannotSet").GetString().Should().Be("OwnerNeedsOwnSession");
        asMember.GetProperty("cannotSet").GetString().Should().Be("NotOwner");
        CannotAccept(asOwner, proposal).ValueKind.Should().Be(JsonValueKind.Null);
        CannotAccept(asOwner, active).GetString().Should().Be("NotProposed");
        CannotAccept(asNarrow, proposal).GetString().Should().Be("NotOwner");
        CannotAccept(asMember, proposal).GetString().Should().Be("NotOwner");
        CanAccept(asOwner, proposal).Should().BeTrue();
        CanAccept(asNarrow, proposal).Should().BeFalse("the reader cannot, whatever an owner could");
        CanAccept(asMember, proposal).Should().BeFalse();

        static bool CanAccept(JsonElement listed, Guid id) =>
            listed.GetProperty("goals").EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == id).GetProperty("canAccept").GetBoolean();

        static JsonElement CannotAccept(JsonElement listed, Guid id) =>
            listed.GetProperty("goals").EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == id).GetProperty("cannotAccept");
    }

    [Fact]
    public async Task A_share_link_and_a_guest_link_are_refused_the_figure()
    {
        const string figure = $"{Goals}/figure?dataset=glucose_statistics&field=timeInRangePercent&days=14";
        string[] scopes = [Scope.GlucoseRead, Scope.ReportsRead];
        using var owner = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));

        var link = await (await owner.PostAsync("/api/v4/share/rotate", null))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        (await owner.PutAsJsonAsync("/api/v4/share/scopes", new { scopes })).EnsureSuccessStatusCode();
        using var share = Fixture.CreateApexClient();
        share.DefaultRequestHeaders.Host = new Uri(link.GetProperty("url").GetString()!).Authority;

        var created = await (await owner.PostAsJsonAsync("/api/v4/guest-links", new { label = "Goal figure", scopes }))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
        using var guest = Fixture.CreateHttpClient(new HttpClientHandler { UseCookies = true });
        (await guest.PostAsJsonAsync("/api/v4/guest-links/activate", new { code = created.GetProperty("code").GetString() }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await owner.GetAsync(figure)).StatusCode.Should().Be(HttpStatusCode.OK, "the owner reads the figure the links are refused");
        (await share.GetAsync(figure)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a share link holds reports.read and has no account");
        (await guest.GetAsync(figure)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a guest link holds reports.read and has no account");
    }

    [Fact]
    public async Task The_figure_of_a_fact_is_read_for_the_caller_and_stores_nothing()
    {
        const string figure = $"{Goals}/figure?dataset=glucose_statistics&field=timeInRangePercent&days=14";
        using var owner = await OwnerClientAsync("Goal Figure Owner");
        using var reader = await MemberClientAsync("Goal Figure Reader", [Scope.ReportsRead]);
        using var clamped = await CreateHistoryClampedClientAsync("Goal Figure Clamped");

        var asOwner = await owner.GetFromJsonAsync<JsonElement>(figure);
        var asReader = await reader.GetFromJsonAsync<JsonElement>(figure);
        var asClamped = await clamped.GetFromJsonAsync<JsonElement>(figure);
        var refused = await owner.GetAsync($"{Goals}/figure?dataset=glucose_statistics&field=timeInRangePercent&days=91");

        asOwner.GetProperty("uncheckable").ValueKind.Should().Be(JsonValueKind.Null);
        asOwner.GetProperty("data").GetString().Should().Be("NoData", "the site holds no glucose");
        asOwner.GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);
        asOwner.GetProperty("period").ValueKind.Should().Be(JsonValueKind.Object);
        asOwner.GetProperty("unit").GetString().Should().Be("%");
        asOwner.GetProperty("scaleMax").GetDouble().Should().Be(100);
        asOwner.GetProperty("range").GetProperty("low").GetDouble().Should().Be(70);
        asOwner.GetProperty("range").GetProperty("high").GetDouble().Should().Be(180);
        asReader.GetProperty("uncheckable").GetString().Should().Be("MissingScope");
        asReader.GetProperty("missingScope").GetString().Should().Be(Scope.GlucoseRead);
        asReader.GetProperty("data").ValueKind.Should().Be(JsonValueKind.Null);
        asClamped.GetProperty("uncheckable").GetString().Should().Be("HistoryLimited");
        asClamped.GetProperty("period").ValueKind.Should().Be(JsonValueKind.Null);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").EnumerateObject()
            .Select(p => p.Name).Should().Equal("days");
        (await owner.GetFromJsonAsync<JsonElement>(Goals)).GetProperty("goals").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_custom_report_draws_the_goals_as_steps_and_a_24_hour_reader_gets_no_reached_date()
    {
        using var owner = await OwnerClientAsync("Goal Report Owner");
        var goal = await IdOfAsync(await owner.PostAsJsonAsync(Goals, TimeInRange(70)));
        await WithTenantScopeAsync(sp => sp.GetRequiredService<IGoalRepository>()
            .RecordReachedAsync(goal, DateTime.UtcNow, CancellationToken.None));
        await owner.PostAsJsonAsync(Goals, new { dataset = "glucose_statistics", field = "cv", days = 14, comparison = "AtMost", value = 36 });
        using var clamped = await CreateHistoryClampedClientAsync("Goal Report Clamped Reader");
        var spec = new
        {
            version = 1,
            range = new { hours = 720 },
            panels = new[]
            {
                new
                {
                    kind = "chart",
                    tracks = new[]
                    {
                        new
                        {
                            layers = new[]
                            {
                                new
                                {
                                    dataset = new { name = "goals", fact = new { dataset = "glucose_statistics", field = "timeInRangePercent" } },
                                    mark = "steps",
                                },
                            },
                        },
                    },
                },
            },
        };

        async Task<JsonElement> StepsAsync(HttpClient client)
        {
            var response = await client.PostAsJsonAsync("/api/v4/reports/custom/run", new { spec });
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
            body.GetProperty("errors").GetArrayLength().Should().Be(0, body.ToString());
            var layer = body.GetProperty("result").GetProperty("panels")[0].GetProperty("tracks")[0].GetProperty("layers")[0];
            layer.GetProperty("status").GetString().Should().Be("ok", body.ToString());
            return layer;
        }

        var asOwner = await StepsAsync(owner);
        var row = asOwner.GetProperty("rows").EnumerateArray().Single();
        asOwner.GetProperty("mark").GetString().Should().Be("steps");
        asOwner.GetProperty("unit").GetString().Should().Be("%");
        row.GetProperty("timeInRangePercent").GetDouble().Should().Be(70);
        row.GetProperty("reached").ValueKind.Should().Be(JsonValueKind.Number);

        var clampedRow = (await StepsAsync(clamped)).GetProperty("rows").EnumerateArray().Single();
        clampedRow.GetProperty("timeInRangePercent").GetDouble().Should().Be(70);
        clampedRow.GetProperty("reached").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Goals_without_progress_state_their_terms_and_write_no_read_audit_row()
    {
        using var owner = await OwnerClientAsync("Goal Terms Owner");
        await IdOfAsync(await owner.PostAsJsonAsync(Goals, TimeInRange(60)));
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        (await owner.PostAsJsonAsync("/api/v1/entries", new[]
        {
            new { type = "sgv", sgv = 120, direction = "Flat", date = at.ToUnixTimeMilliseconds(), dateString = at.UtcDateTime.ToString("o") },
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await owner.PutAsJsonAsync("/api/v4/audit/config", new { readAuditEnabled = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        try
        {
            var since = DateTime.UtcNow;
            var terms = (await owner.GetFromJsonAsync<JsonElement>($"{Goals}?progress=false")).GetProperty("goals")[0];
            await Task.Delay(1500);
            var judged = (await owner.GetFromJsonAsync<JsonElement>(Goals)).GetProperty("goals")[0];

            terms.GetProperty("state").GetString().Should().Be("Active");
            terms.GetProperty("value").GetDouble().Should().Be(60);
            terms.GetProperty("unit").GetString().Should().Be("%");
            terms.GetProperty("uncheckable").ValueKind.Should().Be(JsonValueKind.Null);
            terms.GetProperty("progress").ValueKind.Should().Be(JsonValueKind.Null);
            judged.GetProperty("progress").ValueKind.Should().Be(JsonValueKind.Object);

            async Task<IReadOnlyList<string>> RowsAsync()
            {
                await using var conn = await OpenPostgresAsync();
                await conn.PinTenantAsync(Fixture.TenantId);
                return await conn.QueryAsync(
                    "SELECT endpoint FROM read_access_log WHERE endpoint = @endpoint AND created_at >= @since;",
                    reader => reader.GetString(0), ("endpoint", "service:goals"), ("since", since));
            }

            await Eventually.ValueAsync(
                "the judged read's audit row",
                async () => (await RowsAsync()) is { Count: > 0 } found ? found : null,
                step: TimeSpan.FromMilliseconds(250));
            await Task.Delay(1500);
            (await RowsAsync()).Should().ContainSingle("the judged read writes its row; the terms alone write none");
        }
        finally
        {
            (await owner.PutAsJsonAsync("/api/v4/audit/config", new { readAuditEnabled = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    /// <summary>
    /// The spec the Goals page sends for a goal's trajectory, as the web's <c>goal-trajectory-spec.test.ts</c> keeps it
    /// in <c>goal-trajectory-spec.fixture.json</c>, with this test's goal and the fixture's own span, ending now. The
    /// fixture holds the longest range the page sends, 183 days to the millisecond, so the validator takes the limit.
    /// </summary>
    [Fact]
    public async Task The_goals_page_spec_draws_time_in_range_each_week_and_its_goal_as_steps_on_one_chart()
    {
        using var owner = await OwnerClientAsync("Goal Trajectory Owner");
        foreach (var (sgv, daysAgo) in new[] { (140, 0), (250, 3), (65, 9), (120, 16), (180, 25) })
        {
            var at = DateTimeOffset.UtcNow.AddDays(-daysAgo).AddMinutes(-5);
            var posted = await owner.PostAsJsonAsync("/api/v1/entries", new[]
            {
                new { type = "sgv", sgv, direction = "Flat", date = at.ToUnixTimeMilliseconds(), dateString = at.UtcDateTime.ToString("o") },
            });
            posted.StatusCode.Should().Be(HttpStatusCode.OK, await posted.Content.ReadAsStringAsync());
        }
        var goal = await IdOfAsync(await owner.PostAsJsonAsync(Goals, TimeInRange(70)));
        await WithTenantScopeAsync(sp => sp.GetRequiredService<IGoalRepository>()
            .RecordReachedAsync(goal, DateTime.UtcNow, CancellationToken.None));

        var spec = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), GoalsPageSpecPath)))!.AsObject();
        var now = DateTimeOffset.UtcNow;
        var span = spec["range"]!["to"]!.GetValue<DateTimeOffset>() - spec["range"]!["from"]!.GetValue<DateTimeOffset>();
        span.Should().Be(TimeSpan.FromDays(183), "the fixture is the page's spec at the longest range it sends");
        spec["range"] = new JsonObject { ["from"] = (now - span).ToString("o"), ["to"] = now.ToString("o") };
        var layers = spec["panels"]![0]!["tracks"]![0]!["layers"]!.AsArray();
        layers[1]!["dataset"]!["goal"] = goal.ToString();

        var response = await owner.PostAsJsonAsync("/api/v4/reports/custom/run", new { spec });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("errors").GetArrayLength().Should().Be(0, body.ToString());

        var tracks = body.GetProperty("result").GetProperty("panels")[0].GetProperty("tracks");
        tracks.GetArrayLength().Should().Be(1, "the measure and its goal share one chart");
        var measure = tracks[0].GetProperty("layers")[0];
        var steps = tracks[0].GetProperty("layers")[1];
        measure.GetProperty("status").GetString().Should().Be("ok", body.ToString());
        steps.GetProperty("status").GetString().Should().Be("ok", body.ToString());

        measure.GetProperty("mark").GetString().Should().Be("line");
        var points = measure.GetProperty("rows").EnumerateArray().ToList();
        points.Should().HaveCountGreaterThanOrEqualTo(26, "a point each week over 183 days");
        points.Select(r => r.GetProperty("time").GetInt64()).Should().BeInAscendingOrder();
        points[^1].GetProperty("timeInRangePercent").ValueKind.Should().Be(JsonValueKind.Number);

        steps.GetProperty("mark").GetString().Should().Be("steps");
        var step = steps.GetProperty("rows").EnumerateArray().Single();
        step.GetProperty("timeInRangePercent").GetDouble().Should().Be(70);
        step.GetProperty("reached").ValueKind.Should().Be(JsonValueKind.Number);
        step.GetProperty("end").GetInt64().Should().Be(steps.GetProperty("window").GetProperty("to").GetInt64(),
            "a step still in force ends where the range ends, which the page runs on to the due date");

        ColorOf(measure).Should().Be("glucose-in-range", "the measure is drawn in its fact's colour");
        ColorOf(steps).Should().Be("glucose-in-range", "a goal's steps keep their fact's colour; the page draws them in its own ink");

        steps.GetProperty("unit").GetString().Should().Be(measure.GetProperty("unit").GetString());
        steps.GetProperty("side").GetString().Should().Be(measure.GetProperty("side").GetString(), "one value axis");
    }

    /// <summary>The colour of a layer's time in range field, or null when it has none.</summary>
    private static string? ColorOf(JsonElement layer)
    {
        var field = layer.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "timeInRangePercent");
        return field.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.String ? color.GetString() : null;
    }

    private const string GoalsPageSpecPath = "src/Web/packages/app/src/lib/components/goals/goal-trajectory-spec.fixture.json";

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "tests", "Integration")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new InvalidOperationException("Repository root not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public async Task A_goal_in_force_past_its_due_date_is_overdue_and_one_due_later_is_not()
    {
        using var owner = await OwnerClientAsync("Goal Due Owner");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var past = await IdOfAsync(await owner.PostAsJsonAsync(Goals, new
        {
            dataset = "glucose_statistics", field = "timeBelow", days = 14, comparison = "AtMost", value = 4,
            dueOn = today.AddDays(-3).ToString("yyyy-MM-dd"),
        }));
        var ahead = await IdOfAsync(await owner.PostAsJsonAsync(Goals, new
        {
            dataset = "glucose_statistics", field = "cv", days = 14, comparison = "AtMost", value = 36,
            dueOn = today.AddDays(30).ToString("yyyy-MM-dd"),
        }));

        var goals = (await owner.GetFromJsonAsync<JsonElement>(Goals)).GetProperty("goals").EnumerateArray().ToList();

        goals.Single(g => g.GetProperty("id").GetGuid() == past).GetProperty("overdue").GetBoolean().Should().BeTrue();
        goals.Single(g => g.GetProperty("id").GetGuid() == ahead).GetProperty("overdue").GetBoolean().Should().BeFalse();

        (await owner.PostAsJsonAsync($"{Goals}/{past}/retire", new { })).EnsureSuccessStatusCode();
        var retired = (await owner.GetFromJsonAsync<JsonElement>(Goals)).GetProperty("goals").EnumerateArray()
            .Single(g => g.GetProperty("id").GetGuid() == past);
        retired.GetProperty("overdue").GetBoolean().Should().BeFalse("a goal that ended is not overdue");
    }

    private static IEnumerable<string?> Kinds(JsonElement goal) =>
        goal.GetProperty("record").EnumerateArray().Select(e => e.GetProperty("kind").GetString());

    private static async Task<Guid> IdOfAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    /// <summary>
    /// A member holding the site's Owner role, whose token carries every scope, or only <paramref name="scopes"/>.
    /// </summary>
    private async Task<HttpClient> OwnerClientAsync(string name, string[]? scopes = null)
    {
        await using var conn = await OpenPostgresAsync();
        var (subject, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, name);
        if (scopes is not null)
        {
            await using var transaction = await conn.BeginTransactionAsync();
            await conn.PinTenantAsync(Fixture.TenantId, local: true);
            await conn.ExecuteAsync(
                "UPDATE oauth_grants SET scopes = @scopes WHERE subject_id = @subject;", ("scopes", scopes), ("subject", subject));
            await transaction.CommitAsync();
        }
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
