using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Drawing;
using Nocturne.Tv.Core.Sites;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

[Trait("Category", "Unit")]
public class SiteTests
{
    private static readonly Uri Address = new("https://alex.example.test");
    private static readonly Guid Device = Guid.NewGuid();
    private static readonly SiteLink Link = new(Guid.NewGuid(), "Alex", Address, "client-1", "refresh-0", "install-1", MayAcknowledge: true);

    private readonly FakeSite _site = new();
    private readonly Links _links = new();
    private DateTimeOffset _now = new(2026, 12, 29, 21, 0, 0, TimeSpan.Zero);

    private sealed class Links : ISiteLinkStore
    {
        public List<SiteLink> Saved { get; } = [];
        public void Save(SiteLink link) => Saved.Add(link);
        public void Remove(Guid person) => Saved.Clear();
        public IReadOnlyCollection<Guid> HiddenOf(Guid person) => [];
        public void KeepHidden(Guid person, IReadOnlyCollection<Guid> alerts) { }
    }

    /// <summary>Answers each path with what the test set, and gives a new refresh token with each access token.</summary>
    private sealed class FakeSite : HttpMessageHandler
    {
        public List<(string Path, string Body, string? Token)> Requests { get; } = [];
        public Dictionary<string, Func<string, (HttpStatusCode, object?)>> Answers { get; } = [];
        public int Renewals { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((path, body, request.Headers.Authorization?.Parameter));
            var (status, answer) = Answers.TryGetValue(path, out var set) ? set(body)
                : path == "/api/oauth/token" ? Renewed()
                : path == "/api/v4/client-devices/capabilities" ? (HttpStatusCode.OK, new { kinds = new[] { "companion", "tv" } })
                : path == "/api/v4/client-devices" ? (HttpStatusCode.OK, new { id = Device })
                : (HttpStatusCode.NotFound, null);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(answer is null ? "" : JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json"),
            };
        }

        private (HttpStatusCode, object?) Renewed()
        {
            Renewals++;
            return (HttpStatusCode.OK, new { access_token = $"access-{Renewals}", expires_in = 3600, refresh_token = $"refresh-{Renewals}" });
        }

        public IEnumerable<string> BodiesOf(string path) => Requests.Where(r => r.Path == path).Select(r => r.Body);
    }

    private SiteClient Client() => new(new HttpClient(_site), Link, _links, () => _now);

    private static string IntentsPath => $"/api/v4/client-devices/{Device}/active-intents";

    private void Intents(params object[] intents) => _site.Answers[IntentsPath] = _ => (HttpStatusCode.OK, intents);

    private static object Intent(string intent, string severity, bool? forEveryone = true, bool requested = true) => new
    {
        intent, excursionId = Guid.NewGuid(), ruleName = "Low", severity, requestedByRule = requested,
        acknowledgesForEveryone = forEveryone, startedAt = "2026-12-29T20:55:00Z", capabilities = new[] { "notify" },
    };

    private void Device_flow(params (HttpStatusCode, object)[] tokenAnswers)
    {
        var next = 0;
        _site.Answers["/api/oauth/register"] = _ => (HttpStatusCode.OK, new { client_id = "client-1" });
        _site.Answers["/api/oauth/device"] = _ => (HttpStatusCode.OK, new
        {
            device_code = "device-code", user_code = "ABCD-EFGH", verification_uri = "https://alex.example.test/device",
            verification_uri_complete = "https://alex.example.test/device?code=ABCD-EFGH", expires_in = 600, interval = 5,
        });
        _site.Answers["/api/oauth/token"] = _ => tokenAnswers[Math.Min(next++, tokenAnswers.Length - 1)];
    }

    private static (HttpStatusCode, object) Refusal(string error) => (HttpStatusCode.BadRequest, new { error });

    private async Task<(PairingOutcome, SiteLink?, List<double>)> PairAsync(bool mayAcknowledge = false)
    {
        var waits = new List<double>();
        var pairing = await SitePairing.StartAsync(
            new HttpClient(_site), Address, mayAcknowledge, _now, CancellationToken.None,
            (time, _) =>
            {
                waits.Add(time.TotalSeconds);
                _now += time;
                return Task.CompletedTask;
            });
        pairing.Code.Should().Be(new PairingCode(
            "ABCD-EFGH", "https://alex.example.test/device", "https://alex.example.test/device?code=ABCD-EFGH", _now.AddMinutes(10)));
        var (outcome, link) = await pairing.WaitAsync(() => _now, CancellationToken.None);
        return (outcome, link, waits);
    }

    [Fact]
    public async Task Pairing_waits_as_the_site_asks_until_someone_approves()
    {
        Device_flow(
            Refusal("authorization_pending"), Refusal("slow_down"), (HttpStatusCode.BadGateway, "no JSON object"),
            (HttpStatusCode.OK, new { access_token = "a", expires_in = 3600, refresh_token = "refresh-0", scope = SitePairing.ScopesFor(true) }));

        var (outcome, link, waits) = await PairAsync();

        outcome.Should().Be(PairingOutcome.Connected);
        link.Should().BeEquivalentTo(Link, o => o.Excluding(l => l.Person).Excluding(l => l.InstallId));
        waits.Should().Equal(5, 5, 10, 10);
    }

    [Theory]
    [InlineData("access_denied", PairingOutcome.Refused)]
    [InlineData("expired_token", PairingOutcome.Expired)]
    [InlineData("authorization_pending", PairingOutcome.Expired)]
    public async Task Pairing_ends_without_a_link_when_nobody_approves(string error, PairingOutcome expected)
    {
        Device_flow(Refusal(error));

        var (outcome, link, _) = await PairAsync();

        (outcome, link).Should().Be((expected, null));
    }

    [Theory]
    [InlineData(false, "alerts.read")]
    [InlineData(true, "alerts.read alerts.readwrite")]
    public async Task Only_a_TV_that_was_allowed_to_acknowledge_asks_for_it(bool allowed, string scope)
    {
        Device_flow(Refusal("access_denied"));

        await PairAsync(allowed);

        Uri.UnescapeDataString(_site.BodiesOf("/api/oauth/device").Single()).Replace('+', ' ')
            .Should().EndWith($"scope=glucose.read {scope} device.notify treatments.read devices.read therapy.read");
    }

    [Theory]
    [InlineData("glucose.read device.notify")]
    [InlineData("glucose.read alerts.read")]
    [InlineData("")]
    public async Task A_link_that_would_show_no_alerts_is_given_back_and_not_called_connected(string scope)
    {
        Device_flow((HttpStatusCode.OK, new { access_token = "a", expires_in = 3600, refresh_token = "refresh-0", scope }));

        var (outcome, link, _) = await PairAsync();

        (outcome, link).Should().Be((PairingOutcome.NotAllowed, null));
        _site.BodiesOf("/api/oauth/revoke").Should().ContainSingle().Which.Should().Contain("token=refresh-0");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "companion", false)]
    [InlineData(HttpStatusCode.NotFound, null, false)]
    [InlineData(HttpStatusCode.OK, "tv", true)]
    [InlineData(HttpStatusCode.BadGateway, null, true)]
    public async Task A_site_that_sends_no_alerts_to_a_TV_is_not_called_connected(HttpStatusCode status, string? kind, bool connects)
    {
        Device_flow((HttpStatusCode.OK, new { access_token = "a", expires_in = 3600, refresh_token = "refresh-0", scope = SitePairing.ScopesFor(false) }));
        _site.Answers["/api/v4/client-devices/capabilities"] = _ => (status, kind is null ? null : new { kinds = new[] { kind } });

        var (outcome, link, _) = await PairAsync();

        outcome.Should().Be(connects ? PairingOutcome.Connected : PairingOutcome.NotSupported);
        (link is not null).Should().Be(connects);
        _site.BodiesOf("/api/oauth/revoke").Should().HaveCount(connects ? 0 : 1);
        _site.Requests.Should().Contain(("/api/v4/client-devices/capabilities", "", "a"));
    }

    [Fact]
    public async Task A_credential_that_is_not_printable_ASCII_is_refused()
    {
        Device_flow((HttpStatusCode.OK, new { access_token = "a", expires_in = 3600, refresh_token = "r\u00e9" }));

        await FluentActions.Awaiting(() => PairAsync()).Should().ThrowAsync<System.Text.Json.JsonException>();
    }

    [Theory]
    [InlineData("active-intents")]
    [InlineData("client-devices")]
    public async Task A_TV_that_may_no_longer_see_the_alerts_ends_its_link(string refusedBy)
    {
        Intents();
        _site.Answers[refusedBy == "active-intents" ? IntentsPath : "/api/v4/client-devices"] =
            _ => (HttpStatusCode.Forbidden, new { status = 403, code = "missing_scope", scopes = new[] { "alerts.read" } });

        await FluentActions.Awaiting(() => Client().ActiveAsync(CancellationToken.None)).Should().ThrowAsync<SiteLinkEndedException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_site_that_keeps_refusing_new_tokens_ends_the_link_unless_it_answers_in_between(bool answersOnce)
    {
        var refuses = true;
        _site.Answers[IntentsPath] = _ => refuses ? (HttpStatusCode.Unauthorized, null) : (HttpStatusCode.OK, Array.Empty<object>());
        var client = Client();
        for (var i = 1; i < SiteClient.RefusalsThatEndIt; i++)
            await client.Awaiting(c => c.ActiveAsync(CancellationToken.None)).Should().ThrowAsync<HttpRequestException>();
        if (answersOnce)
        {
            refuses = false;
            await client.ActiveAsync(CancellationToken.None);
            refuses = true;
        }

        var next = await Record.ExceptionAsync(() => client.ActiveAsync(CancellationToken.None));

        next.Should().BeOfType(answersOnce ? typeof(HttpRequestException) : typeof(SiteLinkEndedException));
    }

    [Theory]
    [InlineData("before it asked for anything")]
    [InlineData("after its access ran out")]
    [InlineData("while the site does not answer")]
    public async Task A_TV_that_is_disconnected_leaves_the_sites_list_and_stores_nothing(string when)
    {
        Intents();
        var client = Client();
        if (when == "after its access ran out")
        {
            await client.ActiveAsync(CancellationToken.None);
            _now = _now.AddHours(2);
        }
        else if (when == "while the site does not answer")
            _site.Answers["/api/oauth/token"] = _ => (HttpStatusCode.BadGateway, null);

        await client.ForgetAsync();

        _links.Saved.Should().BeEmpty();
        _site.Requests.Any(r => r.Path == $"/api/v4/client-devices/{Device}").Should().Be(when != "while the site does not answer");
        _site.BodiesOf("/api/oauth/revoke").Should().ContainSingle();
    }

    [Theory]
    [InlineData("a page of a proxy")]
    [InlineData(null)]
    public async Task A_refusal_that_is_not_the_sites_own_keeps_the_link(string? page)
    {
        _site.Answers[IntentsPath] = _ => (HttpStatusCode.Forbidden, page);

        await FluentActions.Awaiting(() => Client().ActiveAsync(CancellationToken.None)).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("/api/oauth/register")]
    [InlineData("/api/oauth/device")]
    public async Task A_site_that_was_asked_too_often_is_told_from_a_wrong_address(string path)
    {
        Device_flow();
        _site.Answers[path] = _ => (HttpStatusCode.TooManyRequests, null);

        await FluentActions.Awaiting(() => PairAsync()).Should().ThrowAsync<TooManyRequestsException>();
    }

    [Fact]
    public async Task A_link_that_comes_as_someone_stops_waiting_is_still_given_so_it_can_be_ended()
    {
        Device_flow();
        using var stop = new CancellationTokenSource();
        _site.Answers["/api/oauth/token"] = _ =>
        {
            stop.Cancel();
            return (HttpStatusCode.OK, new { access_token = "a", expires_in = 3600, refresh_token = "refresh-0" });
        };
        var pairing = await SitePairing.StartAsync(
            new HttpClient(_site), Address, false, _now, CancellationToken.None, (_, _) => Task.CompletedTask);

        (await pairing.WaitAsync(() => _now, stop.Token)).Link.Should().NotBeNull();
    }

    [Fact]
    public async Task Answered_alerts_are_told_from_open_ones_and_an_unknown_severity_is_critical()
    {
        Intents(
            Intent("opened", "warning"), Intent("acknowledged", "critical"), Intent("snoozed", "critical"),
            Intent("silenced", "critical"), Intent("opened", "emergency", forEveryone: null, requested: false));

        var alerts = await Client().ActiveAsync(CancellationToken.None);

        alerts.Select(a => a.Answered).Should().Equal(false, true, true, true, false);
        alerts.Where(a => !a.Answered).Select(a => (a.Severity, a.CanAcknowledge, a.RequestedByRule)).Should().Equal(
            (AlertSeverity.Warning, true, true), (AlertSeverity.Critical, false, false));
        alerts.Should().OnlyContain(a => a.Key.Person == Link.Person);
    }

    [Fact]
    public async Task A_TV_follows_what_the_site_allows_it_and_offers_to_acknowledge_only_then()
    {
        Device_flow((HttpStatusCode.OK, new
        {
            access_token = "a", expires_in = 3600, refresh_token = "refresh-0", scope = SitePairing.ScopesFor(false),
        }));
        var (_, link, _) = await PairAsync(mayAcknowledge: true);
        link!.MayAcknowledge.Should().BeFalse();

        Intents(Intent("opened", "critical"));
        _site.Answers["/api/oauth/token"] = _ => (HttpStatusCode.OK, new
        {
            access_token = "b", expires_in = 3600, refresh_token = "refresh-1", scope = SitePairing.ScopesFor(false),
        });

        (await Client().ActiveAsync(CancellationToken.None)).Single().CanAcknowledge.Should().BeFalse();
        _links.Saved.Last().MayAcknowledge.Should().BeFalse();
    }

    [Fact]
    public async Task Each_new_refresh_token_is_stored_and_the_last_one_is_used()
    {
        Intents();
        var client = Client();

        await Task.WhenAll(client.AccessTokenAsync(CancellationToken.None), client.AccessTokenAsync(CancellationToken.None));
        _now = _now.AddMinutes(59.5);
        await client.AccessTokenAsync(CancellationToken.None);

        _links.Saved.Select(l => l.RefreshToken).Should().Equal("refresh-1", "refresh-2");
        _site.BodiesOf("/api/oauth/token").Select(b => b.Split("refresh_token=")[1]).Should().Equal("refresh-0", "refresh-1");
    }

    [Fact]
    public async Task A_site_that_ended_the_link_is_told_from_one_that_cannot_answer()
    {
        _site.Answers["/api/oauth/token"] = _ => (HttpStatusCode.BadGateway, null);
        await FluentActions.Awaiting(() => Client().ActiveAsync(CancellationToken.None)).Should().ThrowAsync<HttpRequestException>();

        _site.Answers["/api/oauth/token"] = _ => Refusal("invalid_grant");
        await FluentActions.Awaiting(() => Client().ActiveAsync(CancellationToken.None)).Should().ThrowAsync<SiteLinkEndedException>();
    }

    [Fact]
    public async Task A_refused_access_token_is_replaced_once()
    {
        var refusals = 1;
        _site.Answers[IntentsPath] = _ => refusals-- > 0
            ? (HttpStatusCode.Unauthorized, null) : (HttpStatusCode.OK, Array.Empty<object>());

        (await Client().ActiveAsync(CancellationToken.None)).Should().BeEmpty();

        _site.Requests.Where(r => r.Path == IntentsPath).Select(r => r.Token).Should().Equal("access-1", "access-2");
    }

    [Fact]
    public async Task The_TV_registers_again_now_and_then_so_one_removed_at_the_site_does_not_stay_silent()
    {
        Intents();
        var client = Client();

        foreach (var minutes in new[] { 0, 5, 5 })
        {
            _now = _now.AddMinutes(minutes);
            await client.ActiveAsync(CancellationToken.None);
        }

        _site.BodiesOf("/api/v4/client-devices").Should().HaveCount(2)
            .And.OnlyContain(b => b == """{"installId":"install-1","kind":"tv","capabilities":["notify"]}""");
    }

    [Theory]
    [InlineData("acknowledged", true)]
    [InlineData("closed", true)]
    [InlineData("muted", false)]
    [InlineData("sent_again", false)]
    public async Task An_acknowledgement_that_did_not_stop_the_alert_for_everyone_is_a_failure(string outcome, bool stands)
    {
        var alert = Guid.NewGuid();
        _site.Answers[$"/api/v4/alerts/excursions/{alert}/acknowledge"] = _ => (HttpStatusCode.OK, new { outcome });

        var act = FluentActions.Awaiting(() => Client().AcknowledgeAsync(alert, CancellationToken.None));

        if (stands)
            await act.Should().NotThrowAsync();
        else
            await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Reports_go_to_this_TV_at_the_site_and_one_on_an_alert_that_ended_is_dropped()
    {
        var alert = Guid.NewGuid();
        var path = $"/api/v4/client-devices/{Device}/alerts/{alert}";
        _site.Answers[$"{path}/shown"] = _ => (HttpStatusCode.NoContent, null);
        var client = Client();

        await client.ReportShownAsync(alert, soundPlayed: true, CancellationToken.None);
        await client.ReportSeenAsync(alert, CancellationToken.None);

        _site.BodiesOf($"{path}/shown").Should().Equal("""{"soundPlayed":true}""");
        _site.BodiesOf($"{path}/seen").Should().ContainSingle();
    }

    [Fact]
    public async Task The_live_connections_are_tried_again_after_they_could_not_be_made()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var link = Link with { Address = new Uri($"http://{listener.LocalEndpoint}") };
        await using var signal = new SiteSignal(new SiteClient(new HttpClient(_site), link, _links, () => _now));

        // Each hub has to come three times: the library can also fail in the try after the first.
        var tries = new Dictionary<string, int>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (tries.Count < 2 || tries.Values.Any(t => t < 3))
        {
            using var connection = await listener.AcceptTcpClientAsync(limit.Token);
            var path = (await new StreamReader(connection.GetStream()).ReadLineAsync(limit.Token) ?? "").Split('?')[0];
            tries[path] = tries.GetValueOrDefault(path) + 1;
        }

        tries.Keys.Should().BeEquivalentTo("POST /hubs/data/negotiate", "POST /hubs/alerts/negotiate");
    }

    private void Site_glucose(object? current, string? units = null, string? ofSite = null, bool known = true)
    {
        _site.Answers["/api/auth/oidc/session"] = _ =>
            (HttpStatusCode.OK, new { isAuthenticated = known, preferences = new { glucoseUnits = units }, defaultGlucoseUnits = ofSite });
        _site.Answers["/api/v4/summary"] = _ => (HttpStatusCode.OK, new { current, staleAfterMills = 720_000, serverMills = 10_000_000 });
    }

    [Theory]
    [InlineData("mmol", "FortyFiveUp", 7.0, null, "6.7", "mmol/L", 45, 1, "Rising slowly, +0.4")]
    [InlineData("mg/dl", "DoubleDown", -16.4, null, "121", "mg/dL", 180, 2, "Falling very fast, -16")]
    [InlineData("mmol", "Flat", -0.5, null, "6.7", "mmol/L", 90, 1, "Stable, 0.0")]
    [InlineData(null, "NotComputable", null, null, "121", "mg/dL", null, null, null)]
    [InlineData(null, "TripleUp", null, null, "121", "mg/dL", 0, 3, "Rising extremely fast")]
    [InlineData(null, null, 3.0, null, "121", "mg/dL", null, null, "+3")]
    [InlineData("mmol", "Flat", null, "Below", "LOW", null, null, null, "Below the sensor range")]
    [InlineData("mg/dl", "SingleUp", null, "Above", "HIGH", null, 0, 1, "Above the sensor range")]
    public async Task The_glucose_and_its_trend_read_as_on_the_site_of_the_person_who_approved_the_TV(
        string? units, string? direction, double? delta, string? outside, string value, string? unit, int? degrees, int? count, string? detail)
    {
        Site_glucose(new { sgv = 121.0, direction, delta, status = "InRange", mills = 9_820_000, outsideSensorRange = outside }, units);

        var glucose = (await Client().GlucoseAsync(false, default))!;

        (glucose.Value, glucose.Unit, glucose.Detail).Should().Be((value, unit, detail));
        glucose.Trend.Should().Be(degrees is null ? null : new TrendArrow(degrees.Value, count!.Value));
        // The clock of this TV is years from the one of the site.
        glucose.At.Should().Be(_now.AddMinutes(-3));
    }

    [Theory]
    [InlineData("nightscout", null)]
    [InlineData("trio", "clarity")]
    [InlineData(null, "theme")]
    public async Task The_colors_are_those_the_person_who_approved_the_TV_chose(string? colorTheme, string? glucoseRangePalette)
    {
        Site_glucose(new { sgv = 121.0, mills = 9_820_000 });
        _site.Answers["/api/auth/oidc/session"] = _ =>
            (HttpStatusCode.OK, new { isAuthenticated = true, preferences = new { colorTheme, glucoseRangePalette } });

        (await Client().GlucoseAsync(false, default))!.Theme.Should().Be(Theme.Of(colorTheme, glucoseRangePalette));
    }

    [Theory]
    [InlineData("UrgentLow", GlucoseField.VeryLow)]
    [InlineData("Low", GlucoseField.Low)]
    [InlineData("InRange", GlucoseField.InRange)]
    [InlineData("High", GlucoseField.High)]
    [InlineData("UrgentHigh", GlucoseField.VeryHigh)]
    [InlineData("Unknown", GlucoseField.RangeNotKnown)]
    [InlineData(null, GlucoseField.RangeNotKnown)]
    public async Task The_range_is_the_one_the_site_says(string? status, GlucoseField range)
    {
        Site_glucose(new { sgv = 121.0, status, mills = 9_820_000 });

        (await Client().GlucoseAsync(false, default))!.Range.Should().Be(range);
    }

    [Fact]
    public async Task A_glucose_does_not_look_younger_when_the_unit_takes_long_to_come()
    {
        Site_glucose(new { sgv = 121.0, direction = "Flat", mills = 9_820_000 });
        var (read, session) = (_now, _site.Answers["/api/auth/oidc/session"]);
        _site.Answers["/api/auth/oidc/session"] = body =>
        {
            _now = _now.AddSeconds(30);
            return session(body);
        };

        (await Client().GlucoseAsync(false, default))!.At.Should().Be(read.AddMinutes(-3));
    }

    [Fact]
    public async Task The_glucose_of_the_hours_before_comes_with_the_limits_of_the_site()
    {
        Site_glucose(new { sgv = 121.0, direction = "Flat", mills = 9_820_000 }, "mmol");
        var current = new { sgv = 121.0, direction = "Flat", mills = 9_820_000 };
        _site.Answers["/api/v4/summary"] = _ => (HttpStatusCode.OK, new
        {
            current, history = new[] { new { sgv = 65.0, mills = 9_520_000 } }, thresholds = new { urgentLow = 54.0, low = 70.0, high = 180.0, urgentHigh = 250.0 },
            staleAfterMills = 720_000, serverMills = 10_000_000,
        });

        var history = (await Client().GlucoseAsync(false, default))!.History;

        history.Points.Should().Equal(new GlucosePoint(_now.AddMinutes(-8), 65), new GlucosePoint(_now.AddMinutes(-3), 121));
        (history.Limits, history.Mmol).Should().Be((new GlucoseLimits(54, 70, 180, 250), true));
    }

    private const string ChartPath = "/api/v4/chartdata/dashboard";

    private void Site_chart(object chart) => _site.Answers[ChartPath] = _ => (HttpStatusCode.OK, chart);

    [Fact]
    public async Task The_chart_is_by_the_clock_of_the_TV_and_leaves_out_what_was_noted()
    {
        Site_glucose(new { sgv = 121.0, direction = "Flat", mills = 9_820_000 });
        Site_chart(new
        {
            iobSeries = new object[] { new { timestamp = 9_700_000, value = 1.5 }, new { timestamp = 10_000_000, value = (double?)null } },
            basalSeries = new object[]
            {
                new { timestamp = 9_700_000, rate = 1.2, scheduledRate = 0.8, origin = "Algorithm" },
                new { timestamp = 9_400_000, rate = 3.0, scheduledRate = 0.8, origin = "Algorithm", drawn = new { rate = 1.4, extendedBolusRate = 0.6, origin = "ExtendedBolus" } },
                new { timestamp = 9_900_000, rate = (double?)null, origin = "Unknown" },
            },
            bolusMarkers = new object[] { new { time = 9_700_000, insulin = 2.5, bolusType = "Bolus" }, new { time = 9_760_000, insulin = 0.2, bolusType = "Smb" } },
            carbMarkers = new object[] { new { time = 9_700_000, carbs = 30, label = "Lunch" } },
            pumpModeSpans = new object[] { new { startMills = 9_700_000, endMills = (long?)null, state = "EaseOff", category = "PumpMode", color = "pump-mode-ease-off" } },
            deviceEventMarkers = new object[] { new { time = 9_700_000, eventType = "PumpBatteryChange", renewal = "PumpBattery", notes = "private" } },
            lastPumpSyncMills = 9_940_000,
        });

        var glucose = (await Client().GlucoseAsync(true, default))!;

        var chart = glucose.Chart!;
        var at = _now.AddMinutes(-5);
        glucose.MayChart.Should().BeTrue();
        chart.Iob.Should().Equal(new ChartValue(at, 1.5), new ChartValue(_now, null));
        chart.Basal.Should().Equal(
            new BasalStep(_now.AddMinutes(-10), 1.4, 0.8, BasalKind.ExtendedBolus, OnScheduled: true),
            new BasalStep(at, 1.2, 0.8, BasalKind.Temporary), new BasalStep(_now.AddSeconds(-100), null, null, BasalKind.Unknown));
        chart.Boluses.Should().Equal(new Dose(at, 2.5), new Dose(at.AddMinutes(1), 0.2, Automatic: true));
        chart.Carbs.Should().Equal(new Dose(at, 30));
        chart.PumpModes.Should().Equal(new ChartSpan(at, null, "Ease off", "pump-mode-ease-off"));
        chart.Changes.Should().Equal(new ChartEvent(at, "Battery"));
        chart.PumpSyncedAt.Should().Be(_now.AddMinutes(-1));
    }

    [Fact]
    public async Task The_chart_is_asked_for_only_where_it_shows_and_the_site_allows_it()
    {
        Site_glucose(new { sgv = 121.0, direction = "Flat", mills = 9_820_000 });
        Site_chart(new { });

        (await Client().GlucoseAsync(false, default))!.Chart.Should().BeNull();
        _site.Answers["/api/oauth/token"] = _ => (HttpStatusCode.OK, new
        {
            access_token = "a", expires_in = 3600, refresh_token = "refresh-1", scope = "glucose.read alerts.read device.notify",
        });
        var refused = (await Client().GlucoseAsync(true, default))!;

        (refused.Chart, refused.MayChart).Should().Be((null, false));
        _site.Requests.Should().NotContain(r => r.Path == ChartPath);
    }

    [Fact]
    public async Task A_chart_that_fails_leaves_the_glucose_and_for_ten_minutes_the_last_chart()
    {
        Site_glucose(new { sgv = 121.0, direction = "Flat", mills = 9_820_000 });
        Site_chart(new { });
        var client = Client();
        var first = (await client.GlucoseAsync(true, default))!.Chart;
        first.Should().NotBeNull();
        _site.Answers[ChartPath] = _ => (HttpStatusCode.InternalServerError, null);

        _now = _now.AddMinutes(9);
        (await client.GlucoseAsync(true, default))!.Chart.Should().BeSameAs(first);
        _now = _now.AddMinutes(2);
        var later = (await client.GlucoseAsync(true, default))!;

        (later.Value, later.Chart).Should().Be(("121", null));
    }

    private const string ForecastPath = "/api/v4/predictions";

    private static readonly Dictionary<string, double[]> Curves = new()
    {
        ["default"] = [121, 130, 140], ["iobOnly"] = [121, 110], ["cob"] = [121, 150, 190, 230], ["zeroTemp"] = [],
    };

    private void Site_forecast(object? preferences, object? predictions = null, bool isEstimate = false)
    {
        Site_glucose(new { sgv = 121.0, direction = "Flat", mills = 9_820_000 });
        Site_chart(new { });
        _site.Answers["/api/auth/oidc/session"] = _ => (HttpStatusCode.OK, new { isAuthenticated = true, preferences = new { prediction = preferences } });
        _site.Answers[ForecastPath] = _ => (HttpStatusCode.OK, new
        {
            timestamp = DateTimeOffset.FromUnixTimeMilliseconds(9_820_000), intervalMinutes = 5, isEstimate, predictions = predictions ?? Curves,
        });
    }

    private async Task<GlucoseForecast?> Forecast() => (await Client().GlucoseAsync(true, default))!.Forecast;

    [Fact]
    public async Task The_forecast_is_an_area_around_all_its_lines_until_someone_chooses_otherwise()
    {
        Site_forecast(preferences: null, isEstimate: true);

        var forecast = (await Forecast())!;

        var start = _now.AddMinutes(-3);
        (forecast.Ahead, forecast.IsEstimate).Should().Be((TimeSpan.FromMinutes(30), true));
        forecast.Lines.Should().BeEmpty();
        forecast.Cone.Should().Equal(
            [new ForecastSpread(start, 121, 121), new ForecastSpread(start.AddMinutes(5), 110, 150), new ForecastSpread(start.AddMinutes(10), 140, 190)],
            "it is as long as the first line");
    }

    [Theory]
    [InlineData("lines", new[] { ForecastCurve.Main, ForecastCurve.Iob, ForecastCurve.Cob })]
    [InlineData("main", new[] { ForecastCurve.Main })]
    [InlineData("iob", new[] { ForecastCurve.Iob })]
    [InlineData("cob", new[] { ForecastCurve.Cob })]
    [InlineData("zt", null)]
    [InlineData("uam", null)]
    public async Task The_forecast_has_the_lines_that_the_person_who_approved_the_TV_chose(string displayMode, ForecastCurve[]? curves)
    {
        Site_forecast(new { minutes = 60, displayMode });

        var forecast = await Forecast();

        forecast?.Lines.Select(l => l.Curve).Should().Equal(curves!);
        (forecast is null).Should().Be(curves is null);
        if (forecast is null)
            return;
        (forecast.Ahead, forecast.Cone.Count).Should().Be((TimeSpan.FromHours(1), 0));
        forecast.Lines.Select(l => l.Strong).Should().Equal(curves!.Select(c => displayMode != "lines" || c == ForecastCurve.Main));
        forecast.Lines[0].Points[1].At.Should().Be(_now.AddMinutes(2));
    }

    [Theory]
    [InlineData("zt", ForecastCurve.ZeroTemp)]
    [InlineData("uam", ForecastCurve.Uam)]
    public async Task Each_line_is_the_one_the_site_means(string displayMode, ForecastCurve curve)
    {
        Site_forecast(new { displayMode }, new { zeroTemp = new[] { 100.0, 90 }, uam = new[] { 100.0, 110 } });

        (await Forecast())!.Lines.Should().ContainSingle().Which.Should().Match<ForecastLine>(l =>
            l.Curve == curve && l.Points[1].Mgdl == (curve == ForecastCurve.Uam ? 110 : 90));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_forecast_that_does_not_come_takes_neither_the_glucose_nor_the_chart_with_it_and_no_earlier_one_stays(HttpStatusCode answer)
    {
        Site_forecast(preferences: null);
        var client = Client();
        (await client.GlucoseAsync(true, default))!.Forecast.Should().NotBeNull();
        _site.Answers[ForecastPath] = _ => (answer, null);

        var glucose = (await client.GlucoseAsync(true, default))!;

        (glucose.Value, glucose.Chart is null, glucose.Forecast).Should().Be(("121", false, null));
    }

    [Fact]
    public async Task The_forecast_is_asked_for_only_where_it_shows_and_the_person_wants_it()
    {
        Site_forecast(new { enabled = false });

        (await Client().GlucoseAsync(true, default))!.Forecast.Should().BeNull();
        Site_forecast(new { enabled = true });
        (await Client().GlucoseAsync(false, default))!.Forecast.Should().BeNull();

        _site.Requests.Should().NotContain(r => r.Path == ForecastPath);
    }

    [Fact]
    public async Task A_site_without_a_reading_has_no_glucose()
    {
        Site_glucose(current: null);

        (await Client().GlucoseAsync(false, default)).Should().BeNull();
    }

    [Theory]
    [InlineData(null, "mmol", "mmol/L")]
    [InlineData("mg/dl", "mmol", "mg/dL")]
    [InlineData("mmol", "mg/dl", "mmol/L")]
    public async Task Someone_who_chose_no_unit_has_the_one_of_the_site(string? units, string ofSite, string shown)
    {
        Site_glucose(new { sgv = 121.0, direction = "NONE", mills = 9_820_000 }, units, ofSite);

        (await Client().GlucoseAsync(false, default))!.Unit.Should().Be(shown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_glucose_whose_unit_is_not_known_is_not_shown_in_another_one(bool fails)
    {
        Site_glucose(new { sgv = 121.0, direction = "Flat", mills = 9_820_000 }, known: false);
        if (fails)
            _site.Answers["/api/auth/oidc/session"] = _ => (HttpStatusCode.InternalServerError, null);

        await Client().Invoking(c => c.GlucoseAsync(false, default)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public void A_link_does_not_print_its_token()
    {
        Link.ToString().Should().NotContain("refresh-0");
    }
}
