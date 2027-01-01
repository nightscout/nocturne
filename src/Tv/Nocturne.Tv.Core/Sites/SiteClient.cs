using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Drawing;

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
    private bool _forgotten;
    private int _refusals;
    private bool _mayChart = link.MayChart;
    private (TreatmentChart Chart, DateTimeOffset At)? _chart;

    /// <summary>How long the last chart stays when the site gives no new one. Its right side is then empty by as much.</summary>
    private static readonly TimeSpan KeepChart = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How many reads in a row the site refuses with a new token before the link counts as ended. It is about a
    /// minute of them.
    /// </summary>
    public const int RefusalsThatEndIt = 5;

    public SiteLink Link => _link;

    /// <summary>
    /// A token that works now. The site replaces the refresh token with each access token and takes the
    /// old one as stolen once the new one was used, so only one renewal runs at a time, and the new one is
    /// stored before it is used. One that is cut off does no harm: the old token still works.
    /// </summary>
    /// <param name="ct">Stops the renewal.</param>
    /// <param name="refused">A token the site refused before its time, which is not given out again.</param>
    /// <exception cref="SiteLinkEndedException">The site no longer accepts this TV.</exception>
    public Task<string> AccessTokenAsync(CancellationToken ct, string? refused = null) =>
        AccessTokenAsync(refused, afterForgotten: false, ct);

    private async Task<string> AccessTokenAsync(string? refused, bool afterForgotten, CancellationToken ct)
    {
        await _renewing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_forgotten && !afterForgotten)
                throw new SiteLinkEndedException();
            if (_access is { } access && access.Token != refused && clock() < access.ExpiresAt - RenewBefore)
                return access.Token;

            using var request = SitePairing.Form(
                ("grant_type", "refresh_token"), ("client_id", _link.ClientId), ("refresh_token", _link.RefreshToken));
            using var answer = await http.PostAsync(new Uri(_link.Address, "/api/oauth/token"), request, ct).ConfigureAwait(false);
            if (answer.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized
                && await SitePairing.RefusalOf(answer).ConfigureAwait(false) is "invalid_grant" or "invalid_client")
                throw new SiteLinkEndedException();
            answer.EnsureSuccessStatusCode();

            var token = await SiteJson.ReadAsync<TokenIssued>(answer).ConfigureAwait(false);
            // Set before anything is stored: a token that came has to work also when the storage does not.
            _access = (SiteJson.Credential(token.AccessToken), clock().AddSeconds(token.ExpiresIn));
            _mayChart = token.MayChart() ?? _mayChart;
            var renewed = _link with
            {
                RefreshToken = token.RefreshToken is { } refresh ? SiteJson.Credential(refresh) : _link.RefreshToken,
                MayAcknowledge = token.MayAcknowledge() ?? _link.MayAcknowledge,
            };
            if (renewed != _link)
            {
                _link = renewed;
                if (!_forgotten)
                    store.Save(_link);
            }

            return token.AccessToken;
        }
        finally
        {
            _renewing.Release();
        }
    }

    /// <summary>Changes the name the TV shows the person with.</summary>
    public async Task RenameAsync(string name)
    {
        await _renewing.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_forgotten)
                return;
            _link = _link with { Name = name };
            store.Save(_link);
        }
        finally
        {
            _renewing.Release();
        }
    }

    /// <summary>
    /// Forgets the link, and asks the site to take the TV off its list of devices, and with it all of its access.
    /// It waits for a renewal that is under way, which would otherwise store the link again.
    /// </summary>
    public async Task ForgetAsync()
    {
        await LetGoAsync(() => store.Remove(_link.Person)).ConfigureAwait(false);
        await LeaveAsync().ConfigureAwait(false);
    }

    /// <summary>Stops storing the link, and then does <paramref name="then"/> before anything else can use it.</summary>
    internal async Task LetGoAsync(Action then)
    {
        await _renewing.WaitAsync().ConfigureAwait(false);
        try
        {
            _forgotten = true;
            then();
        }
        finally
        {
            _renewing.Release();
        }
    }

    /// <summary>Asks the site to take the TV off its list, once the link is let go.</summary>
    internal async Task LeaveAsync()
    {
        try
        {
            // Registering a TV that the site already lists gives the id it has there.
            var device = _device?.Id ?? await RegisterAsync(afterForgotten: true, CancellationToken.None).ConfigureAwait(false);
            using var answer = await SendAsync(
                HttpMethod.Delete, $"/api/v4/client-devices/{device}", null, CancellationToken.None, afterForgotten: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SiteLinkEndedException or JsonException || SitePairing.IsNetworkFailure(ex, CancellationToken.None))
        {
            // The TV keeps no credential. Where the site still lists it, its owner can remove it.
        }

        await SitePairing.EndAsync(http, _link).ConfigureAwait(false);
    }

    /// <summary>The alerts that are active now, also the ones that someone answered.</summary>
    /// <exception cref="SiteLinkEndedException">The site no longer accepts this TV, or lets it show no alerts.</exception>
    public async Task<IReadOnlyList<TvAlert>> ActiveAsync(CancellationToken ct)
    {
        var device = await DeviceAsync(ct).ConfigureAwait(false);
        using var answer = await SendAsync(HttpMethod.Get, $"/api/v4/client-devices/{device}/active-intents", null, ct)
            .ConfigureAwait(false);
        await EnsureMayShowAsync(answer).ConfigureAwait(false);
        var intents = await SiteJson.ReadAsync<List<DeviceIntent>>(answer).ConfigureAwait(false);
        return [.. intents.Select(ToAlert)];
    }

    /// <summary>The glucose now and in the hours before, in the unit and the colors of the person who approved this TV, or null when there is none.</summary>
    /// <param name="withChart">Whether to ask for the insulin, the carbs and the rest of the chart too.</param>
    /// <param name="ct">Stops it.</param>
    public async Task<Glucose?> GlucoseAsync(bool withChart, CancellationToken ct)
    {
        using var answer = await SendAsync(HttpMethod.Get, $"/api/v4/summary?hours={GlucoseGraph.Hours}", null, ct).ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        var summary = await SiteJson.ReadAsync<SummaryAnswer>(answer).ConfigureAwait(false);
        var readAt = clock();
        if (summary.Current is not { } current)
            return null;

        using var known = await SendAsync(HttpMethod.Get, "/api/auth/oidc/session", null, ct).ConfigureAwait(false);
        known.EnsureSuccessStatusCode();
        var session = await SiteJson.ReadAsync<SessionAnswer>(known).ConfigureAwait(false);
        // The site answers this one to anyone, so without the units of someone it does not know.
        if (!session.IsAuthenticated)
            throw new HttpRequestException("The site did not say which unit to use.");
        // As the site shows it to them: the unit they chose, else the one of the site, else mg/dL.
        var mmol = (session.Preferences?.GlucoseUnits ?? session.DefaultGlucoseUnits) == "mmol";
        var (value, outside) = current.OutsideSensorRange switch
        {
            "Below" => ("LOW", "Below the sensor range"),
            "Above" => ("HIGH", "Above the sensor range"),
            _ => (Glucose.Number(current.Sgv, mmol), null),
        };
        // Its age is told by the clock of the site alone: the one of a TV can be wrong.
        DateTimeOffset At(long mills) => readAt - TimeSpan.FromMilliseconds(summary.ServerMills - mills);
        var chart = withChart && _mayChart ? ChartAsync(summary.ServerMills, At, ct) : Task.FromResult<TreatmentChart?>(null);
        var forecast = withChart && _mayChart ? ForecastAsync(session.Preferences?.Prediction ?? new(), At, ct) : Task.FromResult<GlucoseForecast?>(null);
        await Task.WhenAll(chart, forecast).ConfigureAwait(false);
        return new Glucose(
            value, outside is not null ? null : mmol ? "mmol/L" : "mg/dL", At(current.Mills), TimeSpan.FromMilliseconds(summary.StaleAfterMills),
            new GlucoseHistory(
                [.. (summary.History ?? []).Append(current).Select(r => new GlucosePoint(At(r.Mills), r.Sgv))],
                summary.Thresholds is { } limits ? new GlucoseLimits(limits.UrgentLow, limits.Low, limits.High, limits.UrgentHigh) : null, mmol))
        {
            Range = current.Status switch
            {
                "UrgentLow" => GlucoseField.VeryLow,
                "Low" => GlucoseField.Low,
                "InRange" => GlucoseField.InRange,
                "High" => GlucoseField.High,
                "UrgentHigh" => GlucoseField.VeryHigh,
                _ => GlucoseField.RangeNotKnown,
            },
            // Past what the sensor can measure, the number stands still whatever the glucose does.
            Trend = outside is not null && current.Direction == "Flat" ? null : TrendArrow.Of(current.Direction),
            Theme = Theme.Of(session.Preferences?.ColorTheme, session.Preferences?.GlucoseRangePalette),
            Detail = outside ?? Glucose.DetailOf(current.Direction, current.Delta, mmol),
            MayChart = _mayChart,
            Chart = await chart.ConfigureAwait(false),
            Forecast = await forecast.ConfigureAwait(false),
        };
    }

    /// <summary>The chart up to <paramref name="until"/>. One that fails does not take the glucose with it.</summary>
    private async Task<TreatmentChart?> ChartAsync(long until, Func<long, DateTimeOffset> at, CancellationToken ct)
    {
        try
        {
            var from = until - (long)TimeSpan.FromHours(GlucoseGraph.Hours).TotalMilliseconds;
            using var answer = await SendAsync(
                HttpMethod.Get, $"/api/v4/chartdata/dashboard?startTime={from}&endTime={until}&intervalMinutes=5&includeHealthSeries=false", null, ct)
                .ConfigureAwait(false);
            answer.EnsureSuccessStatusCode();
            var chart = (await SiteJson.ReadAsync<ChartAnswer>(answer).ConfigureAwait(false)).ToChart(until, at);
            _chart = (chart, clock());
            return chart;
        }
        catch (Exception ex) when (IsNoAnswer(ex, ct))
        {
            return _chart is { } last && clock() - last.At < KeepChart ? last.Chart : null;
        }
    }

    /// <summary>
    /// Where the site expects the glucose to go, or null when it does not say or the person does not show it. An earlier
    /// one does not stay in its place: it began at another glucose.
    /// </summary>
    private async Task<GlucoseForecast?> ForecastAsync(ForecastPreferences chosen, Func<long, DateTimeOffset> at, CancellationToken ct)
    {
        if (!chosen.IsOn())
            return null;
        try
        {
            using var answer = await SendAsync(HttpMethod.Get, "/api/v4/predictions", null, ct).ConfigureAwait(false);
            // A site without a forecast says so with this one.
            if (answer.StatusCode == HttpStatusCode.NotFound)
                return null;
            answer.EnsureSuccessStatusCode();
            return (await SiteJson.ReadAsync<ForecastAnswer>(answer).ConfigureAwait(false)).ToForecast(chosen, at);
        }
        catch (Exception ex) when (IsNoAnswer(ex, ct))
        {
            return null;
        }
    }

    /// <summary>Whether a read failed or came back unreadable. A time that is out of range is an overflow or an argument that is.</summary>
    private static bool IsNoAnswer(Exception ex, CancellationToken ct) =>
        ex is JsonException or OverflowException or ArgumentOutOfRangeException || SitePairing.IsNetworkFailure(ex, ct);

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

        var id = await RegisterAsync(afterForgotten: false, ct).ConfigureAwait(false);
        _device = (id, clock() + RegisterEvery);
        return id;
    }

    private async Task<Guid> RegisterAsync(bool afterForgotten, CancellationToken ct)
    {
        using var answer = await SendAsync(
            HttpMethod.Post, "/api/v4/client-devices",
            new { installId = _link.InstallId, kind = "tv", capabilities = new[] { "notify" } }, ct, afterForgotten).ConfigureAwait(false);
        await EnsureMayShowAsync(answer).ConfigureAwait(false);
        return (await SiteJson.ReadAsync<DeviceRegistered>(answer).ConfigureAwait(false)).Id;
    }

    /// <summary>
    /// The person who approved this TV can lose the right to see the alerts while the site still renews its
    /// access. The code tells that refusal from one of a proxy on the way. Once a membership is over the site
    /// refuses even the tokens it just issued, without a code, so there only refusals in a row count.
    /// </summary>
    private async Task EnsureMayShowAsync(HttpResponseMessage answer)
    {
        _refusals = answer.StatusCode == HttpStatusCode.Unauthorized ? _refusals + 1 : 0;
        if (_refusals >= RefusalsThatEndIt)
            throw new SiteLinkEndedException();
        if (answer.StatusCode == HttpStatusCode.Forbidden && await SiteJson.ProblemCodeOf(answer).ConfigureAwait(false) == "missing_scope")
            throw new SiteLinkEndedException();
        answer.EnsureSuccessStatusCode();
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, object? body, CancellationToken ct, bool afterForgotten = false)
    {
        string? refused = null;
        while (true)
        {
            var token = await AccessTokenAsync(refused, afterForgotten, ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, new Uri(_link.Address, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = new StringContent(JsonSerializer.Serialize(body, SiteJson.Options), Encoding.UTF8, "application/json");
            var answer = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (answer.StatusCode != HttpStatusCode.Unauthorized || refused is not null)
                return answer;
            answer.Dispose();
            refused = token;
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
        _link.MayAcknowledge && intent.AcknowledgesForEveryone == true,
        Answered: intent.Intent != "opened");
}
