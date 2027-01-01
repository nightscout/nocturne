using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nocturne.Core.Models;

namespace Nocturne.Tv.Core.Sites;

/// <summary>What the TV shows while someone connects it from their phone or computer.</summary>
/// <param name="Code">The code to type.</param>
/// <param name="Address">Where to type it.</param>
/// <param name="AddressWithCode">The same place with the code filled in.</param>
/// <param name="ExpiresAt">When the code stops working.</param>
public sealed record PairingCode(string Code, string Address, string AddressWithCode, DateTimeOffset ExpiresAt)
{
    /// <summary>
    /// What to put in a QR code, or null when it is no web address, or one so long that a phone could not read it
    /// from the screen.
    /// </summary>
    public string? ToScan =>
        Uri.TryCreate(AddressWithCode, UriKind.Absolute, out var address) && address.AbsoluteUri.Length <= 250
        && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)
            ? address.AbsoluteUri
            : null;
}

/// <summary>How a pairing ended.</summary>
public enum PairingOutcome
{
    Connected,
    Refused,
    Expired,

    /// <summary>The person who approved it may not see alerts themselves, so neither may the TV.</summary>
    NotAllowed,

    /// <summary>The site is of a version that sends no alerts to a TV.</summary>
    NotSupported,
}

/// <summary>The site takes no more requests from here for a while.</summary>
public sealed class TooManyRequestsException() : HttpRequestException("The site was asked too often.");

/// <summary>
/// Connects this TV to a site with a code that a member approves in their own browser (OAuth device flow), so
/// nobody types a password with the remote.
/// </summary>
public sealed class SitePairing
{
    private const string SoftwareId = "com.nocturne.tv";
    private const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";

    /// <summary>The .NET of the TV has no name for it.</summary>
    private const HttpStatusCode TooManyRequests = (HttpStatusCode)429;

    private readonly HttpClient _http;
    private readonly Uri _address;
    private readonly string _clientId;
    private readonly DeviceAuthorization _device;
    private readonly Wait _wait;
    private readonly DateTimeOffset _expiresAt;

    /// <summary>Waits as long as it is told, so a test need not.</summary>
    public delegate Task Wait(TimeSpan time, CancellationToken ct);

    private SitePairing(
        HttpClient http, Uri address, string clientId, DeviceAuthorization device, DateTimeOffset now, Wait wait)
    {
        (_http, _address, _clientId, _device, _wait) = (http, address, clientId, device, wait);
        _expiresAt = now.AddSeconds(device.ExpiresIn);
    }

    public PairingCode Code => new(
        _device.UserCode, _device.VerificationUri, _device.VerificationUriComplete ?? _device.VerificationUri, _expiresAt);

    /// <summary>
    /// What this TV asks for. Acknowledging is asked for only when the person at the TV turned it on, so a
    /// TV without it cannot acknowledge whatever this app does. Reading is asked for as well then: the site leaves
    /// out what the person who approves may not do, and someone who may only see alerts can still connect the TV. The
    /// last three are for the chart.
    /// </summary>
    public static string ScopesFor(bool mayAcknowledge) =>
        $"glucose.read alerts.read {(mayAcknowledge ? "alerts.readwrite " : "")}device.notify treatments.read devices.read therapy.read";

    /// <summary>Asks the site for a code.</summary>
    public static async Task<SitePairing> StartAsync(
        HttpClient http, Uri address, bool mayAcknowledge, DateTimeOffset now, CancellationToken ct, Wait? wait = null)
    {
        var scopes = ScopesFor(mayAcknowledge);
        using var registration = new StringContent(
            JsonSerializer.Serialize(
                new { client_name = "Nocturne for TV", software_id = SoftwareId, redirect_uris = Array.Empty<string>(), scope = scopes }),
            Encoding.UTF8, "application/json");
        using var registered = await http.PostAsync(new Uri(address, "/api/oauth/register"), registration, ct).ConfigureAwait(false);
        EnsureTaken(registered);
        var client = await SiteJson.ReadAsync<ClientRegistered>(registered).ConfigureAwait(false);

        using var request = Form(("client_id", client.ClientId), ("scope", scopes));
        using var authorized = await http.PostAsync(new Uri(address, "/api/oauth/device"), request, ct).ConfigureAwait(false);
        EnsureTaken(authorized);
        var device = await SiteJson.ReadAsync<DeviceAuthorization>(authorized).ConfigureAwait(false);
        return new SitePairing(http, address, SiteJson.Credential(client.ClientId), device, now, wait ?? Task.Delay);
    }

    /// <summary>
    /// Waits until someone approves or refuses the code, or it expires. A link comes only with
    /// <see cref="PairingOutcome.Connected"/>.
    /// </summary>
    /// <param name="clock">The time now.</param>
    /// <param name="ct">
    /// Stops waiting. A request that is under way is still finished, because the site may be answering it with a
    /// link that nobody else could end.
    /// </param>
    public async Task<(PairingOutcome Outcome, SiteLink? Link)> WaitAsync(
        Func<DateTimeOffset> clock, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(_device.Interval, 1));
        while (clock() < _expiresAt)
        {
            await _wait(interval, ct).ConfigureAwait(false);
            HttpResponseMessage answer;
            try
            {
                using var request = Form(("grant_type", DeviceGrant), ("client_id", _clientId), ("device_code", _device.DeviceCode));
                answer = await _http.PostAsync(new Uri(_address, "/api/oauth/token"), request, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsNetworkFailure(ex, CancellationToken.None))
            {
                continue;
            }

            using (answer)
            {
                if (answer.IsSuccessStatusCode)
                {
                    var token = await SiteJson.ReadAsync<TokenIssued>(answer).ConfigureAwait(false);
                    if (token.RefreshToken is not { } refresh)
                        throw new JsonException("The site gave no refresh token.");
                    var link = new SiteLink(
                        // A name of its own for each link: the site refuses a device that belongs to someone else.
                        Guid.NewGuid(), NameFrom(_address), _address, _clientId, SiteJson.Credential(refresh), Guid.NewGuid().ToString(),
                        token.MayAcknowledge() == true)
                    { MayChart = token.MayChart() ?? true };
                    var outcome = !token.MayShow() ? PairingOutcome.NotAllowed
                        : await IsForTvAsync(token.AccessToken).ConfigureAwait(false) ? PairingOutcome.Connected
                        : PairingOutcome.NotSupported;
                    if (outcome == PairingOutcome.Connected)
                        return (outcome, link);
                    await EndAsync(_http, link).ConfigureAwait(false);
                    return (outcome, null);
                }

                switch (answer.StatusCode == TooManyRequests ? "slow_down" : await RefusalOf(answer).ConfigureAwait(false))
                {
                    case "slow_down":
                        interval += TimeSpan.FromSeconds(5);
                        break;
                    case "access_denied":
                        return (PairingOutcome.Refused, null);
                    case "expired_token" or "invalid_grant":
                        return (PairingOutcome.Expired, null);
                }
            }
        }

        return (PairingOutcome.Expired, null);
    }

    /// <summary>
    /// Whether the site can send alerts to a TV. An older one approves a TV all the same, and the TV would say that it
    /// shows alerts while none ever came. A site that gives no answer now counts as one that can.
    /// </summary>
    private async Task<bool> IsForTvAsync(string accessToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_address, "/api/v4/client-devices/capabilities"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var answer = await _http.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
            return answer.IsSuccessStatusCode
                ? (await SiteJson.ReadAsync<DeviceCatalog>(answer).ConfigureAwait(false)).Kinds?.Contains("tv") == true
                : answer.StatusCode != HttpStatusCode.NotFound;
        }
        catch (Exception ex) when (ex is JsonException || IsNetworkFailure(ex, CancellationToken.None))
        {
            return true;
        }
    }

    /// <summary>Asks the site to end a link that the TV does not keep.</summary>
    public static async Task EndAsync(HttpClient http, SiteLink link)
    {
        try
        {
            using var request = Form(("token", link.RefreshToken), ("token_type_hint", "refresh_token"));
            using var answer = await http.PostAsync(new Uri(link.Address, "/api/oauth/revoke"), request).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsNetworkFailure(ex, CancellationToken.None))
        {
            // The TV keeps no credential. The site still lists the TV, where its owner can remove it.
        }
    }

    private static void EnsureTaken(HttpResponseMessage answer)
    {
        if (answer.StatusCode == TooManyRequests)
            throw new TooManyRequestsException();
        answer.EnsureSuccessStatusCode();
    }

    internal static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    /// <summary>The OAuth error of an answer, or null when it has none that can be read.</summary>
    internal static async Task<string?> RefusalOf(HttpResponseMessage answer)
    {
        try
        {
            return (await SiteJson.ReadAsync<OAuthRefusal>(answer).ConfigureAwait(false)).Error;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether the site could not be reached, and not that the caller stopped.</summary>
    internal static bool IsNetworkFailure(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException || CallerCancellation.IsTimeout(ex, ct);

    /// <summary>A name to start with, from the address: the site has the person's own, but only for its members.</summary>
    private static string NameFrom(Uri address)
    {
        var first = address.Host.Split('.')[0];
        return first.Length == 0 || address.HostNameType != UriHostNameType.Dns ? address.Host : char.ToUpperInvariant(first[0]) + first.Substring(1);
    }
}
