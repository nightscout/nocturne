using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nocturne.Tv.Core.Alerts;

namespace Nocturne.Tv.Core.Sites;

/// <summary>Reads the alerts of one site and reports back to it.</summary>
/// <param name="http">Sends the requests.</param>
/// <param name="link">The link to the site.</param>
/// <param name="store">Keeps the refresh token the site gives with each access token.</param>
/// <param name="clock">The time now.</param>
public sealed class SiteClient(HttpClient http, SiteLink link, ISiteLinkStore store, Func<DateTimeOffset> clock)
{
    /// <summary>How long before it expires an access token is replaced.</summary>
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan RegisterEvery = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _renewing = new(1, 1);
    private SiteLink _link = link;
    private (string Token, DateTimeOffset ExpiresAt)? _access;
    private (Guid Id, DateTimeOffset RegisterAgainAt)? _device;

    public SiteLink Link => _link;

    /// <summary>
    /// A token that works now. The site replaces the refresh token with each access token and takes the
    /// old one as stolen, so only one renewal runs at a time, and the new one is stored before it is used.
    /// </summary>
    /// <exception cref="SiteLinkEndedException">The site no longer accepts this TV.</exception>
    public async Task<string> AccessTokenAsync(CancellationToken ct)
    {
        await _renewing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_access is { } access && clock() < access.ExpiresAt - RenewBefore)
                return access.Token;

            using var request = SitePairing.Form(
                ("grant_type", "refresh_token"), ("client_id", _link.ClientId), ("refresh_token", _link.RefreshToken));
            // Not cancelled by the caller: a renewal the site carried out and this TV did not read ends the link.
            using var answer = await http.PostAsync(new Uri(_link.Address, "/api/oauth/token"), request, CancellationToken.None)
                .ConfigureAwait(false);
            if (answer.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                && await SitePairing.RefusalOf(answer).ConfigureAwait(false) is "invalid_grant" or "invalid_client")
                throw new SiteLinkEndedException();
            answer.EnsureSuccessStatusCode();

            var token = await SiteJson.ReadAsync<TokenIssued>(answer).ConfigureAwait(false);
            if (token.RefreshToken is { } refresh && refresh != _link.RefreshToken)
            {
                _link = _link with { RefreshToken = refresh };
                store.Save(_link);
            }

            _access = (token.AccessToken, clock().AddSeconds(token.ExpiresIn));
            return token.AccessToken;
        }
        finally
        {
            _renewing.Release();
        }
    }

    /// <summary>The alerts that are active now and that nobody answered.</summary>
    public async Task<IReadOnlyList<TvAlert>> ActiveAsync(CancellationToken ct)
    {
        var device = await DeviceAsync(ct).ConfigureAwait(false);
        using var answer = await SendAsync(HttpMethod.Get, $"/api/v4/client-devices/{device}/active-intents", null, ct)
            .ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        var intents = await SiteJson.ReadAsync<List<DeviceIntent>>(answer).ConfigureAwait(false);
        return [.. intents.Where(i => i.Intent == "opened").Select(ToAlert)];
    }

    public Task ReportShownAsync(Guid alert, bool soundPlayed, CancellationToken ct) =>
        ReportAsync(alert, "shown", new { soundPlayed }, ct);

    public Task ReportSeenAsync(Guid alert, CancellationToken ct) => ReportAsync(alert, "seen", null, ct);

    /// <summary>Acknowledges the alert for everyone. Throws when the site did not.</summary>
    public async Task AcknowledgeAsync(Guid alert, CancellationToken ct)
    {
        using var answer = await SendAsync(HttpMethod.Post, $"/api/v4/alerts/excursions/{alert}/acknowledge", new { }, ct)
            .ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        var outcome = (await SiteJson.ReadAsync<AcknowledgementAnswer>(answer).ConfigureAwait(false)).Outcome;
        if (outcome is not ("acknowledged" or "closed"))
            throw new HttpRequestException($"The site answered the acknowledgement with '{outcome}'.");
    }

    private async Task ReportAsync(Guid alert, string what, object? body, CancellationToken ct)
    {
        var device = await DeviceAsync(ct).ConfigureAwait(false);
        using var answer = await SendAsync(HttpMethod.Post, $"/api/v4/client-devices/{device}/alerts/{alert}/{what}", body, ct)
            .ConfigureAwait(false);
        // The alert ended in the meantime, so there is nothing left to report.
        if (answer.StatusCode != HttpStatusCode.NotFound)
            answer.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// This TV as the site knows it, registered again now and then. The site answers for a device it does
    /// not know as for one with no alerts, so without this a TV that was removed there would stay quiet as
    /// if all were well.
    /// </summary>
    private async Task<Guid> DeviceAsync(CancellationToken ct)
    {
        if (_device is { } known && clock() < known.RegisterAgainAt)
            return known.Id;

        using var answer = await SendAsync(
            HttpMethod.Post, "/api/v4/client-devices",
            new { installId = _link.InstallId, kind = "tv", capabilities = new[] { "notify" } }, ct).ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        var id = (await SiteJson.ReadAsync<DeviceRegistered>(answer).ConfigureAwait(false)).Id;
        _device = (id, clock() + RegisterEvery);
        return id;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        for (var again = false; ; again = true)
        {
            using var request = new HttpRequestMessage(method, new Uri(_link.Address, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(ct).ConfigureAwait(false));
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, SiteJson.Options), Encoding.UTF8, "application/json");
            var answer = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (answer.StatusCode != HttpStatusCode.Unauthorized || again)
                return answer;
            answer.Dispose();
            _access = null;
        }
    }

    private TvAlert ToAlert(DeviceIntent intent) => new(
        new AlertKey(_link.Person, intent.ExcursionId),
        intent.RuleName ?? "",
        intent.Severity switch
        {
            "info" => AlertSeverity.Info,
            "warning" => AlertSeverity.Warning,
            // One this TV does not know is shown as the most serious.
            _ => AlertSeverity.Critical,
        },
        intent.StartedAt,
        intent.RequestedByRule,
        intent.AcknowledgesForEveryone == true);
}
