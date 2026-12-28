using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public class OperatorWebhookTests
{
    private const string Url = "https://operator.example/hook";

    public static readonly TheoryData<string> Clients =
    [
        OperatorWebhook.AccountLinkClient,
        OperatorWebhook.SlugValidationClient,
        OperatorWebhook.UsernameValidationClient,
        OperatorWebhook.ReferralLinkClient,
        OperatorWebhook.EmailConfirmedClient,
    ];

    private sealed record Answer(bool IsValid);

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => answer(ct);
    }

    private static Handler Silent(TaskCompletionSource? arrived = null) => new(async ct =>
    {
        arrived?.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    });

    private static Handler Answering(HttpStatusCode status, string body = "") => new(_ =>
        Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));

    private static HttpClient Client(Handler handler, TimeSpan? timeout = null) =>
        new(handler) { Timeout = timeout ?? OperatorWebhook.Timeout };

    [Fact]
    public async Task AWebhookThatDoesNotAnswerInTime_IsTimedOutNotThrown()
    {
        using var client = Client(Silent(), TimeSpan.FromMilliseconds(50));

        var result = await OperatorWebhook.PostAsync<Answer>(client, Url, new { slug = "a" }, CancellationToken.None);

        result.Outcome.Should().Be(OperatorWebhookOutcome.TimedOut);
        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task ACallerThatCancels_IsNotMistakenForATimeout()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(Silent(arrived));
        using var cts = new CancellationTokenSource();

        var call = OperatorWebhook.PostAsync<Answer>(client, Url, new { slug = "a" }, cts.Token);
        await arrived.Task;
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => call).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ACallerThatCancelsABodylessPost_IsNotMistakenForATimeout()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(Silent(arrived));
        using var cts = new CancellationTokenSource();

        var call = OperatorWebhook.PostAsync(client, Url, new { slug = "a" }, cts.Token);
        await arrived.Task;
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => call).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task AnAnswer_IsReadAsTheRequestedType()
    {
        using var client = Client(Answering(HttpStatusCode.OK, """{"isValid":false}"""));

        var result = await OperatorWebhook.PostAsync<Answer>(client, Url, new { slug = "a" }, CancellationToken.None);

        result.Outcome.Should().Be(OperatorWebhookOutcome.Answered);
        result.Value.Should().Be(new Answer(false));
    }

    [Fact]
    public async Task ANonSuccessStatus_IsRefusedWithItsStatus()
    {
        using var client = Client(Answering(HttpStatusCode.ServiceUnavailable, """{"isValid":false}"""));

        var result = await OperatorWebhook.PostAsync<Answer>(client, Url, new { slug = "a" }, CancellationToken.None);

        result.Outcome.Should().Be(OperatorWebhookOutcome.Refused);
        result.StatusCode.Should().Be(503);
        result.Value.Should().BeNull();
    }

    [Fact]
    public async Task ABodyThatIsNotTheExpectedJson_IsUnreadable()
    {
        using var client = Client(Answering(HttpStatusCode.OK, "not json"));

        var result = await OperatorWebhook.PostAsync<Answer>(client, Url, new { slug = "a" }, CancellationToken.None);

        result.Outcome.Should().Be(OperatorWebhookOutcome.Unreadable);
    }

    [Fact]
    public async Task ATransportError_IsUnreachable()
    {
        using var client = Client(new Handler(_ => throw new HttpRequestException("down", null, HttpStatusCode.BadGateway)));

        var result = await OperatorWebhook.PostAsync<Answer>(client, Url, new { slug = "a" }, CancellationToken.None);

        result.Outcome.Should().Be(OperatorWebhookOutcome.Unreachable);
    }

    [Theory]
    [MemberData(nameof(Clients))]
    public void EveryOperatorWebhookClient_IsRegisteredWithTheShortTimeout(string name)
    {
        var config = new ConfigurationBuilder().Build();
        using var provider = new ServiceCollection().AddAuthenticationAndIdentity(config).BuildServiceProvider();

        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);

        client.Timeout.Should().Be(OperatorWebhook.Timeout);
    }

    [Theory]
    [MemberData(nameof(Clients))]
    public async Task EveryOperatorWebhookClient_DoesNotFollowARedirect(string name)
    {
        await using var server = new WireRecordingServer(redirectTo: "/elsewhere");
        var config = new ConfigurationBuilder().Build();
        using var provider = new ServiceCollection().AddAuthenticationAndIdentity(config).BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        client.Timeout = TimeSpan.FromMinutes(2);

        var result = await OperatorWebhook.PostAsync(client, $"{server.Url}/hook", new { slug = "a" }, CancellationToken.None);

        result.Outcome.Should().Be(OperatorWebhookOutcome.Refused);
        result.StatusCode.Should().Be(302);
        server.Received.Should().ContainSingle();
    }
}
