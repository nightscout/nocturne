using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Nightscout.Services;

public partial class NightscoutConnectorServiceBase<TConfig>
{
    /// <summary>
    ///     The document AAPS 4.0 keeps its configuration in, with the fields the history is read from. AAPS keeps the
    ///     secrets of its paired clients in other settings documents, so the collection is never listed. A read that names
    ///     its fields learns that the document is deleted only when it asks for <c>isValid</c>.
    /// </summary>
    private const string AapsSettingsPath = "/api/v3/settings/aaps?fields=app,signed,srvModified,isValid";

    /// <summary>
    ///     Adds the configuration AAPS 4.0 wrote to the site to the history, and keeps why the site gives none
    ///     (<see cref="ConnectorAapsSettings"/>). AAPS 3.4 sends it in its device statuses.
    /// </summary>
    /// <remarks>
    ///     It is no part of what the connector imports, so a site that does not serve it changes nothing about the sync. A
    ///     site that refused the token is asked again after <see cref="LookUpAgainAfter"/>, or at once with another token,
    ///     and one that was too slow after <see cref="FullReconcileEvery"/>. Any other failure is over by the next sync.
    /// </remarks>
    /// <param name="uploaded">Whether this sync read a device status of AAPS 4.0 or later.</param>
    private async Task RecordAapsSettingsAsync(TConfig config, bool uploaded, CancellationToken cancellationToken)
    {
        if (_address is not { } address || Publisher is not { IsAvailable: true } publisher)
            return;

        if (NightscoutAccessToken.Of(address, config.ApiSecret) is not { } accessToken)
        {
            await RememberAapsSettingsAsync(uploaded, AapsSettingsNotPermitted.NoToken, cancellationToken);
            return;
        }

        var now = Clock.GetUtcNow().UtcDateTime;
        var token = HashUtils.Sha256Hex(accessToken);
        var notServed = $"aaps settings not served to {token}";
        AapsSettingsNotPermitted? notPermitted = null;
        foreach (var refusal in Enum.GetValues<AapsSettingsNotPermitted>())
        {
            if (LookedUpRecently(Refused(refusal), now))
                notPermitted = refusal;
        }

        if (!LookedUpRecently(notServed, now))
        {
            try
            {
                var document = await FindWithinAsync(
                    new FindAllowance(), limited => FetchAapsSettingsAsync(address, accessToken, limited), cancellationToken);
                RememberRefusal(null);
                uploaded |= document is not null;
                await RecordAapsSettingsAsync(document, publisher, now, cancellationToken);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
            {
                if (ex is AapsSettingsRefusedException refused)
                    RememberRefusal(refused.Refusal);
                TimeSpan? wait = ex switch
                {
                    AapsSettingsRefusedException
                        or HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => LookUpAgainAfter,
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

        await RememberAapsSettingsAsync(uploaded, notPermitted, cancellationToken);

        string Refused(AapsSettingsNotPermitted refusal) => $"aaps settings {refusal} for {token}";

        // For longer than until the site is asked again, so that one that gives no answer then takes nothing back.
        void RememberRefusal(AapsSettingsNotPermitted? answer)
        {
            notPermitted = answer;
            foreach (var refusal in Enum.GetValues<AapsSettingsNotPermitted>())
                _lookups.Remember(LookupSource, Refused(refusal), refusal == answer ? now + 2 * LookUpAgainAfter : DateTime.MinValue);
        }
    }

    private async Task RecordAapsSettingsAsync(
        Settings? document, IConnectorPublisher publisher, DateTime now, CancellationToken cancellationToken)
    {
        if (document is null)
            return;

        var read = $"aaps settings {document.SrvModified}";
        if (document.SrvModified is not null && LookedUpRecently(read, now))
            return;

        if (await publisher.Device.RecordAidConfigurationAsync(document, ConnectorSource, cancellationToken))
            _lookups.Remember(LookupSource, read, now + LookUpAgainAfter);
    }

    /// <summary>
    ///     Keeps what the site refused where the connection list finds it. That AAPS 4.0 uploads to the site is kept too:
    ///     a later sync that reads no status of it says nothing about that.
    /// </summary>
    private Task RememberAapsSettingsAsync(
        bool uploaded, AapsSettingsNotPermitted? notPermitted, CancellationToken cancellationToken) =>
        WriteStateBestEffortAsync(
            "record whether the site gives the AAPS settings",
            async () =>
            {
                var stored = await VendorStateAsync<ConnectorAapsSettings>(ConnectorAapsSettings.VendorStateKey, cancellationToken);
                var site = HashUtils.Sha256Hex(_address?.Base ?? string.Empty);
                var known = uploaded || stored?.Site == site ? new ConnectorAapsSettings(site, notPermitted) : null;
                if (known != stored)
                    await SetVendorStateAsync(ConnectorAapsSettings.VendorStateKey, known, cancellationToken);
            },
            cancellationToken);

    /// <summary>
    ///     Whether AAPS 4.0 or later uploaded the status. AAPS puts its version, such as <c>4.0.1</c>, into what it says
    ///     about the pump.
    /// </summary>
    private static bool IsOfAaps4(DeviceStatus status) =>
        status.ExtensionData is { } sent
        && sent.TryGetValue(UploadedAppFields.AppKey, out var app) && app.ValueKind == JsonValueKind.String
        && UploadedAppFields.IsAaps(app.GetString(), enteredBy: null)
        && status.Pump?.Extended is { } extended && extended.TryGetValue("Version", out var version)
        && int.TryParse(version?.ToString()?.Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
        && major >= 4;

    /// <summary>The site does not give the settings to the access token.</summary>
    private sealed class AapsSettingsRefusedException(AapsSettingsNotPermitted refusal)
        : Exception($"The site refused the access token: {refusal}.")
    {
        public AapsSettingsNotPermitted Refusal => refusal;
    }

    /// <summary>The document, or null when the site holds none.</summary>
    private async Task<Settings?> FetchAapsSettingsAsync(
        NightscoutAddress address, string accessToken, CancellationToken cancellationToken)
    {
        // The status names the signed token for a token in its query. The route made for it takes the token in its path,
        // where logs and traces keep it.
        var statusPath = "/api/v1/status.json" + (address.Token is null ? $"?token={Uri.EscapeDataString(accessToken)}" : "");
        // The sync has read records with this credential, so the site that keeps its status from it knows it.
        var status = await ReadJsonAsync(
            address.For(statusPath), GetAuthHeaders(), AapsSettingsNotPermitted.TokenLacksRight, cancellationToken);
        if (Text(Member(Member(status, "authorized"), "token")) is not { } signedToken)
            throw new AapsSettingsRefusedException(AapsSettingsNotPermitted.TokenRefused);

        JsonElement? answer;
        try
        {
            answer = await ReadJsonAsync(
                address.For(AapsSettingsPath), new() { ["Authorization"] = $"Bearer {signedToken}" },
                AapsSettingsNotPermitted.TokenRefused, cancellationToken);
        }
        catch (HttpRequestException ex) when (!ConnectorFaults.IsFinalRefusal(ex) && ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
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
        string url, Dictionary<string, string>? headers, AapsSettingsNotPermitted unauthorized,
        CancellationToken cancellationToken)
    {
        using var response = await GetWithHeadersAsync(url, headers, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            && IsAnswerOfNightscout(await response.Content.ReadAsStringAsync(cancellationToken), response.StatusCode))
            throw new AapsSettingsRefusedException(
                response.StatusCode == HttpStatusCode.Forbidden ? AapsSettingsNotPermitted.TokenLacksRight : unauthorized);

        response.EnsureSuccessStatusCode();
        return await DeserializeResponseAsync<JsonElement>(response, cancellationToken);
    }

    /// <summary>
    ///     Whether Nightscout refused, which repeats the status in a JSON body, and not a proxy or firewall in front of
    ///     it, whose refusal says nothing about the token.
    /// </summary>
    private static bool IsAnswerOfNightscout(string body, HttpStatusCode status)
    {
        try
        {
            using var answer = JsonDocument.Parse(body);
            return answer.RootElement is { ValueKind: JsonValueKind.Object } root
                && root.TryGetProperty("status", out var named)
                && named.ValueKind == JsonValueKind.Number && named.TryGetInt32(out var code) && code == (int)status;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
