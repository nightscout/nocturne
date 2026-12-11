using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Auth;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
public class OperatorWebhookEmailConfirmedNotifierTests
{
    private const string WebhookUrl = "https://operator.example/email-confirmed?key=secret-key";
    private const string Address = "a@example.test";
    private static readonly DateTime ConfirmedAt = new(2026, 11, 21, 10, 30, 0, DateTimeKind.Utc);

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!, await request.Content!.ReadAsStringAsync(ct)));
            return await answer(request);
        }
    }

    private readonly ListLogger<OperatorWebhookEmailConfirmedNotifier> _logger = new();

    private OperatorWebhookEmailConfirmedNotifier Notifier(Handler handler, string? url = WebhookUrl)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(OperatorWebhook.EmailConfirmedClient))
            .Returns(() => new HttpClient(handler, disposeHandler: false));
        return new OperatorWebhookEmailConfirmedNotifier(
            factory.Object, Options.Create(new OperatorConfiguration { EmailConfirmedWebhookUrl = url }), _logger);
    }

    private static Handler Answering(HttpStatusCode status) =>
        new(_ => Task.FromResult(new HttpResponseMessage(status)));

    [Fact]
    public async Task TheBody_IsExactlyTheDocumentedShape_PostedToTheConfiguredUrl()
    {
        var handler = Answering(HttpStatusCode.NoContent);
        var subjectId = Guid.CreateVersion7();

        await Notifier(handler).NotifyAsync(subjectId, $"  {Address} ", ConfirmedAt);

        var (method, uri, body) = handler.Requests.Should().ContainSingle().Subject;
        method.Should().Be(HttpMethod.Post);
        uri.Should().Be(new Uri(WebhookUrl));
        using var json = JsonDocument.Parse(body);
        json.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("subjectId", "email", "confirmedAt");
        json.RootElement.GetProperty("subjectId").GetGuid().Should().Be(subjectId);
        json.RootElement.GetProperty("email").GetString().Should().Be(Address);
        json.RootElement.GetProperty("confirmedAt").GetString().Should().Be("2026-11-21T10:30:00Z");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Unset_SendsNothing(string? url)
    {
        var handler = Answering(HttpStatusCode.OK);

        await Notifier(handler, url).NotifyAsync(Guid.CreateVersion7(), Address, ConfirmedAt);

        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusal_IsLoggedWithoutTheAddressOrTheUrl_AndNeverThrown()
    {
        var handler = Answering(HttpStatusCode.InternalServerError);

        var notify = () => Notifier(handler).NotifyAsync(Guid.CreateVersion7(), Address, ConfirmedAt);

        await notify.Should().NotThrowAsync();
        _logger.Entries.Should().ContainSingle();
        _logger.Entries.Should().NotContain(e => e.Message.Contains(Address) || e.Message.Contains("secret-key"));
    }

    [Fact]
    public async Task AnUnreachableReceiver_IsNeverThrown()
    {
        var handler = new Handler(_ => throw new HttpRequestException("down"));

        var notify = () => Notifier(handler).NotifyAsync(Guid.CreateVersion7(), Address, ConfirmedAt);

        await notify.Should().NotThrowAsync();
        _logger.Entries.Should().ContainSingle();
    }
}
