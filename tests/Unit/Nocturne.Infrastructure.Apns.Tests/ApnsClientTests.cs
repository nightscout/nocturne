using System.Buffers.Text;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Apns.Tests;

[Trait("Category", "Unit")]
public class ApnsClientTests : AppleTest
{
    [Fact]
    public async Task A_push_has_exactly_the_headers_and_the_body_that_the_caller_set()
    {
        var push = Push() with
        {
            Topic = "org.example.app.push-type.liveactivity",
            PushType = "liveactivity",
            Priority = ApnsPriority.Normal,
            Expiration = Start.AddMinutes(5),
            CollapseId = "bolus-42",
            Payload = """{"aps":{"event":"update","content-state":{"note":"Ünïcode"}}}""",
        };

        var result = await SendAsync(push);

        result.Outcome.Should().Be(ApnsOutcome.Accepted);
        result.Status.Should().Be(200);
        Guid.TryParse(result.ApnsId, out _).Should().BeTrue("Apple's id of the push comes back");
        var got = Apple.Received.Should().ContainSingle().Subject;
        got.Protocol.Should().Be("HTTP/2");
        got.Method.Should().Be("POST");
        got.Host.Should().Be("api.push.apple.com");
        got.Path.Should().Be($"/3/device/{push.Token}");
        got.Body.Should().Be(push.Payload);
        got.Headers.Where(h => !h.Key.StartsWith(':') && h.Key is not ("Host" or "Authorization"))
            .Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["apns-topic"] = "org.example.app.push-type.liveactivity",
                ["apns-push-type"] = "liveactivity",
                ["apns-priority"] = "5",
                ["apns-expiration"] = Start.AddMinutes(5).ToUnixTimeSeconds().ToString(),
                ["apns-collapse-id"] = "bolus-42",
                ["Content-Type"] = "application/json",
                ["Content-Length"] = Encoding.UTF8.GetByteCount(push.Payload).ToString(),
            });
    }

    [Fact]
    public async Task A_server_without_HTTP_2_gets_no_push()
    {
        await using var old = await FakeAppleServer.StartAsync(Clock, HttpProtocols.Http1);
        using var client = new ApnsClient(Clock, () => old.Lead(ApnsClient.CreateHandler()));

        var result = await SendAsync(Push(), client);

        result.Outcome.Should().Be(ApnsOutcome.NoAnswer);
        old.Connections.Should().BePositive();
        old.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task What_the_caller_leaves_out_is_not_sent()
    {
        await SendAsync();

        Apple.Received.Single().Headers.Keys.Should().NotContain(["apns-expiration", "apns-collapse-id"]);
    }

    [Theory]
    [InlineData(ApnsPriority.Low, "1")]
    [InlineData(ApnsPriority.Normal, "5")]
    [InlineData(ApnsPriority.Immediate, "10")]
    public async Task The_caller_sets_the_priority(ApnsPriority priority, string sent)
    {
        await SendAsync(Push() with { Priority = priority });

        Apple.Received.Single().Headers["apns-priority"].Should().Be(sent);
    }

    [Fact]
    public async Task An_expiration_at_the_epoch_asks_for_one_try()
    {
        await SendAsync(Push() with { Expiration = DateTimeOffset.UnixEpoch });

        Apple.Received.Single().Headers["apns-expiration"].Should().Be("0");
    }

    [Fact]
    public async Task The_signed_token_names_the_key_the_team_and_the_time_and_nothing_else()
    {
        await SendAsync();

        var parts = Jwt(Apple.Received.Single()).Split('.');
        Json(parts[0]).Should().Be($$"""{"alg":"ES256","kid":"{{KeyId}}"}""");
        Json(parts[1]).Should().Be($$"""{"iss":"{{Team}}","iat":{{Start.ToUnixTimeSeconds()}}}""");

        static string Json(string segment) => Encoding.UTF8.GetString(Base64Url.DecodeFromChars(segment));
    }

    [Theory]
    [InlineData(ApnsEnvironment.Production, "api.push.apple.com")]
    [InlineData(ApnsEnvironment.Sandbox, "api.sandbox.push.apple.com")]
    public async Task Each_environment_has_its_own_host(string environment, string host)
    {
        await SendAsync(Push() with { Environment = environment });

        Apple.Received.Single().Host.Should().Be(host);
    }

    [Theory]
    [InlineData("")]
    [InlineData("development")]
    [InlineData("Production")]
    [InlineData("sandbox ")]
    [InlineData(null)]
    public async Task An_unknown_environment_is_refused_and_nothing_is_sent(string? environment)
    {
        var result = await SendAsync(Push() with { Environment = environment! });

        result.Outcome.Should().Be(ApnsOutcome.InvalidPush);
        result.Detail.Should().Contain("environment");
        Apple.Connections.Should().Be(0);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc/../../other")]
    [InlineData("abcd?x=1")]
    [InlineData("abcd ef")]
    [InlineData("xyz")]
    public async Task A_push_token_that_would_change_the_address_is_not_sent(string token)
    {
        var result = await SendAsync(Push() with { Token = token });

        result.Outcome.Should().Be(ApnsOutcome.InvalidPush);
        Apple.Connections.Should().Be(0);
    }

    [Theory]
    [InlineData("a\r\nauthorization: x")]
    [InlineData("a b")]
    [InlineData("é")]
    [InlineData("")]
    public async Task A_value_that_no_header_can_hold_is_not_sent(string value)
    {
        ApnsPush[] pushes =
            [Push() with { Topic = value }, Push() with { PushType = value }, Push() with { CollapseId = value }];

        foreach (var push in pushes)
            (await SendAsync(push)).Outcome.Should().Be(ApnsOutcome.InvalidPush);

        Apple.Connections.Should().Be(0);
    }

    [Fact]
    public async Task A_value_too_long_to_be_sent_is_not_reported_as_a_push_without_an_answer()
    {
        var value = new string('a', 200_000);
        ApnsPush[] pushes =
            [Push() with { Token = value }, Push() with { Topic = value }, Push() with { CollapseId = value }];

        foreach (var push in pushes)
            (await SendAsync(push)).Outcome.Should().Be(ApnsOutcome.InvalidPush);
    }

    [Fact]
    public async Task A_410_says_since_when_the_push_token_is_not_valid()
    {
        var since = Start.AddDays(-3).AddMilliseconds(123);
        Apple.Answer = _ => Answer(AppleAnswer.Refusal(410, "Unregistered", timestamp: since));

        var result = await SendAsync();

        result.Should().BeEquivalentTo(
            new ApnsResult(ApnsOutcome.Refused, 410, "Unregistered", TokenInvalidSince: since),
            options => options.Excluding(r => r.ApnsId));
        Apple.Received.Should().ContainSingle("an answer is not tried again");
    }

    [Fact]
    public async Task A_429_says_how_long_to_wait_in_seconds()
    {
        Apple.Answer = _ => Answer(AppleAnswer.Refusal(429, "TooManyRequests", retryAfter: "120"));

        var result = await SendAsync();

        result.Status.Should().Be(429);
        result.Reason.Should().Be("TooManyRequests");
        result.RetryAfter.Should().Be(TimeSpan.FromMinutes(2));
        Apple.Received.Should().ContainSingle();
    }

    [Theory]
    [InlineData(90, 90)]
    [InlineData(-90, 0)]
    public async Task A_date_in_Retry_After_becomes_the_time_from_now(int secondsFromNow, int expected)
    {
        Apple.Answer = _ => Answer(
            AppleAnswer.Refusal(503, "Shutdown", retryAfter: Start.AddSeconds(secondsFromNow).ToString("R")));

        (await SendAsync()).RetryAfter.Should().Be(TimeSpan.FromSeconds(expected));
    }

    [Theory]
    [InlineData(400, "BadDeviceToken")]
    [InlineData(403, "BadEnvironmentKeyIdInToken")]
    [InlineData(413, "PayloadTooLarge")]
    [InlineData(500, "InternalServerError")]
    [InlineData(503, "ServiceUnavailable")]
    public async Task A_refusal_comes_back_with_its_reason_after_one_try(int status, string reason)
    {
        Apple.Answer = _ => Answer(AppleAnswer.Refusal(status, reason));

        var result = await SendAsync();

        result.Should().BeEquivalentTo(
            new ApnsResult(ApnsOutcome.Refused, status, reason), options => options.Excluding(r => r.ApnsId));
        Apple.Received.Should().ContainSingle();
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>bad gateway</html>")]
    [InlineData("[]")]
    [InlineData("""{"reason":7,"timestamp":"soon"}""")]
    [InlineData("""{"timestamp":99999999999999999}""")]
    [InlineData("""{"timestamp":-1}""")]
    [InlineData("""{"reason":"\ud800"}""")]
    public async Task An_answer_in_an_unknown_form_is_still_a_refusal(string body)
    {
        Apple.Answer = _ => Answer(AppleAnswer.Raw(502, body));

        var result = await SendAsync();

        result.Should().BeEquivalentTo(
            new ApnsResult(ApnsOutcome.Refused, 502), options => options.Excluding(r => r.ApnsId));
    }

    [Fact]
    public async Task An_answer_that_breaks_off_after_its_status_is_an_answer_and_is_not_tried_again()
    {
        Apple.Answer = _ => Answer(AppleAnswer.BrokenOff(500));

        var result = await SendAsync();

        result.Outcome.Should().Be(ApnsOutcome.Refused);
        result.Status.Should().Be(500);
        Apple.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task An_answer_that_stops_after_its_status_ends_with_the_time_of_the_try_and_is_not_tried_again()
    {
        Apple.Answer = _ => Answer(AppleAnswer.Stalled(503));
        await using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meters = services.GetRequiredService<IMeterFactory>();
        var statusCame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, self) =>
            {
                if (instrument.Meter.Scope == meters && instrument.Name == "http.client.request.duration")
                    self.EnableMeasurementEvents(instrument);
            },
        };
        listener.SetMeasurementEventCallback<double>((_, _, _, _) => statusCame.TrySetResult());
        listener.Start();
        using var client = new ApnsClient(Clock, () =>
        {
            var handler = Apple.Lead(ApnsClient.CreateHandler());
            handler.MeterFactory = meters;
            return handler;
        });

        var sending = SendAsync(Push(), client);
        await statusCame.Task.WaitAsync(Eventually.DefaultPatience);
        Clock.Advance(ApnsClient.AttemptTimeout);

        var result = await sending;
        result.Outcome.Should().Be(ApnsOutcome.Refused);
        result.Status.Should().Be(503);
        Apple.Received.Should().ContainSingle();
    }

    [Fact]
    public async Task Without_an_answer_the_push_is_sent_twice_and_not_a_third_time()
    {
        Apple.Answer = _ => AppleAnswer.Silence;

        var sending = SendAsync();
        await TriesAsync(1);
        await ReceivedAsync(1);
        Clock.Advance(ApnsClient.AttemptTimeout - TimeSpan.FromMilliseconds(1));
        sending.IsCompleted.Should().BeFalse();
        Clock.Created(timer => timer.DueTime == ApnsClient.AttemptTimeout).Should().Be(1);
        Clock.Advance(TimeSpan.FromMilliseconds(1));
        await TriesAsync(2);
        await ReceivedAsync(2);
        Clock.Advance(ApnsClient.AttemptTimeout);

        var result = await sending;
        result.Outcome.Should().Be(ApnsOutcome.NoAnswer);
        result.Status.Should().BeNull();
        Apple.Received.Should().HaveCount(2);
        Apple.Received[1].Should().BeEquivalentTo(
            Apple.Received[0], "the second one must replace the first by its collapse id");
    }

    [Fact]
    public async Task The_answer_to_the_second_try_counts()
    {
        Apple.Answer = _ => Apple.Received.Count == 1 ? AppleAnswer.Silence : Answer(AppleAnswer.Accepted);

        var sending = SendAsync();
        await TriesAsync(1);
        await ReceivedAsync(1);
        Clock.Advance(ApnsClient.AttemptTimeout);

        (await sending).Outcome.Should().Be(ApnsOutcome.Accepted);
        Apple.Received.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_connection_that_the_network_lost_is_replaced_for_the_second_try()
    {
        await SendAsync();
        Apple.LoseConnections();

        var result = await SendAsync();

        result.Outcome.Should().Be(ApnsOutcome.Accepted);
        Apple.Received.Select(push => push.Connection).Distinct().Should().HaveCount(2);
    }

    [Fact]
    public async Task The_caller_can_stop_a_push_and_it_is_not_tried_again()
    {
        Apple.Answer = _ => AppleAnswer.Silence;
        using var caller = new CancellationTokenSource();

        var sending = Client.SendAsync(Push(), caller.Token);
        await ReceivedAsync(1);
        await caller.CancelAsync();

        await sending.Awaiting(task => task).Should().ThrowAsync<OperationCanceledException>();
        Clock.Created(timer => timer.DueTime == ApnsClient.AttemptTimeout).Should().Be(1);
    }

    [Fact]
    public async Task A_server_that_nothing_listens_at_is_no_answer()
    {
        using var client = new ApnsClient(Clock, () =>
        {
            var handler = ApnsClient.CreateHandler();
            handler.UseProxy = false;
            handler.ConnectCallback = (_, _) => throw new HttpRequestException(
                HttpRequestError.ConnectionError, "no route to a-secret-host");
            return handler;
        });

        var result = await SendAsync(Push(), client);

        result.Should().Be(new ApnsResult(ApnsOutcome.NoAnswer, Detail: "ConnectionError; then ConnectionError"));
    }

    [Fact]
    public async Task The_key_can_be_the_p8_file_or_the_bytes_in_it()
    {
        using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Apple.Trust(Team, "KEYPEM0001", pair);
        var file = new ApnsKey(Team, "KEYPEM0001", Encoding.ASCII.GetBytes(pair.ExportPkcs8PrivateKeyPem() + "\n"));

        file.CanSign().Should().BeTrue();
        Key.CanSign().Should().BeTrue();
        (await SendAsync(Push(file))).Outcome.Should().Be(ApnsOutcome.Accepted);
        (await SendAsync(Push(Key))).Outcome.Should().Be(ApnsOutcome.Accepted);
    }

    public static TheoryData<string> UnreadableKeys => new(MakeUnreadable.Keys);

    private static readonly Dictionary<string, Func<byte[]>> MakeUnreadable = new()
    {
        ["nothing"] = () => [],
        ["text"] = () => "not a key"u8.ToArray(),
        ["a broken file"] = () => "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----"u8.ToArray(),
        ["an RSA key"] = () => { using var rsa = RSA.Create(2048); return rsa.ExportPkcs8PrivateKey(); },
        ["a key on another curve"] = () => { using var key = ECDsa.Create(ECCurve.NamedCurves.nistP384); return key.ExportPkcs8PrivateKey(); },
        ["a key on a curve that does not exist"] = () =>
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var bytes = key.ExportPkcs8PrivateKey();
            byte[] curve = [0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07];
            bytes[bytes.AsSpan().IndexOf(curve) + curve.Length - 1] = 0x7F;
            return bytes;
        },
        ["a public key"] = () => { using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256); return Encoding.ASCII.GetBytes(key.ExportSubjectPublicKeyInfoPem()); },
        ["a file with a password"] = () =>
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return Encoding.ASCII.GetBytes(key.ExportEncryptedPkcs8PrivateKeyPem(
                "password", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
        },
    };

    [Theory]
    [MemberData(nameof(UnreadableKeys))]
    public async Task A_key_that_cannot_be_read_is_an_answer_and_no_exception(string kind)
    {
        var key = new ApnsKey(Team, KeyId, MakeUnreadable[kind]());

        var result = await SendAsync(Push(key));

        key.CanSign().Should().BeFalse();
        result.Outcome.Should().Be(ApnsOutcome.UnreadableKey);
        result.Detail.Should().Contain("private key");
        Apple.Connections.Should().Be(0);
    }

    private static Task<AppleAnswer?> Answer(AppleAnswer answer) => Task.FromResult<AppleAnswer?>(answer);
}
