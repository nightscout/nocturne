using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.API.Configuration;
using Nocturne.API.Services.AppPush;
using Nocturne.Services.Push.Contracts;
using Nocturne.Services.Push.Tests;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Push = Nocturne.API.Services.AppPush.AppPush;

namespace Nocturne.API.Tests.Services.AppPush;

/// <summary>
/// The sender against the real push service with a fake Apple server behind it, and against addresses where something
/// else answers.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PushServiceSenderTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Minute = PushServiceSender.HoldAfterFault;

    private readonly TimerObservingClock _clock = new(Start);
    private readonly ListLoggerProvider _logs = new();
    private readonly List<WebApplication> _others = [];
    private RunningPushService _service = null!;

    private readonly Push _push = new()
    {
        Kind = PushKinds.Widget,
        Token = RunningPushService.NewKey().ToLowerInvariant(),
        Environment = PushEnvironments.Production,
        AppId = RunningPushService.App,
        Lifetime = TimeSpan.FromMinutes(10),
        CollapseId = "widgets",
    };

    public async Task InitializeAsync() => _service = await RunningPushService.WithAppleAsync(_clock);

    public async Task DisposeAsync()
    {
        foreach (var other in _others)
            await other.DisposeAsync();
        await _service.DisposeAsync();
    }

    internal static PushServiceSender SenderTo(Uri url, string key, TimeProvider clock, ILoggerProvider? logs = null) =>
        (PushServiceSender)Sender(url.ToString(), key, clock, logs);

    /// <summary>The sender as the API registers it.</summary>
    private static IAppPushSender Sender(string? url, string? key, TimeProvider clock, ILoggerProvider? logs, Dictionary<string, string?>? settings = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            if (logs is not null)
                logging.AddProvider(logs);
        });
        services.AddSingleton(clock);
        services.Configure<AppPushOptions>(options => options.Service = new() { Url = url, Key = key });
        // As the host has it for every client.
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddServiceDiscovery();
        services.ConfigureHttpClientDefaults(http => http.AddServiceDiscovery());
        services.AddPushService();
        return services.BuildServiceProvider().GetRequiredService<IAppPushSender>();
    }

    private async Task<PushServiceSender> ToServiceAsync(params (string Key, string? Value)[] settings) =>
        SenderTo(await _service.StartAsync(_service.Settings(settings)), _service.CallerKey, _clock, _logs);

    /// <summary>Something at the address that is not the push service.</summary>
    private async Task<PushServiceSender> ToOtherAsync(RequestDelegate answer)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(answer);
        _others.Add(app);
        await app.StartAsync();
        return SenderTo(new Uri(app.Urls.Single()), _service.CallerKey, _clock, _logs);
    }

    private TimeSpan? Held(IAppPushSender sender, string environment = PushEnvironments.Production) =>
        sender.HeldUntil(environment) - _clock.GetUtcNow();

    private void NothingSecretIsIn(params string?[] texts) =>
        _logs.Logger.Text.Concat(texts).Where(text => text is not null).Should().NotContain(text =>
            text!.Contains(_push.Token, StringComparison.OrdinalIgnoreCase)
            || text.Contains(_service.CallerKey, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public async Task A_push_gets_to_Apple_as_the_service_sends_it()
    {
        var sender = await ToServiceAsync();

        var result = await sender.SendAsync(_push, default);

        result.Should().Be(new AppPushResult(AppPushOutcome.Sent));
        Held(sender).Should().BeNull();
        var got = _service.Apple.Received.Should().ContainSingle().Subject;
        got.Path.Should().Be($"/3/device/{_push.Token}");
        got.Headers["apns-topic"].Should().Be("org.example.app.push-type.widgets");
        got.Headers["apns-collapse-id"].Should().Be("widgets");
        got.Headers["apns-expiration"].Should().Be(Start.AddMinutes(10).ToUnixTimeSeconds().ToString());
        NothingSecretIsIn();
    }

    /// <summary>The names and the values of all that leaves this server, so that a new one cannot come along unseen.</summary>
    [Fact]
    public async Task A_request_holds_the_six_fields_and_the_key_and_nothing_else()
    {
        using var trace = new System.Diagnostics.Activity("upload").Start();
        string? body = null;
        Dictionary<string, string>? headers = null;
        var sender = await ToOtherAsync(async context =>
        {
            headers = context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString());
            body = await new StreamReader(context.Request.Body).ReadToEndAsync();
            await context.Response.WriteAsJsonAsync(new PushAnswer(PushOutcomes.Accepted));
        });

        await sender.SendAsync(_push, default);

        JsonNode.DeepEquals(JsonNode.Parse(body!), new JsonObject
        {
            ["kind"] = "widget",
            ["appId"] = "org.example.app",
            ["environment"] = "production",
            ["token"] = _push.Token,
            ["lifetimeSeconds"] = 600,
            ["collapseId"] = "widgets",
        }).Should().BeTrue(body);
        headers!.Keys.Should().BeSubsetOf(["Authorization", "Host", "Content-Type", "Content-Length", "Transfer-Encoding"]);
        headers["Authorization"].Should().Be($"Bearer {_service.CallerKey}");
    }

    [Theory]
    [InlineData(410, "Unregistered", true)]
    [InlineData(400, "BadDeviceToken", true)]
    [InlineData(410, "ExpiredToken", false)]
    [InlineData(400, "DeviceTokenNotForTopic", false)]
    [InlineData(400, "BadTopic", false)]
    [InlineData(413, "PayloadTooLarge", false)]
    [InlineData(429, "TooManyRequests", false)]
    public async Task Only_two_reasons_say_that_a_token_is_dead_and_no_refusal_of_one_push_holds_the_others(
        int status, string reason, bool dead)
    {
        var since = Start.AddDays(-1);
        _service.Apple.Answer = _ => Task.FromResult<AppleAnswer?>(
            AppleAnswer.Refusal(status, reason, timestamp: status == 410 ? since : null));
        var sender = await ToServiceAsync();

        var result = await sender.SendAsync(_push, default);

        result.Outcome.Should().Be(dead ? AppPushOutcome.DeadToken : AppPushOutcome.Refused);
        result.DeadSince.Should().Be(reason == "Unregistered" ? since : null);
        result.Detail.Should().Be($"Apple: {status} {reason}");
        Held(sender).Should().BeNull();
    }

    [Theory]
    [InlineData(LiveActivityEvents.Update, true)]
    [InlineData(LiveActivityEvents.Start, false)]
    public async Task An_expired_token_is_dead_when_it_is_that_of_an_activity(string what, bool dead)
    {
        var since = Start.AddHours(-1);
        _service.Apple.Answer = _ => Task.FromResult<AppleAnswer?>(AppleAnswer.Refusal(410, "ExpiredToken", timestamp: since));
        var sender = await ToServiceAsync();

        var result = await sender.SendAsync(
            new Push
            {
                Kind = PushKinds.LiveActivity,
                Token = _push.Token,
                Environment = _push.Environment,
                AppId = _push.AppId,
                Lifetime = _push.Lifetime,
                LiveActivity = new LiveActivityPush
                {
                    Event = what,
                    StaleAtMills = Start.ToUnixTimeMilliseconds(),
                    Reading = new PushedReading
                    {
                        Value = 110,
                        Unit = LiveActivityWords.MgDl,
                        Range = "InRange",
                        Arrow = "Flat",
                        Mills = Start.ToUnixTimeMilliseconds(),
                    },
                },
            },
            default);

        result.Should().Be(new AppPushResult(
            dead ? AppPushOutcome.DeadToken : AppPushOutcome.Refused, dead ? since : null, "Apple: 410 ExpiredToken"));
    }

    [Theory]
    [InlineData(403, "InvalidProviderToken", null, 60)]
    [InlineData(403, "BadEnvironmentKeyInToken", null, 60)]
    [InlineData(429, "TooManyProviderTokenUpdates", null, 60)]
    [InlineData(500, "InternalServerError", null, 60)]
    [InlineData(503, "ServiceUnavailable", "90", 90)]
    [InlineData(503, "ServiceUnavailable", "7", 60)]
    [InlineData(503, "ServiceUnavailable", "999999", 300)]
    public async Task A_fault_of_Apple_that_concerns_every_push_holds_them_back(
        int status, string reason, string? retryAfter, int seconds)
    {
        _service.Apple.Answer = _ => Task.FromResult<AppleAnswer?>(AppleAnswer.Refusal(status, reason, retryAfter: retryAfter));
        var sender = await ToServiceAsync();

        var result = await sender.SendAsync(_push, default);

        result.Outcome.Should().Be(AppPushOutcome.Refused);
        Held(sender).Should().Be(TimeSpan.FromSeconds(seconds));
        Held(sender, PushEnvironments.Sandbox).Should().BeNull("Apple's two services are apart");
        _service.Apple.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task When_Apple_does_not_answer_the_service_says_so_in_time()
    {
        _service.Apple.Answer = _ => AppleAnswer.Silence;
        var sender = await ToServiceAsync();

        var sending = sender.SendAsync(_push, default);
        await Eventually.UntilAsync("the answer", () => sending.IsCompleted, eachStep: () =>
        {
            if (_service.Apple.Received.Count > 0)
                _clock.Advance(TimeSpan.FromMilliseconds(20));
        });

        (await sending).Should().Be(new AppPushResult(AppPushOutcome.Failed, Detail: "Apple: no answer"));
        Held(sender).Should().NotBeNull();
    }

    [Fact]
    public async Task Over_the_limit_of_the_minute_the_push_did_not_go_out_and_the_next_ones_wait_as_long_as_the_service_says()
    {
        var sender = await ToServiceAsync(("Push:Limits:PerMinutePerCaller", "1"));
        (await sender.SendAsync(_push, default)).Outcome.Should().Be(AppPushOutcome.Sent);

        var result = await sender.SendAsync(_push, default);

        result.Should().Be(new AppPushResult(AppPushOutcome.TooMany, Detail: "429 tooManyRequests"));
        // The window of the service runs on the real clock.
        Held(sender).Should().BeGreaterThan(TimeSpan.FromSeconds(20)).And.BeLessThanOrEqualTo(Minute);
        _service.Apple.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task With_too_many_at_once_the_next_ones_wait_a_moment()
    {
        var sender = await ToServiceAsync(("Push:Limits:AtOncePerCaller", "1"));
        var answer = new TaskCompletionSource<AppleAnswer?>();
        _service.Apple.Answer = _ => answer.Task;
        var first = sender.SendAsync(_push, default);
        await Eventually.UntilAsync("the first push at Apple", () => _service.Apple.Received.Count == 1);

        (await sender.SendAsync(_push, default)).Outcome.Should().Be(AppPushOutcome.TooMany);

        Held(sender).Should().Be(TimeSpan.FromSeconds(1));
        answer.SetResult(null);
        (await first).Outcome.Should().Be(AppPushOutcome.Sent);
    }

    [Theory]
    [InlineData("Push:Apple:PrivateKey", "", "503 notConfigured", true)]
    [InlineData("Push:Callers:hosted:Keys:0", "another-key-another-key-another-key", "401 unknownCaller", true)]
    [InlineData("Push:Apple:AppIds:0", "org.example.other", "403 unknownApp", false)]
    public async Task A_refusal_of_the_service_is_a_failure_and_holds_the_others_when_they_would_end_the_same(
        string setting, string value, string detail, bool holds)
    {
        var sender = await ToServiceAsync((setting, value));

        var result = await sender.SendAsync(_push, default);

        result.Should().Be(new AppPushResult(holds ? AppPushOutcome.Failed : AppPushOutcome.Refused, Detail: detail));
        Held(sender).Should().Be(holds ? Minute : null);
        Held(sender, PushEnvironments.Sandbox).Should().Be(Held(sender));
        _service.Apple.Received.Should().BeEmpty();
        NothingSecretIsIn(result.ToString());
    }

    [Fact]
    public async Task A_kind_that_the_service_does_not_know_yet_does_not_hold_the_others()
    {
        var sender = await ToServiceAsync();

        var result = await sender.SendAsync(
            new Push
            {
                Kind = "a-later-kind",
                Token = _push.Token,
                Environment = _push.Environment,
                AppId = _push.AppId,
                Lifetime = _push.Lifetime,
                CollapseId = _push.CollapseId,
            },
            default);

        result.Should().Be(new AppPushResult(AppPushOutcome.Refused, Detail: "400 unknownKind"));
        Held(sender).Should().BeNull();
    }

    [Fact]
    public async Task A_service_that_is_down_is_a_failure_at_once_and_one_try()
    {
        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        var sender = SenderTo(new Uri($"http://127.0.0.1:{port}"), _service.CallerKey, _clock, _logs);

        var result = await sender.SendAsync(_push, default);

        result.Should().Be(new AppPushResult(AppPushOutcome.Failed, Detail: "ConnectionError"));
        Held(sender).Should().Be(Minute);
        NothingSecretIsIn(result.ToString());
    }

    [Fact]
    public async Task A_service_that_does_not_answer_is_left_after_its_time()
    {
        var asked = new TaskCompletionSource();
        var sender = await ToOtherAsync(async context =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });

        var sending = sender.SendAsync(_push, default);
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        _clock.Advance(PushRoutes.LongestAnswer);
        sending.IsCompleted.Should().BeFalse("the service can still say what became of the push");
        _clock.Advance(PushServiceSender.Timeout - PushRoutes.LongestAnswer);

        (await sending.WaitAsync(Eventually.DefaultPatience))
            .Should().Be(new AppPushResult(AppPushOutcome.Failed, Detail: "no answer in time"));
        Held(sender).Should().Be(Minute);
        PushServiceSender.Timeout.Should().BeLessThan(AppPushDelivery.SendTimeout);
    }

    [Fact]
    public async Task The_end_of_the_run_stops_a_send_and_is_no_fault_of_the_service()
    {
        using var run = new CancellationTokenSource();
        var sender = await ToOtherAsync(async context =>
        {
            await run.CancelAsync();
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });

        await FluentActions.Awaiting(() => sender.SendAsync(_push, run.Token)).Should().ThrowAsync<OperationCanceledException>();
        Held(sender).Should().BeNull();
    }

    public static TheoryData<int, string, string> Strangers => new()
    {
        { 200, "<html>welcome</html>", "an answer that is not one of a push service" },
        { 200, "{}", "an answer that is not one of a push service" },
        { 200, "null", "an answer that is not one of a push service" },
        { 502, "<html>bad gateway</html>", "502 without a reason" },
        { 404, "", "404 without a reason" },
        { 429, "slow down", "429 without a reason" },
        { 429, """{"code":"notConfigured","detail":""}""", "429 notConfigured" },
        { 503, """{"code":"tooManyRequests","detail":""}""", "503 tooManyRequests" },
        { 200, new string('x', PushServiceSender.LongestBody + 1), "ConfigurationLimitExceeded" },
    };

    /// <summary>Such an answer does not say whether a push went out, so its gap stays used.</summary>
    [Theory]
    [MemberData(nameof(Strangers))]
    public async Task An_answer_of_something_else_is_a_failure_that_holds_the_others(int status, string body, string detail)
    {
        var sender = await ToOtherAsync(context =>
        {
            context.Response.StatusCode = status;
            return context.Response.WriteAsync(body);
        });

        var result = await sender.SendAsync(_push, default);

        result.Should().Be(new AppPushResult(AppPushOutcome.Failed, Detail: detail));
        Held(sender).Should().Be(Minute);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(400)]
    public async Task What_an_answer_repeats_of_the_request_gets_into_no_log(int status)
    {
        var sender = await ToOtherAsync(async context =>
        {
            var text = await new StreamReader(context.Request.Body).ReadToEndAsync();
            context.Response.StatusCode = status;
            await context.Response.WriteAsync(new JsonObject
            {
                ["outcome"] = PushOutcomes.Refused,
                ["status"] = 400,
                ["reason"] = _push.Token,
                ["code"] = text,
                ["detail"] = text,
            }.ToJsonString(), Encoding.UTF8);
        });

        var result = await sender.SendAsync(_push, default);

        NothingSecretIsIn(result.ToString());
        result.Detail.Should().EndWith("without a reason");
    }

    [Fact]
    public async Task A_redirect_is_not_followed_since_the_key_and_the_token_would_go_along()
    {
        var elsewhere = 0;
        var other = await ToOtherAsync(context =>
        {
            Interlocked.Increment(ref elsewhere);
            return Task.CompletedTask;
        });
        var target = _others.Single().Urls.Single();
        var sender = await ToOtherAsync(context =>
        {
            context.Response.Redirect(target, permanent: false, preserveMethod: true);
            return Task.CompletedTask;
        });

        (await sender.SendAsync(_push, default)).Outcome.Should().Be(AppPushOutcome.Failed);

        elsewhere.Should().Be(0);
        Held(other).Should().BeNull();
    }

    [Fact]
    public async Task A_setting_for_service_discovery_cannot_send_the_key_elsewhere()
    {
        var url = await _service.StartAsync();
        var sender = Sender(url.ToString(), _service.CallerKey, _clock, _logs, new()
        {
            [$"services:{url.Host}:http:0"] = "http://127.0.0.1:1",
            [$"services:{url.Host}:default:0"] = "http://127.0.0.1:1",
        });

        (await sender.SendAsync(_push, default)).Outcome.Should().Be(AppPushOutcome.Sent);
    }

    [Fact]
    public async Task A_short_wait_does_not_cut_a_longer_one()
    {
        var answers = new Queue<string>(["60", "1"]);
        var sender = await ToOtherAsync(context =>
        {
            context.Response.StatusCode = 429;
            context.Response.Headers.RetryAfter = answers.Dequeue();
            return context.Response.WriteAsJsonAsync(new PushRefusal(PushRefusals.TooManyRequests, ""));
        });

        await sender.SendAsync(_push, default);
        await sender.SendAsync(_push, default);

        answers.Should().BeEmpty();
        Held(sender).Should().Be(Minute);
    }

    [Fact]
    public async Task With_no_address_nothing_is_sent_and_nothing_is_logged()
    {
        var sender = Sender(" ", _service.CallerKey, _clock, _logs);

        sender.CanSend.Should().BeFalse();
        (await sender.SendAsync(_push, default)).Outcome.Should().Be(AppPushOutcome.Failed);
        _logs.Logger.Messages.Should().BeEmpty();
        new AppPushOptions().Service.Url.Should().BeNull();
    }

    [Theory]
    [InlineData("push.example.org", "key", false)]
    [InlineData("ftp://push.example.org", "key", false)]
    [InlineData("https://user:word@push.example.org", "key", false)]
    [InlineData("https://push.example.org/?a=b", "key", false)]
    [InlineData("https://push.example.org", null, false)]
    [InlineData("https://push.example.org", "  ", false)]
    [InlineData("https://push.example.org", "a\nb", false)]
    [InlineData("https://push.example.org", " key\n", true)]
    [InlineData("https://example.org/push-service/", "key", true)]
    public void A_wrong_setting_leaves_the_pushes_off_and_says_which_one_it_is(string url, string? key, bool on)
    {
        Sender(url, key, _clock, _logs).CanSend.Should().Be(on);

        _logs.Logger.Errors.Should().HaveCount(on ? 0 : 1);
        _logs.Logger.Text.Should().NotContain(text => text.Contains("example.org") || text.Contains("word"));
    }

    [Fact]
    public async Task The_path_of_the_address_stays()
    {
        string? path = null;
        await ToOtherAsync(context =>
        {
            path = context.Request.Path;
            return context.Response.WriteAsJsonAsync(new PushAnswer(PushOutcomes.Accepted));
        });

        await SenderTo(new Uri(_others.Single().Urls.Single() + "/behind/"), "key", _clock).SendAsync(_push, default);

        path.Should().Be("/behind/push");
    }
}
