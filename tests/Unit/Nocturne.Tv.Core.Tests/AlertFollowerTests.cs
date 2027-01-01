using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Sites;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

[Trait("Category", "Unit")]
public class AlertFollowerTests : IAsyncLifetime
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);
    private static readonly Guid Alert = Guid.NewGuid();
    private static readonly SiteLink Link =
        new(Guid.NewGuid(), "Alex", new Uri("https://alex.example.test"), "client-1", "refresh-0", "install-1", MayAcknowledge: true);

    private readonly AlertScreen _screen = new(new AlertScreenSettings());
    private readonly BlockingCollection<Action> _posted = [];
    private readonly Signal _signal = new();
    private readonly Site _site = new();
    private readonly Links _links = new();
    private readonly AlertFollower _follower;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public AlertFollowerTests() =>
        _follower = new AlertFollower(_screen, _links, () => DateTimeOffset.UtcNow, _posted.Add);

    public Task InitializeAsync()
    {
        var client = new SiteClient(new HttpClient(_site), Link, _links, () => _now);
        _follower.Follow(client, _signal);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _follower.DisposeAsync();

    /// <summary>Runs what was posted to the drawing thread until <paramref name="done"/>.</summary>
    private void RunUntil(Func<bool> done)
    {
        while (!done())
        {
            _posted.TryTake(out var action, Soon).Should().BeTrue("something was to happen by now");
            action!();
        }
    }

    private ScreenView View() => _screen.View(DateTimeOffset.UtcNow);

    private sealed class Links : ISiteLinkStore
    {
        public List<Guid> Removed { get; } = [];
        public ConcurrentQueue<SiteLink> Saved { get; } = [];
        public void Save(SiteLink link) => Saved.Enqueue(link);
        public void Remove(Guid person) => Removed.Add(person);
        public IReadOnlyCollection<Guid> Hidden { get; private set; } = [];
        public IReadOnlyCollection<Guid> HiddenOf(Guid person) => Hidden;
        public void KeepHidden(Guid person, IReadOnlyCollection<Guid> alerts) => Hidden = alerts;
    }

    private sealed class Signal : ISiteSignal
    {
        public SemaphoreSlim Changed { get; } = new(0);
        public ConcurrentQueue<TimeSpan> Waits { get; } = [];
        public Task WaitAsync(TimeSpan atMost, CancellationToken ct)
        {
            Waits.Enqueue(atMost);
            return Changed.WaitAsync(ct);
        }

        public void Change() => Changed.Release();
        public ValueTask DisposeAsync() => default;
    }

    private sealed class Site : HttpMessageHandler
    {
        private readonly Guid _device = Guid.NewGuid();
        public volatile bool Down;
        public volatile bool LinkEnded;
        public volatile bool Hangs;
        public volatile bool Active = true;
        public volatile Task Summary = Task.CompletedTask;
        public ConcurrentQueue<string> Posts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Hangs)
                await Task.Delay(Timeout.Infinite, ct);
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v4/summary")
                await Summary;
            if (request.Method == HttpMethod.Post)
                Posts.Enqueue(path);
            if (Down)
                throw new HttpRequestException("No route to the site");
            var (status, body) = path switch
            {
                "/api/oauth/token" when LinkEnded => (HttpStatusCode.BadRequest, """{"error":"invalid_grant"}"""),
                "/api/oauth/token" => (HttpStatusCode.OK, """{"access_token":"a","expires_in":3600,"refresh_token":"r"}"""),
                "/api/auth/oidc/session" => (HttpStatusCode.OK, """{"isAuthenticated":true,"preferences":{"glucoseUnits":"mmol"}}"""),
                "/api/v4/summary" => (HttpStatusCode.OK, """{"current":{"sgv":121,"direction":"Flat","mills":1000},"staleAfterMills":720000,"serverMills":1000}"""),
                "/api/v4/client-devices" => (HttpStatusCode.OK, $$"""{"id":"{{_device}}"}"""),
                _ when LinkEnded => (HttpStatusCode.Unauthorized, ""),
                _ when path.EndsWith("active-intents") => (HttpStatusCode.OK, !Active ? "[]" : $$"""
                    [{"intent":"opened","excursionId":"{{Alert}}","ruleName":"Low","severity":"critical",
                      "requestedByRule":true,"acknowledgesForEveryone":true,"startedAt":"2026-12-29T20:55:00Z"}]
                    """),
                _ => (HttpStatusCode.NoContent, ""),
            };
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public void An_alert_comes_and_goes_with_what_the_site_says_at_each_signal()
    {
        RunUntil(() => View().Cards.Count == 1);

        _site.Active = false;
        _signal.Changed.Release();

        RunUntil(() => View().Cards.Count == 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_link_takes_the_place_of_the_old_one_unless_the_person_was_disconnected(bool stays)
    {
        RunUntil(() => View().Cards.Count == 1);
        var renewed = Link with { RefreshToken = "refresh-new", InstallId = "install-2" };
        var connected = new List<SiteClient>();

        var replacing = _follower.ReplaceAsync(renewed, link =>
        {
            connected.Add(new SiteClient(new HttpClient(_site), link, _links, () => _now));
            return (connected[0], _signal);
        });
        _follower.LinkOf(Link.Person).Should().BeNull("the old link is no longer in use");
        if (!stays)
            await _follower.DisconnectAsync(Link.Person);
        RunUntil(() => connected.Count == 1);
        await replacing;

        _site.Posts.Should().Contain("/api/oauth/revoke", "the site is to forget the old one");
        if (stays)
        {
            _follower.LinkOf(Link.Person)!.InstallId.Should().Be("install-2");
            _links.Removed.Should().BeEmpty("what is kept with the link stays");
            _links.Saved.Should().Contain(renewed);
            View().Cards.Should().ContainSingle();
        }
        else
        {
            _follower.LinkOf(Link.Person).Should().BeNull();
            _links.Saved.Should().NotContain(l => l.InstallId == "install-2");
        }
    }

    [Fact]
    public async Task A_glucose_that_cannot_be_read_leaves_the_last_one()
    {
        string Shown() => _screen.People(_now).Single().Panel.Value;
        await _follower.ReadGlucoseAsync(null);
        RunUntil(() => Shown() == "6.7");

        _site.Down = true;
        await _follower.ReadGlucoseAsync(null);
        while (_posted.TryTake(out var action))
            action();

        Shown().Should().Be("6.7");
    }

    [Fact]
    public async Task A_glucose_asked_for_before_the_TV_slept_does_not_show_when_its_answer_comes_after()
    {
        var summary = new TaskCompletionSource();
        _site.Summary = summary.Task;
        _screen.Watch(displayOn: true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var reading = _follower.ReadGlucoseAsync(null);
        await Task.Delay(50);
        _screen.Watch(displayOn: true, DateTimeOffset.UtcNow.AddHours(8), DateTimeOffset.UtcNow).Should().BeTrue();

        summary.SetResult();
        await reading;
        while (_posted.TryTake(out var action))
            action();

        _screen.People(_now).Single().Panel.History.Should().BeNull();
    }

    [Fact]
    public void A_site_that_cannot_be_reached_leaves_the_alert_on_the_screen_and_is_read_again()
    {
        RunUntil(() => View().Cards.Count == 1);

        _site.Down = true;
        _signal.Changed.Release();
        SpinWait.SpinUntil(() => _signal.Changed.CurrentCount == 0, Soon).Should().BeTrue();
        View().Cards.Should().ContainSingle();
        SpinWait.SpinUntil(() => _signal.Waits.Count == 2, Soon).Should().BeTrue();
        _signal.Waits.Should().Equal(AlertFollower.ReadEvery, AlertFollower.ReadAgainAfter);

        (_site.Down, _site.Active) = (false, false);
        _signal.Changed.Release();
        RunUntil(() => View().Cards.Count == 0);
    }

    [Fact]
    public async Task A_hidden_alert_is_kept_for_the_next_start_until_it_ends()
    {
        RunUntil(() => View().Cards.Count == 1);
        _screen.Press(RemoteKey.Back, DateTimeOffset.UtcNow.AddSeconds(2));

        await _follower.DoAsync(_screen.TakeRequests().OfType<ReportSeen>().Single());
        _links.Hidden.Should().Equal(Alert);

        var next = new AlertScreen(new AlertScreenSettings());
        await using (var restarted = new AlertFollower(next, _links, () => DateTimeOffset.UtcNow, _posted.Add))
        {
            restarted.Follow(new SiteClient(new HttpClient(_site), Link, _links, () => _now), new Signal());
            RunUntil(() => next.People(DateTimeOffset.UtcNow).Single().InContact);
            next.View(DateTimeOffset.UtcNow).Cards.Should().BeEmpty();
            _links.Hidden.Should().Equal(Alert);
        }

        _site.Active = false;
        _signal.Changed.Release();
        RunUntil(() => _links.Hidden.Count == 0);
    }

    [Fact]
    public async Task An_acknowledgement_the_site_did_not_take_puts_the_card_back()
    {
        RunUntil(() => View().Cards.Count == 1);
        var later = DateTimeOffset.UtcNow.AddSeconds(2);
        _screen.Press(RemoteKey.Right, later);
        _screen.Press(RemoteKey.Ok, later);
        var request = _screen.TakeRequests().OfType<Acknowledge>().Should().ContainSingle().Subject;
        _site.Down = true;

        await _follower.DoAsync(request);

        RunUntil(() => View().Cards.Any(c => c.AcknowledgeFailed));
    }

    [Fact]
    public async Task A_site_that_hangs_during_a_renewal_holds_up_neither_an_acknowledgement_nor_the_end_of_the_app()
    {
        _site.Active = true;
        RunUntil(() => View().Cards.Count == 1);
        _now += TimeSpan.FromHours(2);
        _site.Hangs = true;
        _signal.Changed.Release();
        SpinWait.SpinUntil(() => _signal.Changed.CurrentCount == 0, Soon).Should().BeTrue();

        await _follower.DoAsync(new Acknowledge(new AlertKey(Link.Person, Alert))).WaitAsync(Soon);

        await _follower.DisposeAsync().AsTask().WaitAsync(Soon);
    }

    [Fact]
    public void A_link_the_site_ended_is_forgotten_with_its_alerts_and_the_screen_says_so()
    {
        RunUntil(() => View().Cards.Count == 1);

        _site.LinkEnded = true;
        _signal.Changed.Release();

        RunUntil(() => View().Ended.Count > 0);
        View().Ended.Should().Equal("Alex");
        _links.Removed.Should().NotBeEmpty().And.OnlyContain(p => p == Link.Person);
        View().Cards.Should().BeEmpty();
        _follower.Addresses.Should().BeEmpty("it can be connected again");
    }

    [Fact]
    public void All_sites_are_read_when_the_TV_is_back()
    {
        RunUntil(() => View().Cards.Count == 1);
        _site.Active = false;

        _follower.ReadNow();

        RunUntil(() => View().Cards.Count == 0);
    }

    [Fact]
    public async Task Disconnecting_removes_the_link_and_the_alerts_even_while_the_site_is_away()
    {
        RunUntil(() => View().Cards.Count == 1);
        _site.Down = true;

        await _follower.DisconnectAsync(Link.Person);

        _links.Removed.Should().NotBeEmpty().And.OnlyContain(p => p == Link.Person);
        View().Cards.Should().BeEmpty();
    }

    [Fact]
    public async Task Reports_go_to_the_site_of_the_alerts_person()
    {
        RunUntil(() => View().Cards.Count == 1);

        await _follower.DoAsync(new ReportSeen(new AlertKey(Link.Person, Alert)));
        await _follower.DoAsync(new ReportSeen(new AlertKey(Guid.NewGuid(), Alert)));

        _site.Posts.Where(p => p.EndsWith($"/alerts/{Alert}/seen")).Should().ContainSingle();
    }

    [Fact]
    public void The_live_events_and_the_kind_of_device_are_the_ones_the_site_uses()
    {
        var onTheWire = Enum.GetValues<HubEvent>().Select(e => System.Text.Json.JsonSerializer.Serialize(e).Trim('"')).ToList();

        onTheWire.Should().Contain(SiteSignal.DataHubEvents).And.Contain(SiteSignal.AlertHubEvents).And.Contain(SiteSignal.GlucoseEvent);
        DeviceKinds.Tv.Should().Be("tv");
    }
}
