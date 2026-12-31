using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Nocturne.API.Authorization;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts.Providers;

/// <summary>
/// Delivers alert payloads to chat-platform users by forwarding a dispatch request
/// to the Nocturne bot service over HTTP.
/// </summary>
/// <remarks>
/// <para>
/// The bot endpoint is derived from <c>WEB_URL</c>, which names the web app's
/// deployment-internal address (the AppHost wires it from the web resource's
/// endpoint; the Compose bundles set <c>http://nocturne-web:&lt;port&gt;</c>).
/// The deployment's public origin (derived from <c>BASE_DOMAIN</c>)
/// is deliberately not used as a fallback. It is a hairpin: an intra-cluster call
/// between two containers on the same network would leave the deployment, traverse
/// the CDN and the edge proxy, and come back in — carrying the instance-key service
/// credential across the public internet on every alert. It also makes delivery
/// depend on the edge forwarding those headers unchanged, which is not a property
/// the edge guarantees; header sanitisation there would silently 401 every dispatch.
/// </para>
/// <para>
/// The dispatch route is reachable from the internet through the gateway, so the
/// request carries the instance-key service credential
/// (<see cref="ServiceNames.Headers.InstanceKey"/> +
/// <see cref="ServiceNames.Headers.InstanceService"/>) and names the target tenant
/// in the body.
/// </para>
/// <para>
/// A missing address, instance key, or tenant slug throws rather than returning.
/// <see cref="AlertDeliveryService"/> creates the <c>alert_deliveries</c> row before
/// calling this provider and marks neither delivered nor failed for chat-bot
/// channels, so a silent return leaves that row <c>pending</c> forever with no error
/// text and no retry accounting. Throwing lands the reason in the row's error field
/// via the caller's <c>MarkFailedAsync</c>, matching how an HTTP failure is recorded.
/// </para>
/// <para>
/// The route answers 202 once it has accepted the dispatch and sends in the background, so a
/// success here means the web app took the dispatch, not that the platform has the message.
/// The bot records the delivery <c>delivered</c> or <c>failed</c> itself through the API, and
/// <see cref="AlertSweepJob"/> fails one it never reported on after <see cref="ReportBound"/>.
/// </para>
/// </remarks>
internal sealed class ChatBotProvider(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ITenantAccessor tenantAccessor,
    ILogger<ChatBotProvider> logger)
{
    public const string HttpClientName = "ChatBot";

    /// <summary>
    /// Matches the camelCase body the SvelteKit dispatch route parses. <c>PostAsJsonAsync</c>
    /// applies these defaults implicitly; they are explicit here because the request is
    /// built by hand to carry the service-auth headers.
    /// </summary>
    private static readonly JsonSerializerOptions DispatchJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// How long a chat delivery may stay <c>pending</c> before <see cref="AlertSweepJob"/> fails it:
    /// the bot records its own outcome, and a web app that stopped mid-send never does. A report
    /// that comes later still replaces the failure (<see cref="AlertDeliveryService.MarkDeliveredAsync"/>).
    /// </summary>
    public static readonly TimeSpan ReportBound = TimeSpan.FromMinutes(5);

    public const string NoReport =
        "The chat bot did not report back within 5 minutes; the alert may not have been posted.";

    /// <summary>
    /// The most of a refusal's reason a delivery records. The route writes it, but the delivery row's
    /// error column has no length, so the row never holds more than this of what the route sent.
    /// </summary>
    private const int RefusalReasonLimit = 200;

    /// <summary>
    /// The set of <see cref="ChannelType"/> values that this provider can deliver to.
    /// </summary>
    public static readonly HashSet<ChannelType> SupportedChannelTypes =
    [
        ChannelType.DiscordDm,
        ChannelType.DiscordChannel,
        ChannelType.SlackDm,
        ChannelType.SlackChannel,
        ChannelType.TelegramDm,
        ChannelType.TelegramGroup,
        ChannelType.WhatsAppDm,
        ChannelType.ResendEmail,
    ];

    /// <summary>
    /// Sends an alert payload to the specified chat destination.
    /// </summary>
    /// <param name="deliveryId">The unique delivery identifier for idempotency tracking.</param>
    /// <param name="channelType">The target channel type (e.g. Discord DM, Telegram group).</param>
    /// <param name="destination">Platform-specific destination identifier (user/channel ID).</param>
    /// <param name="payload">The <see cref="AlertPayload"/> to deliver.</param>
    /// <param name="recipient">What the recipient may change (<see cref="AlertChannelStates.RecipientOf"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <c>WEB_URL</c>, the instance key, or the tenant slug is unavailable. See the
    /// remarks on this type for why these are thrown rather than logged and skipped.
    /// </exception>
    /// <exception cref="TimeoutException">
    /// Thrown when the web app does not accept the dispatch within <see cref="AlertDeliveryClient.Timeout"/>. The
    /// caller's own cancellation is not a timeout and propagates as cancellation.
    /// </exception>
    public Task SendAsync(Guid deliveryId, ChannelType channelType, string destination, AlertPayload payload, ChatAlertRecipient recipient, CancellationToken ct) =>
        PostAsync("dispatch", deliveryId, channelType, tenantSlug => new ChatAlertDispatch
        {
            DeliveryId = deliveryId,
            ChannelType = channelType,
            Destination = destination,
            Payload = payload,
            Recipient = recipient,
            TenantSlug = tenantSlug,
        }, ct);

    /// <summary>
    /// Sends a relay notice, with the site's <paramref name="display"/> for its time. It goes to a route of
    /// its own, which a web app from before it answers 404 and so never shows as an alert. The bot reports
    /// <paramref name="deliveryId"/> as it reports an alert's.
    /// </summary>
    /// <inheritdoc cref="SendAsync"/>
    public Task SendNoticeAsync(
        Guid deliveryId, ChannelType channelType, string destination, RelayNoticeMessage notice, ChatDisplay display, CancellationToken ct) =>
        PostAsync("notice", deliveryId, channelType, tenantSlug => new ChatRelayNoticeDispatch
        {
            DeliveryId = deliveryId,
            ChannelType = channelType,
            Destination = destination,
            Kind = notice.Kind,
            Site = notice.Site,
            Since = notice.Since,
            TimeZone = display.TimeZone,
            TimeFormat = display.TimeFormat,
            TenantSlug = tenantSlug,
        }, ct);

    private async Task PostAsync<TBody>(
        string route, Guid deliveryId, ChannelType channelType, Func<string, TBody> body, CancellationToken ct)
    {
        // Internal address only — see the remarks on this type for why the public
        // base URL is not an acceptable substitute.
        var webUrl = configuration["WEB_URL"];
        if (string.IsNullOrEmpty(webUrl))
        {
            throw new InvalidOperationException(
                "WEB_URL is not configured with the web app's internal address, cannot dispatch to chat bot");
        }

        var instanceKeyDigest = InstanceKeyDigest.Resolve(configuration);
        if (string.IsNullOrEmpty(instanceKeyDigest))
        {
            throw new InvalidOperationException(
                "No instance key configured, cannot authenticate the chat bot dispatch");
        }

        // The dispatch route resolves the tenant from this slug instead of a forwarded
        // host header, so a missing slug means the request cannot be scoped.
        var tenantSlug = tenantAccessor.Context?.Slug;
        if (string.IsNullOrEmpty(tenantSlug))
        {
            throw new InvalidOperationException(
                "No tenant resolved, cannot dispatch chat bot alert");
        }

        try
        {
            var client = httpClientFactory.CreateClient(HttpClientName);
            var dispatchUrl = $"{webUrl.TrimEnd('/')}/api/v4/bot/{route}";

            using var request = new HttpRequestMessage(HttpMethod.Post, dispatchUrl)
            {
                Content = JsonContent.Create(body(tenantSlug), options: DispatchJsonOptions),
            };

            request.Headers.Add(ServiceNames.Headers.InstanceKey, instanceKeyDigest);
            request.Headers.Add(ServiceNames.Headers.InstanceService, ServiceNames.NocturneApi);

            using var response = await client.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException(
                    await RefusalAsync(response, ct), inner: null, response.StatusCode);
            }

            logger.LogDebug(
                "Chat bot {Route} accepted for delivery {DeliveryId} via {ChannelType}",
                route, deliveryId, channelType);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null)
        {
            throw new HttpRequestException(
                ex.HttpRequestError, $"The chat bot could not be reached: {AlertDeliveryClient.FaultOf(ex)}");
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The chat bot did not answer within {AlertDeliveryClient.Timeout.TotalSeconds} seconds",
                ex);
        }
    }

    /// <summary>
    /// What a failure of <see cref="SendAsync"/> says about the message. The route sends only after its 202,
    /// so an answer of its own means that nothing was sent; one from in front of it, or none, can follow a
    /// dispatch it took. A request the route could not read, or a server that is not configured, stays so.
    /// </summary>
    internal static ChatSendFailure FailureOf(Exception failure) => failure switch
    {
        InvalidOperationException => ChatSendFailure.Refused,
        HttpRequestException { StatusCode: HttpStatusCode.BadRequest } => ChatSendFailure.Refused,
        HttpRequestException { StatusCode: HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout } => ChatSendFailure.Unknown,
        HttpRequestException { StatusCode: not null } => ChatSendFailure.NotSent,
        HttpRequestException
        {
            HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                or HttpRequestError.SecureConnectionError
        } => ChatSendFailure.NotSent,
        _ => ChatSendFailure.Unknown,
    };

    /// <summary>
    /// The status, with the reason the route gave in its <c>{ "error": "..." }</c> body when it gave one.
    /// </summary>
    private static async Task<string> RefusalAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        return ReasonIn(await response.Content.ReadAsStringAsync(ct)) is { } reason
            ? $"{status}: {ColumnText.Fit(reason, RefusalReasonLimit)}"
            : $"{status} ({response.ReasonPhrase})";
    }

    private static string? ReasonIn(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement is { ValueKind: JsonValueKind.Object } root
                   && root.TryGetProperty("error", out var error)
                   && error.ValueKind == JsonValueKind.String
                   && error.GetString() is { Length: > 0 } reason
                ? reason
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
