using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Infrastructure.Apns;
using Nocturne.Services.Push.Contracts;
using Nocturne.Tests.Shared.Apns;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Services.Push.Tests;

[Trait("Category", "Unit")]
public class PushTests : PushServiceTest
{
    [Fact]
    public async Task A_widget_push_has_the_headers_and_the_body_that_Apple_asks_for()
    {
        var service = await StartAsync();
        var request = Widget();

        var answer = await AnswerAsync(service, request);

        answer.Outcome.Should().Be(PushOutcomes.Accepted);
        answer.Status.Should().Be(200);
        answer.ApnsId.Should().NotBeNullOrEmpty();
        var got = Apple.Received.Should().ContainSingle().Subject;
        got.Host.Should().Be("api.push.apple.com");
        got.Path.Should().Be($"/3/device/{request.Token}");
        got.Body.Should().Be("""{"aps":{"content-changed":true}}""");
        got.Headers["apns-push-type"].Should().Be("widgets");
        got.Headers["apns-topic"].Should().Be("org.example.app.push-type.widgets");
        got.Headers["apns-priority"].Should().Be("10");
        got.Headers["apns-collapse-id"].Should().Be("widgets");
        got.Headers["apns-expiration"].Should().Be(Start.AddMinutes(10).ToUnixTimeSeconds().ToString());
    }

    [Fact]
    public async Task A_request_in_plain_JSON_works_so_the_names_on_the_wire_stay()
    {
        var service = await StartAsync();

        using var response = await PostAsync(service, """
            {"kind":"widget","appId":"org.example.app","environment":"sandbox","token":"00ff","lifetimeSeconds":0,"collapseId":"w"}
            """);

        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        answer.Select(field => field.Key).Should().BeEquivalentTo(
            ["outcome", "status", "reason", "tokenInvalidSinceMills", "retryAfterSeconds", "apnsId"]);
        answer["outcome"]!.GetValue<string>().Should().Be("accepted");
        var got = Apple.Received.Single();
        got.Host.Should().Be("api.sandbox.push.apple.com");
        got.Headers["apns-expiration"].Should().Be("0");
    }

    [Fact]
    public async Task A_410_brings_the_reason_and_the_time_since_when_the_push_token_is_not_valid()
    {
        var service = await StartAsync();
        var since = Start.AddDays(-2).AddMilliseconds(345);
        Apple.Answer = _ => Answer(AppleAnswer.Refusal(410, "Unregistered", timestamp: since));

        var answer = await AnswerAsync(service);

        answer.Should().BeEquivalentTo(
            new PushAnswer(PushOutcomes.Refused, 410, "Unregistered", since.ToUnixTimeMilliseconds()),
            options => options.Excluding(a => a.ApnsId));
    }

    [Theory]
    [InlineData(400, "BadDeviceToken", null, null)]
    [InlineData(403, "InvalidProviderToken", null, null)]
    [InlineData(429, "TooManyRequests", "90", 90L)]
    [InlineData(500, "InternalServerError", null, null)]
    [InlineData(503, "ServiceUnavailable", "7", 7L)]
    public async Task Each_other_answer_of_Apple_gets_to_the_caller_with_status_200(
        int status, string reason, string? retryAfter, long? seconds)
    {
        var service = await StartAsync();
        Apple.Answer = _ => Answer(AppleAnswer.Refusal(status, reason, retryAfter: retryAfter));

        var answer = await AnswerAsync(service);

        answer.Should().BeEquivalentTo(
            new PushAnswer(PushOutcomes.Refused, status, reason, RetryAfterSeconds: seconds),
            options => options.Excluding(a => a.ApnsId));
        Apple.Received.Should().ContainSingle("what to do after a refusal is for the caller to decide");
    }

    [Fact]
    public async Task When_Apple_does_not_answer_the_caller_gets_that_after_two_tries()
    {
        var service = await StartAsync();
        Apple.Answer = _ => AppleAnswer.Silence;

        var sending = AnswerAsync(service);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await Clock.WaitForCreatedAsync(attempt, timer => timer.DueTime == ApnsClient.AttemptTimeout, $"try {attempt}");
            await Eventually.UntilAsync($"push {attempt}", () => Apple.Received.Count == attempt);
            Clock.Advance(ApnsClient.AttemptTimeout);
        }

        (await sending).Should().Be(new PushAnswer(PushOutcomes.NoAnswer));
        PushRoutes.LongestAnswer.Should().BeGreaterThan(2 * ApnsClient.AttemptTimeout);
    }

    [Fact]
    public async Task A_caller_that_goes_away_stops_the_second_try()
    {
        var service = await StartAsync();
        Apple.Answer = _ => AppleAnswer.Silence;
        using var caller = new CancellationTokenSource();

        var sending = service.PostAsync(
            PushRoutes.Push, new StringContent(WidgetJson().ToJsonString(), Encoding.UTF8), caller.Token);
        await Eventually.UntilAsync("the push", () => Apple.Received.Count == 1);
        await caller.CancelAsync();

        await sending.Awaiting(task => task).Should().ThrowAsync<OperationCanceledException>();
        await Eventually.UntilAsync("the service to give up", () => Apple.Abandoned == 1);
        Clock.Advance(ApnsClient.AttemptTimeout);
        Apple.Received.Should().ContainSingle();
    }

    [Theory]
    [InlineData("liveactivity")]
    [InlineData("Widget")]
    [InlineData("")]
    public async Task An_unknown_kind_is_refused_by_name_also_with_fields_of_its_own(string kind)
    {
        var service = await StartAsync();
        var request = WidgetJson();
        request["kind"] = kind;
        request["content"] = new JsonObject { ["anything"] = 1 };

        using var response = await PostAsync(service, request.ToJsonString());

        (await RefusalAsync(response, HttpStatusCode.BadRequest)).Should().Be(PushRefusals.UnknownKind);
        Apple.Connections.Should().Be(0);
    }

    [Theory]
    [InlineData("org.example.other")]
    [InlineData("org.example.APP")]
    [InlineData("org.example.app.push-type.widgets")]
    [InlineData("")]
    public async Task An_app_that_is_not_on_the_list_is_refused_before_Apple(string appId)
    {
        var service = await StartAsync();
        var request = WidgetJson();
        request["appId"] = appId;

        using var response = await PostAsync(service, request.ToJsonString());

        (await RefusalAsync(response, HttpStatusCode.Forbidden)).Should().Be(PushRefusals.UnknownApp);
        Apple.Connections.Should().Be(0);
    }

    public static TheoryData<string> BadBodies => new(
        "", "null", "[]", "\"widget\"", "{", "{}", """{"kind":"\ud800"}""", """{"\ud800":1}""", """{"kind":7}""", """{"kind":null}""",
        With("glucose", 120), With("environment", "development"), With("token", "not hex"), With("token", null),
        With("collapseId", "a b"), With("collapseId", null), With("appId", null), With("lifetimeSeconds", -1),
        With("lifetimeSeconds", PushRequest.LongestLifetimeSeconds + 1), With("lifetimeSeconds", "600"),
        Without("collapseId"), Without("token"), Without("lifetimeSeconds"), Without("environment"), Without("appId"), Without("kind"),
        WidgetJson().ToJsonString().Replace("{", """{"token":"00",""", StringComparison.Ordinal));

    [Theory]
    [MemberData(nameof(BadBodies))]
    public async Task A_body_that_is_not_a_request_is_refused_before_Apple(string body)
    {
        var service = await StartAsync();

        using var response = await PostAsync(service, body);

        (await RefusalAsync(response, HttpStatusCode.BadRequest)).Should().Be(PushRefusals.InvalidRequest);
        Apple.Connections.Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_body_over_the_limit_is_refused_with_and_without_its_length(bool chunked)
    {
        var service = await StartAsync();
        var body = With("collapseId", new string('a', PushHost.MaxRequestBodySize));
        using var request = new HttpRequestMessage(HttpMethod.Post, PushRoutes.Push) { Content = new StringContent(body) };
        request.Headers.TransferEncodingChunked = chunked;

        using var response = await service.SendAsync(request);

        (await RefusalAsync(response, HttpStatusCode.RequestEntityTooLarge)).Should().Be(PushRefusals.TooLarge);
        Apple.Connections.Should().Be(0);
    }

    [Fact]
    public async Task A_body_that_comes_too_slowly_is_a_request_to_send_again()
    {
        var service = await StartAsync(replace: services => services.Configure<KestrelServerOptions>(
            kestrel => kestrel.Limits.MinRequestBodyDataRate = new MinDataRate(1000, TimeSpan.FromSeconds(1.5))));
        using var socket = new TcpClient();
        await socket.ConnectAsync(service.BaseAddress!.Host, service.BaseAddress.Port);
        await using var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST /push HTTP/1.1\r\nHost: push\r\nAuthorization: Bearer {CallerKey}\r\nContent-Length: 200\r\n\r\n{{"));

        var answer = await new StreamReader(stream).ReadToEndAsync().WaitAsync(Eventually.DefaultPatience);

        answer.Should().StartWith("HTTP/1.1 408").And.Contain($"\"{PushRefusals.TooSlow}\"");
        Apple.Connections.Should().Be(0);
    }

    [Fact]
    public void The_environments_are_those_of_the_Apple_client()
    {
        PushEnvironments.Production.Should().Be(ApnsEnvironment.Production);
        PushEnvironments.Sandbox.Should().Be(ApnsEnvironment.Sandbox);
    }

    private static string With(string field, JsonNode? value)
    {
        var request = WidgetJson();
        request[field] = value;
        return request.ToJsonString();
    }

    private static string Without(string field)
    {
        var request = WidgetJson();
        request.Remove(field);
        return request.ToJsonString();
    }

    private static Task<AppleAnswer?> Answer(AppleAnswer answer) => Task.FromResult<AppleAnswer?>(answer);
}
