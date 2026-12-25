using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// An <c>OpenAPS Offline</c> treatment, as AAPS and the care portal send it, is stored as a loop suspension and read
/// back on v1 and v3 as it was sent, whatever ended the suspension. It marks the loop offline as Nightscout does.
/// </summary>
[Collection(ApiIntegrationShards.Two)]
[Trait("Category", "Integration")]
public class OfflineMarkerIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const long TenYearsMills = 3650L * 24 * 60 * 60_000;

    private readonly long _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private long At(int minutesAgo) => _now - minutesAgo * 60_000L;

    private static JsonObject RunningMode(long date, string mode, long lengthMills, long originalMills) => new()
    {
        ["eventType"] = "OpenAPS Offline",
        ["date"] = date,
        ["utcOffset"] = 60,
        ["app"] = "AAPS",
        ["isValid"] = true,
        ["duration"] = lengthMills / 60_000,
        ["durationInMilliseconds"] = lengthMills,
        ["originalDuration"] = originalMills,
        ["reason"] = "OTHER",
        ["mode"] = mode,
        ["autoForced"] = false,
        ["reasons"] = "Loop: suspended by the user",
    };

    private async Task PostAsync(string version, params JsonObject[] treatments)
    {
        foreach (var treatment in treatments)
        {
            var post = version == "v3"
                ? await AuthenticatedClient.PostAsJsonAsync("/api/v3/treatments", treatment)
                : await AuthenticatedClient.PostAsJsonAsync("/api/v1/treatments", new[] { treatment });
            post.IsSuccessStatusCode.Should().BeTrue(await post.Content.ReadAsStringAsync());
        }
    }

    private async Task<JsonNode> GetAsync(string url)
    {
        var response = await AuthenticatedClient.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    /// <summary>The treatment dated <paramref name="date"/> as v1, v3 and the v3 history serve it.</summary>
    private async Task<JsonObject[]> ServedAsync(long date)
    {
        await SettleHistoryAsync();
        var v1 = (await GetAsync("/api/v1/treatments?count=100")).AsArray();
        var v3 = (await GetAsync("/api/v3/treatments?limit=100"))["result"]!.AsArray();
        var history = (await GetAsync("/api/v3/treatments/history/0"))["result"]!.AsArray();
        return
        [
            v1.Single(t => t!["mills"]!.GetValue<long>() == date)!.AsObject(),
            v3.Single(t => t!["date"]!.GetValue<long>() == date)!.AsObject(),
            history.Single(t => t!["date"]!.GetValue<long>() == date)!.AsObject(),
        ];
    }

    private async Task<(string State, long Start, long? End)[]> SpansAsync() =>
    [
        .. (await GetAsync("/api/v4/state-spans?category=LoopSuspension&limit=100"))["data"]!.AsArray()
            .Select(s => (s!["state"]!.GetValue<string>(), s["startMills"]!.GetValue<long>(), s["endMills"]?.GetValue<long>()))
            .OrderBy(s => s.Item2),
    ];

    /// <summary>The level of <c>pump</c>, which a stale pump clock raises unless the loop is marked offline.</summary>
    private async Task<int> PumpLevelAsync() =>
        (await GetAsync("/api/v2/properties/pump"))["pump"]!["data"]!["level"]!.GetValue<int>();

    private async Task PostStalePumpAsync()
    {
        var post = await AuthenticatedClient.PostAsJsonAsync("/api/v1/devicestatus", new[]
        {
            new JsonObject
            {
                ["device"] = "openaps://phone",
                ["created_at"] = Iso(At(5)),
                ["pump"] = new JsonObject { ["clock"] = Iso(At(90)), ["reservoir"] = 90 },
            },
        });
        post.IsSuccessStatusCode.Should().BeTrue(await post.Content.ReadAsStringAsync());
    }

    private static string Iso(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    [Theory]
    [InlineData("v1")]
    [InlineData("v3")]
    public async Task One_with_only_a_duration_and_a_reason_is_served_with_both(string version)
    {
        await PostAsync(version, new JsonObject
        {
            ["eventType"] = "OpenAPS Offline", ["date"] = At(30), ["created_at"] = Iso(At(30)), ["utcOffset"] = 0, ["app"] = "AAPS",
            ["duration"] = 60, ["reason"] = "SUSPEND",
        });

        foreach (var served in await ServedAsync(At(30)))
        {
            served["eventType"]!.GetValue<string>().Should().Be("OpenAPS Offline");
            served["duration"]!.GetValue<double>().Should().Be(60);
            served["reason"]!.GetValue<string>().Should().Be("SUSPEND");
        }
        (await SpansAsync()).Should().Equal(("Suspended", At(30), At(-30)));
    }

    [Theory]
    [InlineData("SUSPENDED_BY_USER", 1_830_000, 1_830_000)]
    [InlineData("CLOSED_LOOP", 0, 0)]
    [InlineData("DISABLED_LOOP", TenYearsMills, 0)]
    [InlineData("DISABLED_LOOP", 2_592_000_000, 2_592_000_000)]
    [InlineData("SUSPENDED_BY_PUMP", long.MaxValue, long.MaxValue)]
    public async Task The_running_mode_fields_are_served_as_they_were_sent(string mode, long length, long original)
    {
        var sent = RunningMode(At(45), mode, length, original);
        await PostAsync("v3", sent);

        foreach (var served in await ServedAsync(At(45)))
        {
            foreach (var field in new[]
                     { "duration", "durationInMilliseconds", "originalDuration", "reason", "mode", "autoForced", "reasons", "utcOffset", "app" })
                served[field]!.ToJsonString().Should().Be(sent[field]!.ToJsonString(), field);
        }
    }

    [Theory]
    [InlineData(30, 60, true)]
    [InlineData(90, 60, false)]
    public async Task One_that_covers_now_marks_the_loop_offline(int startedAgo, int minutes, bool offline)
    {
        await PostStalePumpAsync();
        (await PumpLevelAsync()).Should().BePositive();

        await PostAsync("v3", RunningMode(At(startedAgo), "SUSPENDED_BY_USER", minutes * 60_000L, minutes * 60_000L));

        (await PumpLevelAsync() == DeviceAgeLevel.None).Should().Be(offline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_loop_disabled_with_no_end_is_off_until_it_runs_again_in_either_order(bool runningFirst)
    {
        await PostStalePumpAsync();
        var disabled = RunningMode(At(120), "DISABLED_LOOP", TenYearsMills, 0);
        var disconnected = RunningMode(At(90), "DISCONNECTED_PUMP", 600_000, 600_000);
        var running = RunningMode(At(60), "CLOSED_LOOP", 0, 0);
        if (runningFirst)
        {
            await PostAsync("v3", running, disconnected, disabled);
        }
        else
        {
            await PostAsync("v3", disabled, disconnected);
            (await SpansAsync()).Should().Equal(("Suspended", At(120), null), ("Suspended", At(90), At(80)));
            (await PumpLevelAsync()).Should().Be(DeviceAgeLevel.None);
            await PostAsync("v3", running);
        }

        (await SpansAsync()).Should().Equal(
            ("Suspended", At(120), At(60)), ("Suspended", At(90), At(80)), ("Running", At(60), At(60)));
        (await PumpLevelAsync()).Should().BePositive();
        foreach (var served in await ServedAsync(At(120)))
            served["durationInMilliseconds"]!.GetValue<long>().Should().Be(TenYearsMills);
    }

    [Fact]
    public async Task A_resume_sent_as_a_shorter_length_ends_the_suspension_there()
    {
        var suspended = RunningMode(At(60), "SUSPENDED_BY_USER", 120 * 60_000L, 120 * 60_000L);
        await PostAsync("v3", suspended);
        var identifier = (await ServedAsync(At(60)))[1]["identifier"]!.GetValue<string>();

        suspended["duration"] = 20;
        suspended["durationInMilliseconds"] = 20 * 60_000L;
        suspended["identifier"] = identifier;
        var put = await AuthenticatedClient.PutAsJsonAsync($"/api/v3/treatments/{identifier}", suspended);
        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync());

        (await SpansAsync()).Should().Equal(("Suspended", At(60), At(40)));
        foreach (var served in await ServedAsync(At(60)))
            served["duration"]!.GetValue<double>().Should().Be(20);
    }

    [Fact]
    public async Task Two_modes_moments_apart_are_both_served()
    {
        await PostAsync("v3",
            RunningMode(At(60), "SUSPENDED_BY_USER", 600_000, 600_000),
            RunningMode(At(60) + 5_000, "DISCONNECTED_PUMP", 600_000, 600_000));

        (await GetAsync("/api/v3/treatments?limit=100"))["result"]!.AsArray().Should().HaveCount(2);
    }
}
