using System.Text;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.API.Helpers;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.API.Services.Alerts.Webhooks;

/// <summary>
/// Sends JSON webhook payloads via HTTP POST to one or more URLs, optionally signing
/// each request with an HMAC-SHA256 signature via <see cref="WebhookSignature"/>.
/// </summary>
/// <remarks>
/// Blank or null URLs are silently skipped. Every URL is sent at once. A URL fails on a non-2xx
/// answer, a transport failure, or when its attempt (the destination check and the POST together)
/// outlasts <see cref="AlertDeliveryClient.Timeout"/>; failed URLs are collected and returned so that
/// partial success is possible. The caller's own cancellation is not a failure and propagates.
/// The destination policy is applied before the POST and at connection time by the named client.
/// </remarks>
public class WebhookRequestSender(
    IHttpClientFactory httpClientFactory,
    ILogger<WebhookRequestSender> logger,
    TimeProvider timeProvider,
    IOptions<WebhookDeliveryOptions> deliveryOptions,
    OutboundDestination.AddressResolver? resolver = null)
{
    private readonly OutboundAddressPolicy _addressPolicy = deliveryOptions.Value.AddressPolicy;

    /// <summary>
    /// Name of the HTTP client used for webhook delivery. Configured not to follow
    /// redirects, so <see cref="OutboundDestination"/>'s verdict on the URL cannot be
    /// walked past by the target answering 3xx.
    /// </summary>
    public const string HttpClientName = "Webhook";

    /// <summary>
    /// The most URLs a caller-built list may name, since each is sent at once: about what a rule
    /// channel's destination (512 characters) can hold, so no request opens more than a stored
    /// channel can.
    /// </summary>
    public const int MaxUrls = 25;

    /// <summary>
    /// Posts <paramref name="payload"/> to every URL in <paramref name="urls"/> at once.
    /// </summary>
    /// <param name="urls">The destination webhook URLs to POST to.</param>
    /// <param name="payload">The JSON payload to include in the request body.</param>
    /// <param name="secret">
    /// Optional HMAC signing secret. When non-null the request includes
    /// <c>X-Nocturne-Timestamp</c>, <c>X-Nocturne-Signature</c>, and
    /// <c>X-Nocturne-Signature-Version</c> headers computed by <see cref="WebhookSignature"/>.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// The URLs that failed to receive the payload (non-2xx answer, transport failure or timeout),
    /// in the order of <paramref name="urls"/>. An empty list indicates full success.
    /// </returns>
    public async Task<IReadOnlyList<string>> SendAsync(
        IEnumerable<string> urls,
        string payload,
        string? secret,
        CancellationToken cancellationToken = default
    )
    {
        var httpClient = httpClientFactory.CreateClient(HttpClientName);
        var urlList = urls.Where(url => !string.IsNullOrWhiteSpace(url)).ToList();

        var delivered = await Task.WhenAll(
            urlList.Select((url, i) =>
                SendOneAsync(httpClient, url, new Shown(LoggedOrigin(url), i + 1, urlList.Count), payload, secret, cancellationToken)));

        return [.. urlList.Where((_, i) => !delivered[i])];
    }

    private async Task<bool> SendOneAsync(
        HttpClient httpClient, string url, Shown shown, string payload, string? secret, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(AlertDeliveryClient.Timeout, timeProvider);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);

        try
        {
            if (!await OutboundDestination.IsAllowedAsync(url, _addressPolicy, attempt.Token, resolver))
            {
                logger.LogWarning(
                    "Refusing to send webhook to {Origin}, address {Position} of {Count}: destination is not allowed under the {Policy} policy",
                    shown.Origin,
                    shown.Position,
                    shown.Count,
                    _addressPolicy
                );
                return false;
            }

            using var content = new StringContent(
                payload,
                Encoding.UTF8,
                "application/json"
            );

            if (!string.IsNullOrWhiteSpace(secret))
            {
                var timestamp = timeProvider.GetUtcNow().ToUnixTimeSeconds();
                var signature = WebhookSignature.Create(secret, payload, timestamp);
                content.Headers.Add("X-Nocturne-Timestamp", timestamp.ToString());
                content.Headers.Add("X-Nocturne-Signature", signature);
                content.Headers.Add("X-Nocturne-Signature-Version", "v1");
            }

            // The status is the whole answer: the body is not read.
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            using var response = await httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
            if (response.IsSuccessStatusCode) return true;
            logger.LogWarning(
                "Webhook delivery failed for {Origin}, address {Position} of {Count}, status {StatusCode}",
                shown.Origin,
                shown.Position,
                shown.Count,
                response.StatusCode
            );
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                "Webhook to {Origin}, address {Position} of {Count}, timed out after {Timeout} seconds",
                shown.Origin,
                shown.Position,
                shown.Count,
                AlertDeliveryClient.Timeout.TotalSeconds);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException
                                      or NotSupportedException or UriFormatException)
        {
            logger.LogWarning(
                ex,
                "Failed to send webhook to {Origin}, address {Position} of {Count}",
                shown.Origin,
                shown.Position,
                shown.Count);
            return false;
        }
    }

    /// <summary>
    /// What a log line may name of a webhook URL: for many chat and automation services its path or
    /// query is the only credential. The position, counted from 1 over the URLs that are not blank,
    /// tells apart two on one host.
    /// </summary>
    private readonly record struct Shown(string Origin, int Position, int Count);

    private static string LoggedOrigin(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? LogText.Sanitize(ConnectorAddress.OriginOf(uri))
            : "(not an http or https URL)";
}
