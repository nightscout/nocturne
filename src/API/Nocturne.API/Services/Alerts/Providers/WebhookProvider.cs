using System.Text.Json;
using Nocturne.API.Services.Alerts.Webhooks;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Alerts.Providers;

/// <summary>
/// Delivers alert payloads via HTTP POST to configured webhook URLs
/// using the existing WebhookRequestSender infrastructure.
/// </summary>
internal sealed class WebhookProvider(
    WebhookRequestSender webhookSender,
    ISecretEncryptionService encryption,
    ILogger<WebhookProvider> logger,
    SubjectGlucoseUnits? glucoseUnits = null,
    TimeProvider? timeProvider = null)
{
    /// <summary>How long the units of <see cref="AlertPayload.GlucoseText"/> may take to read before the alert goes out in mg/dL.</summary>
    internal static readonly TimeSpan UnitsLimit = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Delivers an alert payload to one or more webhook URLs encoded in <paramref name="destination"/>.
    /// </summary>
    /// <param name="destination">
    /// Comma-separated list of webhook URL(s) to POST the payload to.
    /// </param>
    /// <param name="encryptedSecret">
    /// The channel's signing secret as ciphertext, or null to send unsigned. Plaintext exists
    /// only for the duration of the send.
    /// </param>
    /// <param name="payload">
    /// The <see cref="AlertPayload"/> serialised as JSON for the request body, to which this adds
    /// <see cref="AlertPayload.GlucoseText"/>.
    /// </param>
    /// <param name="readerId">
    /// The member whose glucose units that text is in: who added the channel, or null for the units of the site.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the configured secret cannot be decrypted, or when one or more URLs fail to
    /// receive the payload.
    /// </exception>
    public async Task SendAsync(string destination, string? encryptedSecret, AlertPayload payload, Guid? readerId, CancellationToken ct)
    {
        var payloadJson = JsonSerializer.Serialize(payload with { GlucoseText = await GlucoseTextAsync(payload, readerId, ct) });
        await SendAsync(destination, encryptedSecret, payloadJson, $"instance {payload.InstanceId}", ct);
    }

    /// <summary>Posts a relay notice as an alert is posted, signed with the channel's secret when it has one.</summary>
    public Task SendAsync(string destination, string? encryptedSecret, RelayNoticeMessage notice, CancellationToken ct) =>
        SendAsync(destination, encryptedSecret, JsonSerializer.Serialize(notice), $"relay notice {notice.Id}", ct);

    private async Task SendAsync(string destination, string? encryptedSecret, string payloadJson, string what, CancellationToken ct)
    {
        var urls = UrlsOf(destination);

        var failures = await webhookSender.SendAsync(urls, payloadJson, Decrypt(encryptedSecret), what, ct);

        if (failures.Count > 0)
        {
            logger.LogWarning("Webhook delivery failed for {FailCount}/{Total} URLs for {What}",
                failures.Count, urls.Length, what);
            throw new InvalidOperationException($"Webhook delivery failed for {failures.Count} of {urls.Length} URLs");
        }

        logger.LogDebug("Webhook sent to {UrlCount} URLs for {What}",
            urls.Length, what);
    }

    private async Task<string?> GlucoseTextAsync(AlertPayload payload, Guid? readerId, CancellationToken ct)
    {
        if (payload.GlucoseValue is not { } mgdl)
            return null;
        if (payload.OutsideSensorRange is { } side)
            return side.ToShownText();

        using var limit = timeProvider is null ? new CancellationTokenSource(UnitsLimit) : new CancellationTokenSource(UnitsLimit, timeProvider);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        var mmol = false;
        try
        {
            mmol = glucoseUnits is not null && await glucoseUnits.UsesMmolAsync(readerId, read.Token);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex,
                "The glucose units for a webhook could not be read; instance {InstanceId} is sent in mg/dL", payload.InstanceId);
        }
        return GlucoseUnits.ToText(mgdl, mmol ? GlucoseUnit.Mmol : GlucoseUnit.MgDl);
    }

    /// <summary>The URLs a destination names, separated by commas.</summary>
    public static string[] UrlsOf(string destination) =>
        destination.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // A channel that carries a secret has a receiver that verifies signatures, so an
    // undecryptable secret fails the delivery rather than falling back to an unsigned POST the
    // receiver would reject without either side recording why.
    private string? Decrypt(string? encryptedSecret)
    {
        if (string.IsNullOrWhiteSpace(encryptedSecret))
        {
            return null;
        }

        if (!encryption.IsConfigured)
        {
            throw new SecretEncryptionNotConfiguredException();
        }

        return encryption.TryDecrypt(encryptedSecret, out var secret)
            ? secret
            : throw new InvalidOperationException("Webhook signing secret could not be decrypted");
    }
}
