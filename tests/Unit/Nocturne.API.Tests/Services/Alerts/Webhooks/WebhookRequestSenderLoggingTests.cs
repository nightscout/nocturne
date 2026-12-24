using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Webhooks;

/// <summary>
/// The address of a chat or automation webhook is itself the secret, so a failed send names its
/// origin and its place in the list, and nothing after the origin.
/// </summary>
[Trait("Category", "Unit")]
public class WebhookRequestSenderLoggingTests
{
    private const string Tail = "/services/T0/s3cret-path?key=s3cret-query#s3cret-fragment";

    private const string Delivered = "https://203.0.113.99/hook";

    private readonly ListLogger<WebhookRequestSender> _logger = new();

    [Fact]
    public async Task A_refused_destination_is_logged_by_its_origin()
    {
        await SendAsync("http://169.254.169.254:8080" + Tail, new Answering(_ => throw new InvalidOperationException()));

        LogsOnly("http://169.254.169.254:8080", "not allowed");
    }

    [Fact]
    public async Task A_refusing_receiver_is_logged_by_its_origin()
    {
        await SendAsync(
            "https://s3cret-user:s3cret-password@203.0.113.10" + Tail,
            new Answering(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));

        LogsOnly("https://203.0.113.10", "NotFound");
    }

    [Fact]
    public async Task An_unreachable_receiver_is_logged_by_its_origin()
    {
        await SendAsync("https://203.0.113.10" + Tail, new Answering(_ => throw new HttpRequestException("refused")));

        LogsOnly("https://203.0.113.10", "Failed to send");
    }

    [Fact]
    public async Task A_receiver_that_never_answers_is_logged_by_its_origin()
    {
        var time = new FakeTimeProvider();
        var send = SendAsync(
            "https://203.0.113.10" + Tail,
            new Answering(async ct =>
            {
                time.Advance(AlertDeliveryClient.Timeout);
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage();
            }),
            time);

        await send;

        LogsOnly("https://203.0.113.10", "timed out");
    }

    [Theory]
    [InlineData("hooks.example/services/s3cret")]
    [InlineData("s3cret")]
    [InlineData("ftp://hooks.example/s3cret")]
    [InlineData("s3cret:token")]
    public async Task A_destination_that_is_no_web_address_is_not_logged(string url)
    {
        await SendAsync(url, new Answering(_ => throw new InvalidOperationException()));

        LogsOnly("(not an http or https URL)", "not allowed");
    }

    [Theory]
    [InlineData('\u2028')]
    [InlineData('\u202E')]
    [InlineData('\u2066')]
    public async Task A_host_cannot_forge_a_log_line(char unsafeCharacter)
    {
        await SendAsync($"ftp://a{unsafeCharacter}b.example/x", new Answering(_ => throw new InvalidOperationException()));
        await SendAsync($"https://a{unsafeCharacter}b.example/x", new Answering(_ => throw new InvalidOperationException()));

        _logger.Warnings.Should().HaveCount(2);
        _logger.Text.Should().NotContain(text => text.Contains(unsafeCharacter));
    }

    private void LogsOnly(string shown, string reason)
    {
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain($" {shown}, address 2 of 3").And.Contain(reason);
        _logger.Text.Should().Contain(shown).And.NotContain(text => text.Contains("s3cret"));
    }

    private async Task SendAsync(string url, HttpMessageHandler handler, TimeProvider? time = null)
    {
        var failed = await WebhookTestHarness.Sender(handler, timeProvider: time, resolver: (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([]), logger: _logger)
            .SendAsync(["", Delivered, url, Delivered], "{}", secret: null);

        failed.Should().Equal(url);
    }

    private sealed class Answering(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.AbsoluteUri == Delivered
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
                : answer(ct);
    }
}
