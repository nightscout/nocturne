using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Infrastructure.Apns;
using Nocturne.Services.Push.Contracts;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Services.Push.Tests;

[Trait("Category", "Unit")]
public class LiveActivityTests : PushServiceTest
{
    private static readonly long Reading = Start.AddMinutes(-2).ToUnixTimeMilliseconds();
    private static readonly long Stale = Start.AddMinutes(10).AddMilliseconds(999).ToUnixTimeMilliseconds();

    private static PushRequest Activity(string what = LiveActivityEvents.Update, bool repeat = false, bool renewalFailed = false) =>
        Widget() with
        {
            Kind = PushKinds.LiveActivity,
            CollapseId = null,
            LiveActivity = new LiveActivityPush
            {
                Event = what,
                StaleAtMills = Stale,
                IsRepeat = repeat,
                RenewalFailed = renewalFailed,
                Reading = new PushedReading
                {
                    Value = 6.7,
                    Unit = LiveActivityWords.Mmol,
                    Range = "InRange",
                    Arrow = "FortyFiveUp",
                    Change = -0.2,
                    Mills = Reading,
                },
            },
        };

    private static string Json(Action<JsonObject> change)
    {
        var json = (JsonObject)JsonSerializer.SerializeToNode(Activity())!;
        change(json);
        return json.ToJsonString();
    }

    [Theory]
    [InlineData(false, "10")]
    [InlineData(true, "5")]
    public async Task An_update_has_the_headers_and_the_body_that_Apple_asks_for(bool repeat, string priority)
    {
        var service = await StartAsync();
        var request = Activity(repeat: repeat, renewalFailed: true);

        (await AnswerAsync(service, request)).Outcome.Should().Be(PushOutcomes.Accepted);

        var got = Apple.Received.Should().ContainSingle().Subject;
        got.Path.Should().Be($"/3/device/{request.Token}");
        got.Headers["apns-push-type"].Should().Be("liveactivity");
        got.Headers["apns-topic"].Should().Be("org.example.app.push-type.liveactivity");
        got.Headers["apns-priority"].Should().Be(priority);
        got.Headers["apns-expiration"].Should().Be(Start.AddMinutes(10).ToUnixTimeSeconds().ToString());
        got.Headers.Should().NotContainKey("apns-collapse-id");
        JsonNode.DeepEquals(JsonNode.Parse(got.Body), JsonNode.Parse($$$"""
            {"aps":{"timestamp":{{{Start.ToUnixTimeSeconds()}}},"event":"update","stale-date":{{{Stale / 1000}}},
            "content-state":{"value":6.7,"unit":"mmol/L","range":"InRange","arrow":"FortyFiveUp","change":-0.2,
            "mills":{{{Reading}}},"outsideSensorRange":null,"renewalFailed":true} } }
            """)).Should().BeTrue("the body is {0}", got.Body);
    }

    [Fact]
    public async Task A_start_names_the_type_of_the_app_asks_for_a_token_and_alerts_without_a_word_about_the_reading()
    {
        var service = await StartAsync();

        await AnswerAsync(service, Activity(LiveActivityEvents.Start));

        var aps = JsonNode.Parse(Apple.Received.Single().Body)!["aps"]!;
        aps["event"]!.GetValue<string>().Should().Be("start");
        aps["attributes-type"]!.GetValue<string>().Should().Be("GlucoseActivityAttributes");
        aps["attributes"]!.AsObject().Count.Should().Be(0);
        aps["input-push-token"]!.GetValue<int>().Should().Be(1);
        aps["content-state"]!["value"]!.GetValue<double>().Should().Be(6.7);
        JsonNode.DeepEquals(aps["alert"], JsonNode.Parse(
            """{"title":"Live Activity renewed","body":"Your glucose stays on the Lock Screen."}""")).Should().BeTrue();
    }

    [Theory]
    [InlineData(LiveActivityEvents.Start, 1)]
    [InlineData(LiveActivityEvents.Update, 2)]
    public async Task A_start_without_an_answer_is_not_sent_again_since_it_could_show_a_second_activity(string what, int tries)
    {
        var service = await StartAsync();
        Apple.Answer = _ => AppleAnswer.Silence;

        var sending = AnswerAsync(service, Activity(what));
        for (var attempt = 1; attempt <= tries; attempt++)
        {
            await Clock.WaitForCreatedAsync(attempt, timer => timer.DueTime == ApnsClient.AttemptTimeout, $"try {attempt}");
            await Eventually.UntilAsync($"push {attempt}", () => Apple.Received.Count == attempt);
            Clock.Advance(ApnsClient.AttemptTimeout);
        }

        (await sending).Outcome.Should().Be(PushOutcomes.NoAnswer);
        Apple.Received.Should().HaveCount(tries);
    }

    public static TheoryData<string> BadBodies => new(
        Json(body => body.Remove("liveActivity")),
        Json(body => body["liveActivity"] = null),
        Json(body => body["collapseId"] = "widgets"),
        Json(body => body["kind"] = "widget"),
        Json(body => { body["kind"] = "widget"; body["collapseId"] = "widgets"; }),
        Json(body => body["liveActivity"]!["name"] = "someone"),
        Json(body => body["liveActivity"]!["event"] = "end"),
        Json(body => body["liveActivity"]!["staleAtMills"] = 0),
        Json(body => body["liveActivity"]!.AsObject().Remove("staleAtMills")),
        Json(body => body["liveActivity"]!["reading"]!["site"] = "someone"),
        Json(body => body["liveActivity"]!["reading"]!["unit"] = "someone"),
        Json(body => body["liveActivity"]!["reading"]!["range"] = "someone"),
        Json(body => body["liveActivity"]!["reading"]!["arrow"] = "someone"),
        Json(body => body["liveActivity"]!["reading"]!["outsideSensorRange"] = "someone"),
        Json(body => body["liveActivity"]!["reading"]!["value"] = 0),
        Json(body => body["liveActivity"]!["reading"]!["value"] = 1e9),
        Json(body => body["liveActivity"]!["reading"]!["value"] = "6.7"),
        Json(body => body["liveActivity"]!["reading"]!["change"] = 1e9),
        Json(body => body["liveActivity"]!["reading"]!["mills"] = long.MaxValue));

    [Theory]
    [MemberData(nameof(BadBodies))]
    public async Task What_is_not_a_reading_is_refused_before_Apple_and_not_repeated(string body)
    {
        var service = await StartAsync();

        using var response = await PostAsync(service, body);
        var text = await response.Content.ReadAsStringAsync();

        (await RefusalAsync(response, HttpStatusCode.BadRequest)).Should().Be(PushRefusals.InvalidRequest);
        text.Should().NotContain("someone").And.NotContain("6.7");
        Apple.Connections.Should().Be(0);
        Logs.Logger.Text.Should().NotContain(line => line.Contains("someone") || line.Contains(Reading.ToString()));
    }

    [Fact]
    public void No_text_of_a_request_holds_the_reading()
    {
        var request = Activity();

        foreach (var text in new[] { request.ToString(), request.LiveActivity!.ToString(), request.LiveActivity.Reading.ToString() })
            text.Should().NotContain("6.7").And.NotContain(Reading.ToString()).And.NotContain("InRange");
    }
}
