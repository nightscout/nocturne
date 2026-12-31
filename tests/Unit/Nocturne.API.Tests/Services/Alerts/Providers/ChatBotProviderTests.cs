using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Providers;

[Trait("Category", "Unit")]
public class ChatBotProviderTests
{
    private static AlertPayload CreateTestPayload(
        AlertRuleSeverity severity = AlertRuleSeverity.Critical) => new()
        {
            AlertType = AlertConditionType.Threshold,
            RuleName = "Low glucose",
            GlucoseValue = 55m,
            Trend = "Flat",
            TrendRate = -0.5m,
            ReadingTimestamp = DateTime.UtcNow,
            ExcursionId = Guid.NewGuid(),
            InstanceId = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            SubjectName = "Test",
            ActiveExcursionCount = 1,
            Severity = severity,
        };

    private const string TestInstanceKey = "test-instance-key";
    private const string TestTenantSlug = "acme";

    private static ChatBotProvider CreateProvider(
        HttpMessageHandler handler,
        string? webUrl = "https://web.example.com",
        string? baseDomain = null,
        string? instanceKey = TestInstanceKey,
        string? tenantSlug = TestTenantSlug,
        ILogger<ChatBotProvider>? logger = null)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };

        var httpClientFactoryMock = new Mock<IHttpClientFactory>();
        httpClientFactoryMock
            .Setup(f => f.CreateClient("ChatBot"))
            .Returns(httpClient);

        var configMock = new Mock<IConfiguration>();
        configMock.Setup(c => c["WEB_URL"]).Returns(webUrl);
        configMock.Setup(c => c["BASE_DOMAIN"]).Returns(baseDomain);
        configMock.Setup(c => c["INSTANCE_KEY"]).Returns(instanceKey);

        var tenantAccessor = tenantSlug is null
            ? new SettableTenantAccessor()
            : SettableTenantAccessor.Resolved(Guid.NewGuid(), tenantSlug, "Acme");

        logger ??= NullLoggerFactory.Instance.CreateLogger<ChatBotProvider>();

        return new ChatBotProvider(
            httpClientFactoryMock.Object,
            configMock.Object,
            tenantAccessor,
            logger);
    }

    [Theory]
    [InlineData("https://web.example.com")]
    [InlineData("https://web.example.com/")]
    public async Task SendAsync_PostsToCorrectUrl(string webUrl)
    {
        // Arrange
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler, webUrl);

        // Act
        await provider.SendAsync(Guid.NewGuid(), ChannelType.DiscordDm, "user-1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert
        handler.CapturedRequest.Should().NotBeNull();
        handler.CapturedRequest!.RequestUri!.ToString()
            .Should().Be("https://web.example.com/api/v4/bot/dispatch");
        handler.CapturedRequest.Method.Should().Be(HttpMethod.Post);
    }

    [Fact]
    public async Task SendAsync_IncludesDeliveryPayload()
    {
        // Arrange
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler);
        var deliveryId = Guid.NewGuid();

        // Act
        await provider.SendAsync(deliveryId, ChannelType.SlackDm, "dest-1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert
        handler.CapturedContent.Should().NotBeNullOrEmpty();
        var doc = JsonDocument.Parse(handler.CapturedContent!);
        var root = doc.RootElement;

        // System.Text.Json uses camelCase by default
        root.GetProperty("deliveryId").GetGuid().Should().Be(deliveryId);
        root.GetProperty("channelType").GetString().Should().Be("slack_dm");
        root.GetProperty("destination").GetString().Should().Be("dest-1");
        root.TryGetProperty("payload", out _).Should().BeTrue();
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, "critical")]
    [InlineData(AlertRuleSeverity.Warning, "warning")]
    [InlineData(AlertRuleSeverity.Info, "info")]
    public async Task SendAsync_SpellsSeverityForTheChatBot(AlertRuleSeverity severity, string expected)
    {
        // Arrange -- the chat bot matches these names literally to pick a card treatment,
        // and an unrecognised one degrades to a severity-less card rather than failing, so
        // a change of spelling here is silent on both sides of the boundary.
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler);

        // Act
        await provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(severity), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert
        var payload = JsonDocument.Parse(handler.CapturedContent!).RootElement.GetProperty("payload");
        var value = payload.GetProperty("severity");
        value.ValueKind.Should().Be(JsonValueKind.String);
        value.GetString().Should().Be(expected);
    }

    [Fact]
    public void EverySeverityHasADispatchSpelling()
    {
        // A severity added to the enum without a case above would reach the chat bot
        // unrecognised, which renders as no severity at all.
        Enum.GetValues<AlertRuleSeverity>().Should().HaveCount(3);
    }

    [Fact]
    public async Task SendAsync_SendsInstanceKeyServiceCredential()
    {
        // Arrange -- the dispatch route is internet-reachable through the gateway and
        // authenticates the caller on the instance-key digest plus the service marker.
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler);

        // Act
        await provider.SendAsync(Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert
        handler.CapturedRequest.Should().NotBeNull();
        handler.CapturedRequest!.Headers
            .GetValues(ServiceNames.Headers.InstanceKey).Single()
            .Should().Be(HashUtils.Sha256Hex(TestInstanceKey));
        handler.CapturedRequest.Headers
            .GetValues(ServiceNames.Headers.InstanceService).Single()
            .Should().Be(ServiceNames.NocturneApi);
    }

    [Fact]
    public async Task SendAsync_NamesTargetTenantInBody()
    {
        // Arrange
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler);

        // Act
        await provider.SendAsync(Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert -- the route scopes its API calls to this slug rather than a forwarded host
        handler.CapturedContent.Should().NotBeNullOrEmpty();
        JsonDocument.Parse(handler.CapturedContent!).RootElement
            .GetProperty("tenantSlug").GetString()
            .Should().Be(TestTenantSlug);
    }

    [Fact]
    public async Task SendAsync_ThrowsWithoutDispatching_WhenInstanceKeyNotConfigured()
    {
        // Arrange
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler, instanceKey: null);

        // Act
        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert -- an unauthenticated dispatch would be rejected, so none is sent. The throw
        // reaches AlertDeliveryService's MarkFailedAsync; a silent return would leave the
        // alert_deliveries row pending forever.
        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*instance key*");
        handler.CapturedRequest.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_ThrowsWithoutDispatching_WhenNoTenantResolved()
    {
        // Arrange
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler, tenantSlug: null);

        // Act
        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert
        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*tenant*");
        handler.CapturedRequest.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_PostsToTheInternalWebAddress()
    {
        // Arrange -- WEB_URL is the web app's address on the deployment's internal
        // network, so the dispatch never leaves it.
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler, webUrl: "http://nocturne-web:5173");

        // Act
        await provider.SendAsync(Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert
        handler.CapturedRequest!.RequestUri!.ToString()
            .Should().Be("http://nocturne-web:5173/api/v4/bot/dispatch");
    }

    [Fact]
    public async Task SendAsync_DoesNotFallBackToThePublicBaseUrl()
    {
        // Arrange -- only the public base domain is configured. Dispatching to the public
        // origin would hairpin an intra-cluster call out through the CDN and edge and back
        // in, carrying the instance-key service credential across the public internet.
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler, webUrl: "", baseDomain: "nocturne.run");

        // Act
        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert -- no request at all, rather than one to the public URL
        await act.Should().ThrowAsync<InvalidOperationException>();
        handler.CapturedRequest.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_ThrowsWithoutDispatching_WhenWebUrlNotConfigured()
    {
        // Arrange
        var handler = new MockHttpMessageHandler(HttpStatusCode.OK);
        var provider = CreateProvider(handler, webUrl: "", baseDomain: "");

        // Act
        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert -- no HTTP request, and the reason reaches the delivery row
        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*WEB_URL*");
        handler.CapturedRequest.Should().BeNull();
    }

    [Fact]
    public async Task SendAsync_ThrowsOnHttpFailure()
    {
        // Arrange
        var handler = new MockHttpMessageHandler(HttpStatusCode.InternalServerError);
        var provider = CreateProvider(handler);

        // Act
        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.TelegramDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task SendAsync_LogsNoFailureItRethrows_ForAnHttpFailure()
    {
        var logger = new ListLogger<ChatBotProvider>();
        var provider = CreateProvider(new MockHttpMessageHandler(HttpStatusCode.InternalServerError), logger: logger);

        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.TelegramDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        await act.Should().ThrowAsync<HttpRequestException>();
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning, "the delivery service logs the failure once");
    }

    [Fact]
    public async Task SendAsync_LogsNoFailureItRethrows_ForATimeout()
    {
        var logger = new ListLogger<ChatBotProvider>();
        var provider = CreateProvider(new TimesOut(), logger: logger);

        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.TelegramDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        (await act.Should().ThrowAsync<TimeoutException>()).WithMessage("*did not answer*");
        logger.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning, "the delivery service logs the failure once");
    }

    [Fact]
    public async Task SendAsync_PostsEveryEnvelopeField()
    {
        var handler = new MockHttpMessageHandler(HttpStatusCode.Accepted);
        var provider = CreateProvider(handler);
        var deliveryId = Guid.NewGuid();
        var payload = CreateTestPayload();
        var recipient = new ChatAlertRecipient { CanSetTherapy = true, CanChangeRule = true, HasFullAccess = true };

        await provider.SendAsync(deliveryId, ChannelType.TelegramGroup, "chat-9", payload, recipient, CancellationToken.None);

        var sent = JsonSerializer.Deserialize<ChatAlertDispatch>(
            handler.CapturedContent!, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        sent.Should().BeEquivalentTo(new ChatAlertDispatch
        {
            DeliveryId = deliveryId,
            ChannelType = ChannelType.TelegramGroup,
            Destination = "chat-9",
            TenantSlug = TestTenantSlug,
            Payload = payload,
            Recipient = recipient,
        });
    }

    [Theory]
    [InlineData("""{ "error": "Invalid alert dispatch" }""", "400: Invalid alert dispatch")]
    [InlineData("""{ "error": "tenantSlug is required" }""", "400: tenantSlug is required")]
    [InlineData("""{ "error": "" }""", "400 (Bad Request)")]
    [InlineData("""{ "error": 7 }""", "400 (Bad Request)")]
    [InlineData("""["Invalid alert dispatch"]""", "400 (Bad Request)")]
    [InlineData("Bad Request", "400 (Bad Request)")]
    [InlineData("", "400 (Bad Request)")]
    public async Task SendAsync_ARefusalCarriesTheReasonTheRouteGave(string body, string expected)
    {
        var provider = CreateProvider(new Answers(HttpStatusCode.BadRequest, body));

        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        refusal.Message.Should().Be(expected);
        refusal.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task SendAsync_ARefusalKeepsAtMost200CharactersOfTheReason()
    {
        var reason = new string('r', 199) + "st" + new string('x', 300);
        var provider = CreateProvider(new Answers(
            HttpStatusCode.BadRequest, JsonSerializer.Serialize(new { error = reason })));

        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.Message
            .Should().Be("400: " + new string('r', 199) + "s");
    }

    [Fact]
    public async Task SendAsync_ARefusalReasonCutAtAPairKeepsNoHalfOfIt()
    {
        var reason = new string('r', 199) + "\U0001F600" + new string('x', 300);
        var provider = CreateProvider(new Answers(
            HttpStatusCode.BadRequest, JsonSerializer.Serialize(new { error = reason })));

        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.Message
            .Should().Be("400: " + new string('r', 199));
    }

    [Fact]
    public async Task SendAsync_AReasonOfExactly200CharactersIsKeptWhole()
    {
        var reason = new string('r', 200);
        var provider = CreateProvider(new Answers(
            HttpStatusCode.BadRequest, JsonSerializer.Serialize(new { error = reason })));

        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        (await act.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().Be("400: " + reason);
    }

    private sealed class Answers(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private sealed class TimesOut : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new TaskCanceledException("The request timed out");
    }

    /// <summary>
    /// Test handler that captures outgoing requests and returns a configurable response.
    /// </summary>
    internal class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;

        public MockHttpMessageHandler(HttpStatusCode statusCode)
        {
            _statusCode = statusCode;
        }

        public HttpRequestMessage? CapturedRequest { get; private set; }
        public string? CapturedContent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedRequest = request;
            if (request.Content is not null)
                CapturedContent = await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(_statusCode);
        }
    }

    [Fact]
    public async Task SendAsync_AnUnreachableBotIsReportedWithoutItsAddress()
    {
        var unreachable = new HttpRequestException(
            HttpRequestError.ConnectionError,
            "Connection refused (s3cret-host:5173)",
            new SocketException((int)SocketError.ConnectionRefused, "s3cret-host:5173"));
        var provider = CreateProvider(new Unreachable(unreachable));

        var act = () => provider.SendAsync(
            Guid.NewGuid(), ChannelType.DiscordDm, "u1", CreateTestPayload(), ChatAlertRecipient.Unknown, CancellationToken.None);

        var failure = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        failure.Message.Should().Be("The chat bot could not be reached: ConnectionError (ConnectionRefused)");
        failure.ToString().Should().NotContain("s3cret-host");
        ChatBotProvider.FailureOf(failure).Should().Be(ChatSendFailure.NotSent);
    }

    private sealed class Unreachable(HttpRequestException failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromException<HttpResponseMessage>(failure);
    }
}
