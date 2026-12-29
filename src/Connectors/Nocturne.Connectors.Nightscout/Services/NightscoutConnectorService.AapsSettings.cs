using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     The document AAPS 4.0 keeps its configuration in, with the fields the history is read from. AAPS keeps the
    ///     secrets of its paired clients in other settings documents, so the collection is never listed. A read that names
    ///     its fields learns that the document is deleted only when it asks for <c>isValid</c>.
    /// </summary>
    private const string AapsSettingsPath = "/api/v3/settings/aaps?fields=app,signed,srvModified,isValid";

    /// <summary>Whether this source can hold settings documents of an app.</summary>
    protected virtual bool ServesSettings => true;

    /// <summary>
    ///     Adds the configuration AAPS 4.0 wrote to the site to the history. AAPS 3.4 sends it in its device statuses.
    /// </summary>
    /// <remarks>
    ///     It is no part of what the connector imports, so a site that does not serve it changes nothing about the sync. A
    ///     site that refused the token is asked again after <see cref="LookUpAgainAfter"/>, or at once with another token,
    ///     and one that was too slow after <see cref="FullReconcileEvery"/>. Any other failure is over by the next sync.
    /// </remarks>
    private async Task RecordAapsSettingsAsync(TConfig config, CancellationToken cancellationToken)
    {
        if (!ServesSettings || _address is not { } address || Publisher is not { IsAvailable: true } publisher
            || NightscoutAccessToken.Of(address, config.ApiSecret) is not { } accessToken)
            return;

        var now = Clock.GetUtcNow().UtcDateTime;
        var notServed = $"aaps settings not served to {HashUtils.Sha256Hex(accessToken)}";
        if (LookedUpRecently(notServed, now))
            return;

        try
        {
            var document = await FindWithinAsync(
                new FindAllowance(), limited => FetchAapsSettingsAsync(address, accessToken, limited), cancellationToken);
            if (document is null)
                return;

            var read = $"aaps settings {document.SrvModified}";
            if (document.SrvModified is not null && LookedUpRecently(read, now))
                return;

            await publisher.Device.RecordAidConfigurationAsync(document, cancellationToken);
            _lookups.Remember(LookupSource, read, now + LookUpAgainAfter);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            TimeSpan? wait = ex switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => LookUpAgainAfter,
                TimeoutException or OperationCanceledException => FullReconcileEvery,
                _ => null,
            };
            if (wait is { } time)
                _lookups.Remember(LookupSource, notServed, now + time);
            _logger.LogInformation(
                "[{ConnectorSource}] The AAPS settings of the site could not be read; the sync goes on without them: {Reason}",
                ConnectorSource, ex.Message);
        }
    }

    /// <summary>The document, or null when the site holds none.</summary>
    private async Task<Settings?> FetchAapsSettingsAsync(
        NightscoutAddress address, string accessToken, CancellationToken cancellationToken)
    {
        // The status names the signed token for a token in its query. The route made for it takes the token in its path,
        // where logs and traces keep it.
        var statusPath = "/api/v1/status.json" + (address.Token is null ? $"?token={Uri.EscapeDataString(accessToken)}" : "");
        var status = await ReadJsonAsync(address.For(statusPath), GetAuthHeaders(), cancellationToken);
        if (Text(Member(Member(status, "authorized"), "token")) is not { } signedToken)
            throw new HttpRequestException("The site does not know the access token.", null, HttpStatusCode.Unauthorized);

        JsonElement? answer;
        try
        {
            answer = await ReadJsonAsync(
                address.For(AapsSettingsPath), new() { ["Authorization"] = $"Bearer {signedToken}" }, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }

        var document = Member(answer, "result");
        return Member(document, "signed") is { } signed && Member(document, "isValid") is not { ValueKind: JsonValueKind.False }
            ? new Settings
            {
                Key = "aaps",
                App = Text(Member(document, "app")),
                SrvModified = Member(document, "srvModified") is { ValueKind: JsonValueKind.Number } at && at.TryGetInt64(out var mills)
                    ? mills
                    : null,
                AdditionalProperties = new() { ["signed"] = signed },
            }
            : null;

        static JsonElement? Member(JsonElement? parent, string name) =>
            parent is { ValueKind: JsonValueKind.Object } held && held.TryGetProperty(name, out var value) ? value : null;

        static string? Text(JsonElement? value) => value is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    }

    private async Task<JsonElement?> ReadJsonAsync(
        string url, Dictionary<string, string>? headers, CancellationToken cancellationToken)
    {
        using var response = await GetWithHeadersAsync(url, headers, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await DeserializeResponseAsync<JsonElement>(response, cancellationToken);
    }
}
