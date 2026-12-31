using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Webhooks;

/// <summary>
/// The address of a chat or automation webhook is itself the secret, so a failed send names its place in
/// the list and no part of the address.
/// </summary>
[Trait("Category", "Unit")]
public class WebhookRequestSenderLoggingTests
{
    private const string Tail = "/services/T0/s3cret-path?key=s3cret-query#s3cret-fragment";

    private const string Delivered = "https://203.0.113.99/hook";

    private readonly ListLogger<WebhookRequestSender> _logger = new();

    [Fact]
    public async Task A_refused_destination_is_logged_by_its_position()
    {
        await SendAsync("http://s3cret-refused.example:8080" + Tail, new Answering(_ => throw new InvalidOperationException()));

        LogsOnly("not allowed");
    }

    [Fact]
    public async Task A_refusing_receiver_is_logged_by_its_position()
    {
        await SendAsync(
            "https://s3cret-user:s3cret-password@s3cret-host.example" + Tail,
            new Answering(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));

        LogsOnly("NotFound");
    }

    [Fact]
    public async Task An_unreachable_receiver_is_logged_by_its_position()
    {
        await SendAsync("https://s3cret-host.example" + Tail, new Answering(_ => throw new HttpRequestException(
            HttpRequestError.ConnectionError,
            "Connection refused (s3cret-host.example:443)",
            new SocketException((int)SocketError.ConnectionRefused, "s3cret-host.example:443"))));

        LogsOnly("Failed to send instance 7 to webhook address 2 of 3: ConnectionError (ConnectionRefused)");
    }

    [Fact]
    public void A_connection_fault_is_named_without_the_host_or_an_address()
    {
        static HttpRequestException Failed(Exception inner) =>
            new(HttpRequestError.ConnectionError, "s3cret-host.example:443", inner);
        static SocketException Socket(SocketError error) => new((int)error, "s3cret-host.example:443");

        AlertDeliveryClient.FaultOf(Failed(new AggregateException(
                Socket(SocketError.NetworkUnreachable), Socket(SocketError.TimedOut), Socket(SocketError.TimedOut))))
            .Should().Be("ConnectionError (NetworkUnreachable, TimedOut)");
        AlertDeliveryClient.FaultOf(Failed(new HttpRequestException("Refusing to reach 's3cret-host.example'")))
            .Should().Contain("not allowed").And.NotContain("s3cret");
        AlertDeliveryClient.FaultOf(Failed(new IOException("s3cret-host.example")))
            .Should().Be("ConnectionError (IOException)");
    }

    [Fact]
    public async Task A_receiver_that_never_answers_is_logged_by_its_position()
    {
        var time = new FakeTimeProvider();
        var send = SendAsync(
            "https://s3cret-host.example" + Tail,
            new Answering(async ct =>
            {
                time.Advance(AlertDeliveryClient.Timeout);
                await Task.Delay(Timeout.Infinite, ct);
                return new HttpResponseMessage();
            }),
            time);

        await send;

        LogsOnly("timed out");
    }

    [Theory]
    [InlineData("hooks.example/services/s3cret")]
    [InlineData("s3cret")]
    [InlineData("ftp://hooks.example/s3cret")]
    [InlineData("s3cret:token")]
    public async Task A_destination_that_is_no_web_address_is_not_logged(string url)
    {
        await SendAsync(url, new Answering(_ => throw new InvalidOperationException()));

        LogsOnly("not allowed");
    }

    [Theory]
    [InlineData('\n')]
    [InlineData('\u2028')]
    [InlineData('\u2066')]
    public async Task A_host_cannot_forge_a_log_line(char unsafeCharacter)
    {
        await SendAsync($"https://s3cret{unsafeCharacter}host.example/x", new Answering(_ => throw new InvalidOperationException()));

        LogsOnly("not allowed");
        _logger.Text.Should().NotContain(text => text.Contains(unsafeCharacter));
    }

    private void LogsOnly(string reason)
    {
        _logger.Warnings.Should().ContainSingle().Which.Should().Contain(" address 2 of 3").And.Contain("instance 7").And.Contain(reason);
        _logger.Text.Should().NotContain(text => text.Contains("s3cret"));
    }

    private async Task SendAsync(string url, HttpMessageHandler handler, TimeProvider? time = null)
    {
        var failed = await WebhookTestHarness.Sender(handler, timeProvider: time, resolver: Resolve, logger: _logger)
            .SendAsync(["", Delivered, url, Delivered], "{}", secret: null, "instance 7");

        failed.Should().Equal(url);
    }

    private static ValueTask<IReadOnlyList<IPAddress>> Resolve(string host, CancellationToken ct) =>
        ValueTask.FromResult<IReadOnlyList<IPAddress>>(
            host == "s3cret-host.example" ? [IPAddress.Parse("203.0.113.10")] : []);

    private sealed class Answering(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.AbsoluteUri == Delivered
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
                : answer(ct);
    }
}
