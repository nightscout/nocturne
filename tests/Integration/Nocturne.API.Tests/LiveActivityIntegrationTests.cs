using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.AppPush;
using Nocturne.API.Services.Jobs;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>An app turns a Live Activity on and off, and what the server then sends, over the services as the API registers them.</summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class LiveActivityIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : AppPushTokenTestBase(fixture, output)
{
    private const string Update = AppPushTokenKinds.LiveActivityUpdate;
    private const string StartKind = AppPushTokenKinds.LiveActivityStart;

    public override async Task DisposeAsync()
    {
        Fixture.PushSender.CanSend = false;
        Fixture.PushSender.Sent.Clear();
        await base.DisposeAsync();
    }

    private static JsonObject On(string kind, string install = "install-1", string? token = null, long? started = null)
    {
        var body = Body(token ?? NewToken(), install, kind: kind);
        body["liveActivityTurnedOn"] = true;
        if (kind == Update || started is not null)
            body["activityStartedMills"] = started ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return body;
    }

    private static JsonObject Without(JsonObject body, string field)
    {
        body.Remove(field);
        return body;
    }

    public static TheoryData<string, JsonObject> Refused => new()
    {
        { "Turn the Live Activity on first", Body("ab", kind: Update) },
        { "Turn the Live Activity on first", Body("ab", kind: StartKind) },
        { "start of the activity is missing", Without(On(Update, token: "ab"), "activityStartedMills") },
        { "start of an activity", On(StartKind, token: "ab", started: 1) },
        { "Unix milliseconds", On(Update, token: "ab", started: -1) },
        { "Unix milliseconds", On(Update, token: "ab", started: long.MaxValue) },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Without_the_consent_of_the_person_no_token_is_stored(string reason, JsonObject body)
    {
        var app = await ConnectAppAsync(Person);

        var answer = await app.PostAsJsonAsync(Route, body);

        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await answer.Content.ReadAsStringAsync()).Should().Contain(reason);
        (await RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Turning_it_off_takes_both_tokens_of_that_phone_and_that_person_and_nothing_else()
    {
        var app = await ConnectAppAsync(Person);
        var other = await ConnectAppAsync(await NewPersonAsync("Other Person"));
        await RegisterAsync(app, On(Update));
        await RegisterAsync(app, On(StartKind));
        Guid[] kept =
        [
            await RegisterAsync(app, Body(NewToken())),
            await RegisterAsync(app, On(Update, "install-2")),
            await RegisterAsync(other, On(Update)),
        ];

        for (var i = 0; i < 2; i++)
            (await app.DeleteAsync($"{Route}/live-activity/install-1")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await RowsAsync()).Select(row => row.Id).Should().BeEquivalentTo(kept);
    }

    /// <summary>The readings would go on when the permission comes back, against what the person said.</summary>
    [Fact]
    public async Task It_can_be_turned_off_while_the_person_may_not_read_glucose()
    {
        var app = await ConnectAppAsync(Person);
        await RegisterAsync(app, On(Update));
        await using (var conn = await OpenPostgresAsync())
            await conn.ExecuteAsync(
                "UPDATE tenant_members SET direct_permissions = '[\"devices.read\"]' WHERE subject_id = @person", ("person", Person));
        await Eventually.UntilAsync(
            "the person to lose the permission", async () => (await app.GetAsync(Route)).StatusCode == HttpStatusCode.Forbidden);

        (await app.DeleteAsync($"{Route}/live-activity/install-1")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await RowsAsync()).Should().BeEmpty();
    }

    /// <summary>It needs no permission, but only the app that the token belongs to reaches it.</summary>
    [Fact]
    public async Task Without_a_connected_app_nothing_is_turned_off()
    {
        await RegisterAsync(await ConnectAppAsync(Person), On(Update));
        using var session = AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Person));

        (await session.DeleteAsync($"{Route}/live-activity/install-1")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ApiClient.DeleteAsync($"{Route}/live-activity/install-1")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        (await RowsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task An_install_has_one_activity_and_its_newest_token_counts()
    {
        var app = await ConnectAppAsync(Person);
        var first = await RegisterAsync(app, On(Update));
        await RegisterAsync(app, On(Update, "install-2"));

        (await RegisterAsync(app, On(Update))).Should().Be(first, "the token of the next activity takes its place");
        var moved = NewToken();
        await RegisterAsync(app, On(Update, "install-2", moved));
        await RegisterAsync(app, On(Update, token: moved));

        (await RowsAsync()).Should().ContainSingle().Which.Token.Should().Be(moved);
    }

    [Fact]
    public async Task The_start_of_an_activity_is_what_the_app_says_and_never_later_than_now()
    {
        var app = await ConnectAppAsync(Person);
        var token = NewToken();
        var started = DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeMilliseconds();
        async Task<DateTime?> StartedAtAsync(JsonObject body)
        {
            await RegisterAsync(app, body);
            return (await RowsAsync()).Single().ActivityStartedAt;
        }

        (await StartedAtAsync(On(Update, token: token, started: started))).Should().Be(started.ToUtcDateTime());
        (await StartedAtAsync(On(Update, started: DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeMilliseconds())))
            .Should().BeOnOrBefore(DateTime.UtcNow);
    }

    [Fact]
    public async Task A_sign_out_turns_it_off()
    {
        var (app, _, tokens) = await SignInAsync(Person);
        await RegisterAsync(app, On(Update));
        await RegisterAsync(app, On(StartKind));

        using var signOut = await ApiClient.PostAsync("/api/oauth/revoke", new FormUrlEncodedContent([KeyValuePair.Create("token", tokens.RefreshToken!)]));

        signOut.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowsAsync()).Should().BeEmpty();
    }

    /// <summary>The push and the summary that a widget reads must not disagree on any of this.</summary>
    [Fact]
    public async Task An_uploaded_reading_arrives_as_the_summary_has_it()
    {
        Fixture.PushSender.CanSend = true;
        var app = await ConnectAppAsync(Person);
        var token = NewToken();
        await RegisterAsync(app, On(Update, token: token));
        var now = DateTimeOffset.UtcNow;
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/entries", new[] { (At: now.AddMinutes(-5), Sgv: 205), (At: now, Sgv: 214) }.Select(reading => new
        {
            type = "sgv",
            sgv = reading.Sgv,
            date = reading.At.ToUnixTimeMilliseconds(),
            dateString = reading.At.ToString("O"),
            direction = "FortyFiveUp",
            device = "test",
        }))).EnsureSuccessStatusCode();
        var ledger = Fixture.Services.GetRequiredService<IJobLedger>();
        await Eventually.UntilAsync("the run to be requested",
            async () => await ledger.FindAsync(LiveActivityPushJob.JobName, Fixture.TenantId, default) is { NextDueAt: not null });

        IScheduledJob[] jobs = [Fixture.Services.GetServices<IScheduledJob>().Single(job => job.Name == LiveActivityPushJob.JobName)];
        var scheduler = ActivatorUtilities.CreateInstance<JobScheduler>(Fixture.Services, (object)jobs);
        await scheduler.PollAsync(default);
        await scheduler.DrainAsync();

        var push = Fixture.PushSender.Sent.Should().ContainSingle(sent => sent.Kind == "liveActivity").Subject;
        push.Token.Should().Be(token);
        var shown = push.LiveActivity!.Reading;
        var summary = JsonNode.Parse(await app.GetStringAsync("/api/v4/summary"))!;
        var current = summary["current"]!;
        (shown.Value, shown.Change, shown.Mills).Should().Be(
            (214, current["delta"]!.GetValue<double>(), current["mills"]!.GetValue<long>()));
        shown.Change.Should().Be(9);
        shown.Range.Should().Be(current["status"]!.GetValue<string>()).And.Be("High");
        shown.Arrow.Should().Be(current["direction"]!.GetValue<string>()).And.Be("FortyFiveUp");
        push.LiveActivity.StaleAtMills.Should().Be(shown.Mills + summary["staleAfterMills"]!.GetValue<long>());
    }
}
