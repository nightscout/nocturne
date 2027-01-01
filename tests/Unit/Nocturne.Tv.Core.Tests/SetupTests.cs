using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Setup;
using Nocturne.Tv.Core.Sites;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

[Trait("Category", "Unit")]
public class SetupTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tv-core-").FullName;
    private readonly BlockingCollection<Action> _posted = [];
    private readonly Actions _actions = new();
    private readonly SetupScreen _setup;

    public SetupTests() => _setup = new SetupScreen(_actions, _posted.Add);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static SiteLink LinkTo(string name) =>
        new(Guid.NewGuid(), name, new Uri($"https://{name}.example.test"), "client-1", "refresh-0", "install-1");

    private SetupPage Page => (SetupPage)_setup.View;

    private SetupMain Main => (SetupMain)_setup.View;

    private List<SetupRow> Settings => [.. Main.Panel!.Groups.SelectMany(g => g.Rows)];

    private string On => Main.Focus switch
    {
        SetupFocus.Panel => Settings[Main.Panel!.Selected].Label,
        SetupFocus.Person => Main.People.Single(p => p.Person == Main.Focused).Panel.Name!,
        SetupFocus.Legend => TreatmentChart.NameOf(Main.Chart!.Selected!.Value),
        SetupFocus.Button => Main.Start?.Button ?? Main.Chart!.Ask!,
        var other => other.ToString(),
    };

    private void Press(params RemoteKey[] keys)
    {
        foreach (var key in keys)
            _setup.Press(key).Should().BeTrue();
    }

    /// <summary>Goes to a row of the page or of the settings, or to a person, and presses OK.</summary>
    private void Choose(string label)
    {
        if (_setup.View is SetupPage page)
        {
            var index = page.Rows.ToList().FindIndex(r => r.Label == label);
            index.Should().BeGreaterThanOrEqualTo(0, $"'{label}' is on the page '{page.Title}'");
            while (Page.Selected > index)
                Press(RemoteKey.Up);
            while (Page.Selected < index)
                Press(RemoteKey.Down);
        }
        else
        {
            for (var i = 0; i < 9; i++)
                Press(RemoteKey.Up);
            for (var i = 0; i < 9 && On != label; i++)
                Press(RemoteKey.Down);
            On.Should().Be(label);
        }

        Press(RemoteKey.Ok);
    }

    private void OpenSettings()
    {
        while (Main.Focus != SetupFocus.Settings)
            Press(RemoteKey.Left);
        Press(RemoteKey.Ok);
    }

    private void Enter(string text, string button = "Connect")
    {
        Page.Typing.Should().BeTrue();
        _setup.Typed(text);
        Choose(button);
    }

    private void RunUntil(string title)
    {
        while (_setup.View is not SetupPage page || page.Title != title)
        {
            _posted.TryTake(out var action, TimeSpan.FromSeconds(20)).Should().BeTrue($"'{title}' was to show by now");
            action!();
        }
    }

    private static FollowedPerson Followed(Guid person, string name, bool inContact = true) =>
        new(person, name, inContact, GlucosePanel.Of(name, null, inContact, DateTimeOffset.UtcNow));

    private void FollowPeople(params string[] names) => _actions.Followed.AddRange(names.Select(n => Charted(Guid.NewGuid(), n)));

    [Fact]
    public void The_remote_goes_over_the_people_and_to_the_chart_of_one_and_back_to_them()
    {
        FollowPeople("Alex", "Sam", "Robin");
        Main.People.Select(p => p.Panel.Name).Should().Equal("Alex", "Sam", "Robin");
        On.Should().Be("Alex");
        Main.Chart.Should().BeNull();

        Press(RemoteKey.Up);
        On.Should().Be("Alex");
        Press(RemoteKey.Down, RemoteKey.Down, RemoteKey.Down, RemoteKey.Right);
        On.Should().Be("Robin");
        Press(RemoteKey.Left);
        On.Should().Be("Settings");
        Press(RemoteKey.Right, RemoteKey.Up, RemoteKey.Ok);

        Main.People.Should().ContainSingle().Which.Panel.Name.Should().Be("Sam");
        On.Should().Be("Settings", "a second press of OK would hide a part of the chart");
        Press(RemoteKey.Back);
        On.Should().Be("Sam");
        _setup.Press(RemoteKey.Back).Should().BeFalse();
    }

    [Fact]
    public void The_remote_stays_on_a_person_and_goes_to_who_takes_their_place()
    {
        FollowPeople("Alex", "Sam", "Robin");
        Press(RemoteKey.Down);

        _actions.Followed.RemoveAt(0);
        On.Should().Be("Sam");
        _actions.Followed.RemoveAt(0);
        (On, Main.People.Count).Should().Be(("Settings", 1), "the only one has the whole screen");
        FollowPeople("Kim");
        Press(RemoteKey.Right);
        On.Should().Be("Robin");
    }

    [Theory]
    [InlineData(0, "Critical, Warning and critical, Sound for critical alerts")]
    [InlineData(1, "Critical, Warning and critical, Sound for critical alerts, Change name, Disconnect, Add a person")]
    [InlineData(2, "Critical, Warning and critical, Sound for critical alerts, Add a person")]
    [InlineData(4, "Critical, Warning and critical, Sound for critical alerts")]
    public void The_settings_have_what_can_be_set_for_so_many_people(int people, string rows)
    {
        FollowPeople([.. new[] { "Alex", "Sam", "Robin", "Kim" }.Take(people)]);

        OpenSettings();

        string.Join(", ", Settings.Select(r => r.Label)).Should().Be(rows);
        On.Should().Be("Warning and critical");
        Main.People.Should().HaveCount(people, "every glucose stays in sight");
    }

    [Fact]
    public void The_page_of_a_person_has_their_settings_and_not_those_of_the_TV()
    {
        FollowPeople("Alex", "Sam");
        Choose("Sam");

        OpenSettings();

        Main.Panel!.Title.Should().Be("Sam");
        Settings.Select(r => r.Label).Should().Equal("Change name", "Disconnect");
    }

    [Fact]
    public void Back_and_Right_close_the_settings()
    {
        FollowPeople("Alex", "Sam");
        OpenSettings();

        Press(RemoteKey.Left);
        On.Should().Be("Warning and critical");
        Press(RemoteKey.Back);
        On.Should().Be("Settings");
        Press(RemoteKey.Ok, RemoteKey.Right);
        On.Should().Be("Alex");
        Main.Panel.Should().BeNull();
    }

    [Fact]
    public void Settings_of_someone_who_goes_do_not_turn_into_those_of_another()
    {
        FollowPeople("Alex", "Sam");
        Choose("Sam");
        OpenSettings();
        Choose("Disconnect");

        _actions.Followed.RemoveAt(1);

        Main.Panel.Should().BeNull();
        Press(RemoteKey.Ok, RemoteKey.Back);
        _actions.Followed.Should().ContainSingle();
    }

    private static FollowedPerson Charted(Guid person, string name)
    {
        var chart = new TreatmentChart { PumpModes = [new ChartSpan(DateTimeOffset.UtcNow, null, "Manual", "")], Profiles = [new ChartSpan(DateTimeOffset.UtcNow, null, "Day", "")] };
        var followed = Followed(person, name);
        return followed with { Panel = followed.Panel with { Chart = chart } };
    }

    private string OnAfter(params RemoteKey[] keys)
    {
        Press(keys);
        return On;
    }

    [Fact]
    public void The_remote_goes_through_the_legend_and_back_to_the_settings()
    {
        FollowPeople("Alex");
        Main.Chart!.Legend.Select(i => i.Name).Should().Equal("Glucose", "Basal", "IOB", "COB", "Bolus", "Carbs", "Pump mode", "Profile");

        OnAfter(RemoteKey.Right).Should().Be("Glucose");
        OnAfter(RemoteKey.Right, RemoteKey.Right, RemoteKey.Right).Should().Be("IOB");
        OnAfter(RemoteKey.Down).Should().Be("Carbs");
        OnAfter(RemoteKey.Down).Should().Be("Profile", "the last line is shorter");
        OnAfter(RemoteKey.Down, RemoteKey.Right).Should().Be("Profile");
        OnAfter(RemoteKey.Up).Should().Be("Bolus");
        OnAfter(RemoteKey.Left, RemoteKey.Left).Should().Be("Settings");
        OnAfter(RemoteKey.Right).Should().Be("COB", "it is where it was last");
        OnAfter(RemoteKey.Back).Should().Be("Settings", "Back leaves the legend before the page");
        _setup.Press(RemoteKey.Back).Should().BeFalse();
    }

    [Fact]
    public void A_part_is_shown_and_hidden_for_one_person_only()
    {
        FollowPeople("Alex", "Sam");
        bool[] Shown() => [.. Main.Chart!.Legend.Take(3).Select(i => i.Shown)];

        Choose("Sam");
        OnAfter(RemoteKey.Right, RemoteKey.Right, RemoteKey.Ok).Should().Be("Basal");
        Shown().Should().Equal(true, false, true);
        Press(RemoteKey.Back, RemoteKey.Back);
        Choose("Alex");

        Shown().Should().Equal(true, true, true);
        OnAfter(RemoteKey.Right).Should().Be("Glucose", "where the remote was belongs to the other chart");
    }

    [Fact]
    public void The_remote_leaves_the_legend_when_the_part_it_is_on_has_no_data_any_more()
    {
        var person = Guid.NewGuid();
        _actions.Followed.Add(Charted(person, "Alex"));
        OnAfter(RemoteKey.Right, RemoteKey.Down, RemoteKey.Down).Should().Be("Pump mode");

        _actions.Followed[0] = Followed(person, "Alex");

        On.Should().Be("Settings");
        Main.Chart.Should().BeEquivalentTo(new SetupChart(person, [], null), "the chart is still asked for");
        OnAfter(RemoteKey.Right).Should().Be("Settings", "there is nothing to go to");
    }

    [Theory]
    [InlineData("alerts.read device.notify treatments.read", "Connected")]
    [InlineData("alerts.read device.notify", "Only the glucose")]
    public void A_TV_connected_before_the_chart_asks_again_and_stays_the_same_person(string granted, string title)
    {
        var link = LinkTo("alex") with { MayAcknowledge = true };
        _actions.Linked.Add(link);
        _actions.Followed.Add(Followed(link.Person, "Alexandra") with { MayChart = false });
        _actions.Linked[0] = link with { Name = "Alexandra" };
        _actions.Answer = $$"""{"access_token":"a","expires_in":3600,"refresh_token":"r","scope":"{{granted}}"}""";
        _actions.Approved.SetResult();

        OnAfter(RemoteKey.Right).Should().Be("Show insulin and carbs");
        Press(RemoteKey.Ok);
        RunUntil(title);

        _actions.AskedToAcknowledge.Should().BeTrue("the TV keeps what it may do");
        _actions.Replaced.Should().ContainSingle().Which.Should().Match<SiteLink>(l => l.Person == link.Person && l.Name == "Alexandra" && l.RefreshToken == "r");
        _actions.Linked.Should().HaveCount(1);
        Choose("OK");
        On.Should().Be("Settings");
    }

    [Fact]
    public void A_TV_whose_link_ended_while_it_asked_again_is_connected_anew()
    {
        var link = LinkTo("alex") with { Name = "Alexandra" };
        _actions.Linked.Add(link);
        _actions.Followed.Add(Followed(link.Person, "Alexandra") with { MayChart = false });
        OnAfter(RemoteKey.Right).Should().Be("Show insulin and carbs");
        Press(RemoteKey.Ok);
        RunUntil("Scan to log in");

        _actions.Linked.Clear();
        _actions.Followed.Clear();
        _actions.Approved.SetResult();
        RunUntil("Connected");

        _actions.Replaced.Should().BeEmpty();
        _actions.Linked.Should().ContainSingle().Which.Name.Should().Be("Alexandra");
        Page.Text.Should().Contain("shows alerts from alex.example.test");
    }

    [Theory]
    [InlineData(AlertSeverity.Warning)]
    [InlineData(AlertSeverity.Critical)]
    public void A_key_that_is_held_changes_no_setting(AlertSeverity from)
    {
        _actions.Settings = _actions.Settings with { From = from };
        FollowPeople("Alex");

        Press(RemoteKey.Ok, RemoteKey.Ok, RemoteKey.Ok);

        Main.Focus.Should().Be(SetupFocus.Panel);
        _actions.Settings.From.Should().Be(from);
    }

    [Fact]
    public void The_chart_of_each_person_is_remembered_apart_and_through_a_new_token_and_a_restart()
    {
        var (alex, sam) = (LinkTo("alex"), LinkTo("sam"));
        var before = new TvStorage(_directory);
        before.Save(alex);
        before.Save(sam);
        before.PartsOf(alex.Person).Should().Contain(ChartPart.Basal).And.NotContain(ChartPart.Profiles);

        before.Switch(alex.Person, ChartPart.Basal);
        before.Switch(alex.Person, ChartPart.Profiles);
        before.Switch(sam.Person, ChartPart.Iob);
        before.Switch(sam.Person, ChartPart.Iob);
        before.Save(alex with { RefreshToken = "refresh-1" });
        var after = new TvStorage(_directory);

        after.PartsOf(alex.Person).Should().Contain(ChartPart.Profiles).And.NotContain(ChartPart.Basal);
        after.PartsOf(sam.Person).Should().Equal(Enum.GetValues<ChartPart>().Where(TreatmentChart.ShowsAtFirst));
    }

    private sealed class Actions : ISetupActions
    {
        public List<FollowedPerson> Followed { get; } = [];
        public List<SiteLink> Linked { get; } = [];
        public bool? AskedToAcknowledge { get; private set; }
        public bool SiteDown { get; set; }
        public bool WasRead { get; set; } = true;
        public bool Saved { get; set; } = true;
        public HttpStatusCode? Registering { get; set; }
        public List<SiteLink> Abandoned { get; } = [];
        public bool AnswersAfterLeaving { get; set; }
        public string Answer { get; set; } = """{"access_token":"a","expires_in":3600,"refresh_token":"r"}""";
        public TaskCompletionSource Approved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<FollowedPerson> People => Followed;
        public AlertScreenSettings Settings { get; set; } = new();
        public bool Follows(Uri address) => Linked.Any(l => l.Address == address);

        public bool HasPhonePage { get; set; }
        public bool SendsToTv { get; set; } = true;
        public PhonePage? OpenPhonePage(Func<string, bool, Task<PhoneAnswer>> answer) => HasPhonePage ? PhonePage.Open(IPAddress.Loopback, answer) : null;

        public Task<SitePairing> StartPairingAsync(Uri address, bool mayAcknowledge, CancellationToken ct)
        {
            AskedToAcknowledge = mayAcknowledge;
            return SitePairing.StartAsync(new HttpClient(new Site(this)), address, mayAcknowledge, DateTimeOffset.UtcNow, ct, (_, stopped) => Task.Delay(0, stopped));
        }

        public async Task<(PairingOutcome Outcome, SiteLink? Link)> WaitForPairingAsync(SitePairing pairing, CancellationToken ct)
        {
            await Approved.Task.WaitAsync(AnswersAfterLeaving ? default : ct);
            return await pairing.WaitAsync(() => DateTimeOffset.UtcNow, AnswersAfterLeaving ? default : ct);
        }

        public void Follow(SiteLink link)
        {
            Linked.Add(link);
            Followed.Add(SetupTests.Followed(link.Person, link.Name));
        }

        public void Rename(Guid person, string name) =>
            Followed[Followed.FindIndex(p => p.Person == person)] = SetupTests.Followed(person, name);

        public void Abandon(SiteLink link) => Abandoned.Add(link);

        public void Disconnect(Guid person) => Followed.RemoveAll(p => p.Person == person);

        public List<SiteLink> Replaced { get; } = [];
        public Dictionary<Guid, HashSet<ChartPart>> Hidden { get; } = [];
        public SiteLink? LinkOf(Guid person) => Linked.FirstOrDefault(l => l.Person == person);
        public void Replace(SiteLink link) => Replaced.Add(link);
        public IReadOnlyCollection<ChartPart> PartsOf(Guid person) => [.. Enum.GetValues<ChartPart>().Except(Hidden.GetValueOrDefault(person, []))];

        public void Switch(Guid person, ChartPart part)
        {
            var hidden = Hidden.TryGetValue(person, out var known) ? known : Hidden[person] = [];
            if (!hidden.Remove(part))
                hidden.Add(part);
        }

        private sealed class Site(Actions actions) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (actions.SiteDown)
                    throw new HttpRequestException("No route to the site");
                var (status, body) = request.RequestUri!.AbsolutePath switch
                {
                    "/api/oauth/register" => (actions.Registering ?? HttpStatusCode.Created, """{"client_id":"client-1"}"""),
                    "/api/oauth/device" => (HttpStatusCode.OK, """
                        {"device_code":"d","user_code":"ABCD-EFGH","verification_uri":"https://alex.example.test/device","expires_in":900,"interval":1}
                        """),
                    "/api/v4/client-devices/capabilities" => (HttpStatusCode.OK, $$"""{"kinds":["companion"{{(actions.SendsToTv ? ",\"tv\"" : "")}}]}"""),
                    _ => (actions.Answer.Contains("error") ? HttpStatusCode.BadRequest : HttpStatusCode.OK, actions.Answer),
                };
                return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }
        }
    }

    [Theory]
    [InlineData("alex.example.test", "https://alex.example.test/")]
    [InlineData("https://alex.example.test/settings?x=1", "https://alex.example.test/")]
    [InlineData("http://192.168.1.5:1612", "http://192.168.1.5:1612/")]
    public void An_approved_code_connects_the_site_at_the_typed_address(string typed, string address)
    {
        Press(RemoteKey.Ok);
        Enter(typed);
        Choose("No, only hide alerts here");
        RunUntil("Scan to log in");
        Page.LogIn!.Code.Should().Be("ABCD-EFGH");
        Page.LogIn.Scan.Should().Be("https://alex.example.test/device");
        _actions.Linked.Should().BeEmpty("nobody approved it yet");

        _actions.Approved.SetResult();
        RunUntil("Connected");

        _actions.Linked.Should().ContainSingle().Which.Address.Should().Be(new Uri(address));
        _actions.AskedToAcknowledge.Should().BeFalse();
        Choose("OK");
        Main.People.Should().ContainSingle().Which.Person.Should().Be(_actions.Linked[0].Person);
    }

    private static readonly HttpClient Phone = new(new HttpClientHandler { AllowAutoRedirect = false });

    /// <summary>Sends the page on the phone while the screen goes on.</summary>
    private HttpResponseMessage SendFromPhone(string address, bool mayAcknowledge = false)
    {
        Dictionary<string, string> fields = new() { ["address"] = address };
        if (mayAcknowledge)
            fields["acknowledge"] = "on";
        var sending = Phone.PostAsync(Page.Scan, new FormUrlEncodedContent(fields));
        while (!sending.IsCompleted)
        {
            if (_posted.TryTake(out var action, TimeSpan.FromMilliseconds(20)))
                action();
        }

        return sending.GetAwaiter().GetResult();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_address_entered_on_a_phone_leads_the_phone_to_the_site_and_connects_the_TV(bool mayAcknowledge)
    {
        _actions.HasPhonePage = true;
        Press(RemoteKey.Ok);
        Page.Title.Should().Be("Scan to connect");

        var answer = SendFromPhone("https://alex.example.test/settings", mayAcknowledge);

        answer.Headers.Location.Should().Be(new Uri("https://alex.example.test/device"));
        RunUntil("Approve on your phone");
        Page.LogIn!.Code.Should().Be("ABCD-EFGH");
        _actions.Approved.SetResult();
        RunUntil("Connected");
        _actions.Linked.Should().ContainSingle().Which.Address.Should().Be(new Uri("https://alex.example.test/"));
        _actions.AskedToAcknowledge.Should().Be(mayAcknowledge);
    }

    [Fact]
    public void A_site_that_cannot_send_alerts_to_a_TV_is_not_followed_and_the_TV_says_why()
    {
        _actions.HasPhonePage = true;
        _actions.SendsToTv = false;
        Press(RemoteKey.Ok);
        SendFromPhone("alex.example.test");
        _actions.Approved.SetResult();

        RunUntil("Not connected");

        Page.Text.Should().Contain("cannot send alerts to a TV yet");
        _actions.Linked.Should().BeEmpty();
    }

    [Fact]
    public void The_phone_says_what_is_wrong_with_an_address_and_can_try_again()
    {
        _actions.HasPhonePage = true;
        _actions.Linked.Add(LinkTo("sam"));
        Press(RemoteKey.Ok);
        string Said(string address) => SendFromPhone(address).Content.ReadAsStringAsync().GetAwaiter().GetResult();

        Said("alex example").Should().Contain("That is not a web address");
        Said("sam.example.test").Should().Contain("already connected");
        _actions.SiteDown = true;
        Said("alex.example.test").Should().Contain("Could not connect to alex.example.test");
        _actions.SiteDown = false;
        _actions.Registering = HttpStatusCode.TooManyRequests;
        Said("alex.example.test").Should().Contain("too many tries");
        Page.Title.Should().Be("Scan to connect");

        _actions.Registering = null;
        SendFromPhone("alex.example.test").StatusCode.Should().Be(HttpStatusCode.SeeOther);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_page_for_the_phone_is_gone_when_the_TV_no_longer_shows_it(bool entersHere)
    {
        _actions.HasPhonePage = true;
        Press(RemoteKey.Ok);
        var address = Page.Scan;

        Press(entersHere ? RemoteKey.Ok : RemoteKey.Back);

        if (entersHere)
            Page.Title.Should().Be("Nocturne address");
        else
            On.Should().Be("Connect to Nocturne");
        await FluentActions.Awaiting(() => Phone.GetAsync(address)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task A_code_that_nobody_used_stops_working()
    {
        _actions.HasPhonePage = true;
        var setup = new SetupScreen(_actions, _posted.Add, scanFor: TimeSpan.FromMilliseconds(50));
        setup.Press(RemoteKey.Ok);
        var address = ((SetupPage)setup.View).Scan;

        _posted.TryTake(out var expire, TimeSpan.FromSeconds(20)).Should().BeTrue();
        expire!();

        ((SetupPage)setup.View).Title.Should().Be("Not connected");
        await FluentActions.Awaiting(() => Phone.GetAsync(address)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public void Acknowledging_is_asked_for_only_when_chosen_and_is_not_the_first_choice()
    {
        Press(RemoteKey.Ok);
        Enter("alex.example.test");
        Page.Rows[Page.Selected].Label.Should().Be("No, only hide alerts here");

        Choose("Yes, allow it");
        RunUntil("Scan to log in");

        _actions.AskedToAcknowledge.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("alex example")]
    [InlineData("ftp://alex.example.test")]
    public void Text_that_is_no_web_address_is_asked_for_again_with_what_was_typed(string typed)
    {
        Press(RemoteKey.Ok);

        Enter(typed);

        Page.Should().BeEquivalentTo(new { Title = "Nocturne address", Field = typed });
        Page.Text.Should().StartWith("That is not a web address");
    }

    [Fact]
    public void Closing_the_keyboard_goes_on_to_the_button_and_the_address_can_still_be_changed()
    {
        Press(RemoteKey.Ok);
        Page.Should().BeEquivalentTo(new { Typing = true, Selected = SetupScreen.OnField });

        _setup.Typed("alex.exmple.test");
        Page.Should().BeEquivalentTo(new { Typing = false, Field = "alex.exmple.test", Selected = 0 });
        Page.Rows[0].Label.Should().Be("Connect");

        _setup.Press(RemoteKey.Up);
        Page.Selected.Should().Be(SetupScreen.OnField);
        _setup.Press(RemoteKey.Ok);
        Page.Should().BeEquivalentTo(new { Typing = true, Field = "alex.exmple.test" });

        Enter("alex.example.test");
        Page.Title.Should().Be("Acknowledge from this TV?");
    }

    [Fact]
    public void A_site_that_does_not_answer_brings_the_address_back()
    {
        _actions.SiteDown = true;
        Press(RemoteKey.Ok);
        Enter("alex.example.test");
        Choose("No, only hide alerts here");

        RunUntil("Nocturne address");

        Page.Field.Should().Be("alex.example.test");
        Page.Text.Should().StartWith("Could not connect to alex.example.test");
    }

    [Fact]
    public void A_site_that_was_asked_too_often_says_to_wait()
    {
        _actions.Registering = HttpStatusCode.TooManyRequests;
        Press(RemoteKey.Ok);
        Enter("alex.example.test");
        Choose("No, only hide alerts here");

        RunUntil("Not connected");

        Page.Text.Should().StartWith("There were too many tries");
    }

    [Fact]
    public void An_approval_by_someone_who_may_not_see_alerts_connects_nothing_and_says_why()
    {
        _actions.Answer = """{"access_token":"a","expires_in":3600,"refresh_token":"r","scope":"glucose.read device.notify"}""";
        Press(RemoteKey.Ok);
        Enter("alex.example.test");
        Choose("No, only hide alerts here");
        _actions.Approved.SetResult();

        RunUntil("Not connected");

        Page.Text.Should().StartWith("The person who approved this TV may not see alerts");
        _actions.Linked.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://alex.example.test/oauth/device?user_code=ABCD-EFGH", true)]
    [InlineData("http://192.168.1.5:1612/oauth/device?user_code=ABCD-EFGH", true)]
    [InlineData("tel:+15550100", false)]
    [InlineData("/oauth/device", false)]
    [InlineData("", false)]
    public void Only_a_web_address_is_shown_to_scan(string address, bool shown) =>
        new PairingCode("ABCD-EFGH", "", address, DateTimeOffset.UtcNow).ToScan.Should().Be(shown ? address : null);

    // Each of the accented letters is six characters in the QR code.
    [Theory]
    [InlineData('a', 300)]
    [InlineData('\u00E9', 100)]
    public void An_address_too_long_to_scan_from_the_screen_is_left_out(char letter, int times) =>
        new PairingCode("ABCD-EFGH", "", "https://alex.example.test/" + new string(letter, times), DateTimeOffset.UtcNow).ToScan.Should().BeNull();

    [Fact]
    public void A_QR_code_has_a_light_border_and_its_three_corner_marks()
    {
        var code = QrCode.Of("https://alex.example.test/oauth/device?user_code=ABCD-EFGH");

        code.Bars.Should().OnlyContain(b => b.X >= 4 && b.Y >= 4 && b.X + b.Width <= code.Side - 4 && b.Y < code.Side - 4);
        code.Bars.Should().Contain((4, 4, 7)).And.Contain((code.Side - 11, 4, 7)).And.Contain((4, code.Side - 5, 7));
    }

    [Fact]
    public void A_refused_code_connects_nothing()
    {
        _actions.Answer = """{"error":"access_denied"}""";
        Press(RemoteKey.Ok);
        Enter("alex.example.test");
        Choose("No, only hide alerts here");
        _actions.Approved.SetResult();

        RunUntil("Not connected");

        _actions.Linked.Should().BeEmpty();
    }

    [Fact]
    public void Leaving_the_code_page_stops_the_pairing()
    {
        Press(RemoteKey.Ok);
        Enter("alex.example.test");
        Choose("No, only hide alerts here");
        RunUntil("Scan to log in");

        _setup.Press(RemoteKey.Back).Should().BeTrue();
        _actions.Approved.SetResult();

        _posted.TryTake(out var late, TimeSpan.FromMilliseconds(300));
        late?.Invoke();
        On.Should().Be("Connect to Nocturne");
        _actions.Linked.Should().BeEmpty();
        _actions.Abandoned.Should().BeEmpty("it asked the site for nothing any more");
    }

    [Fact]
    public void A_link_that_comes_after_someone_left_the_page_is_ended()
    {
        _actions.AnswersAfterLeaving = true;
        Press(RemoteKey.Ok);
        Enter("alex.example.test");
        Choose("No, only hide alerts here");
        RunUntil("Scan to log in");

        _setup.Press(RemoteKey.Back);
        _actions.Approved.SetResult();
        _posted.TryTake(out var late, TimeSpan.FromSeconds(20)).Should().BeTrue();
        late!();

        _actions.Abandoned.Should().ContainSingle().Which.RefreshToken.Should().Be("r");
        _actions.Linked.Should().BeEmpty();
        On.Should().Be("Connect to Nocturne");
    }

    [Fact]
    public void What_could_not_be_stored_is_said_and_stored_later()
    {
        var storage = new TvStorage(_directory);
        var link = LinkTo("alex");
        var blocked = Path.Combine(_directory, "tv.json.new");
        Directory.CreateDirectory(blocked);

        storage.Save(link);

        storage.Saved.Should().BeFalse();
        storage.Links.Should().Equal(link);
        _actions.Saved = storage.Saved;
        Main.Notice.Should().StartWith("This TV could not store its connections");

        Directory.Delete(blocked);
        storage.SaveAgain();
        storage.Saved.Should().BeTrue();
        new TvStorage(_directory).Links.Should().Equal(link);
    }

    [Fact]
    public void A_person_can_be_renamed_and_disconnecting_asks_first()
    {
        _actions.Follow(LinkTo("alex"));
        OpenSettings();
        Choose("Change name");
        Enter("  Alex B  ", "Save");
        (On, Settings[3].Value).Should().Be(("Change name", "Alex B"), "the settings are as they were");

        Choose("Disconnect");
        Main.Panel.Should().BeEquivalentTo(new { Title = "Disconnect Alex B?", IsQuestion = true });
        On.Should().Be("Cancel");
        Press(RemoteKey.Ok);
        (On, _actions.Followed.Count).Should().Be(("Disconnect", 1));

        Press(RemoteKey.Ok, RemoteKey.Back);
        On.Should().Be("Disconnect");
        Press(RemoteKey.Ok);
        Choose("Disconnect");
        _actions.Followed.Should().BeEmpty();
        On.Should().Be("Connect to Nocturne");
        Main.Panel.Should().BeNull();
    }

    [Fact]
    public void Another_person_is_added_from_the_settings_and_has_the_remote_then()
    {
        FollowPeople("Sam");
        OpenSettings();
        Choose("Add a person");
        Press(RemoteKey.Back);
        On.Should().Be("Add a person");

        Press(RemoteKey.Ok);
        Enter("alex.example.test");
        Choose("No, only hide alerts here");
        _actions.Approved.SetResult();
        RunUntil("Connected");
        Choose("OK");

        Main.Focused.Should().Be(_actions.Linked[0].Person);
        Main.Panel.Should().BeNull();
    }

    [Theory]
    [InlineData("glucose.read alerts.read device.notify", true)]
    [InlineData("glucose.read alerts.read alerts.readwrite device.notify", false)]
    public void A_TV_that_was_to_acknowledge_but_may_not_says_so(string scope, bool said)
    {
        _actions.Answer = $$"""{"access_token":"a","expires_in":3600,"refresh_token":"r","scope":"{{scope}}"}""";
        Press(RemoteKey.Ok);
        Enter("alex.example.test");
        Choose("Yes, allow it");
        RunUntil("Scan to log in");
        _actions.Approved.SetResult();
        RunUntil("Connected");

        Page.Text!.Contains("cannot acknowledge").Should().Be(said);
    }

    [Fact]
    public void The_settings_of_the_TV_change_in_place_and_a_silent_TV_says_so()
    {
        bool[] Ons() => [.. Settings.Take(3).Select(r => r.On)];
        Main.SoundOff.Should().BeFalse();
        OpenSettings();
        Ons().Should().Equal(false, true, true);

        Choose("Critical");
        Choose("Sound for critical alerts");

        Ons().Should().Equal(true, false, false);
        On.Should().Be("Sound for critical alerts");
        _actions.Settings.Should().Be(new AlertScreenSettings(AlertSeverity.Critical, Sound: false));
        Main.SoundOff.Should().BeTrue();
        Press(RemoteKey.Back);
        _setup.Press(RemoteKey.Back).Should().BeFalse();
    }

    [Fact]
    public void What_is_stored_is_there_after_a_restart_and_a_removed_link_is_nowhere_in_the_file()
    {
        var before = new TvStorage(_directory);
        var alex = LinkTo("alex") with { MayAcknowledge = true };
        var sam = LinkTo("sam") with { RefreshToken = "secret-of-sam" };
        before.Save(alex);
        before.Save(sam);
        before.Save(alex with { RefreshToken = "refresh-1" });
        before.Links.Select(l => l.Person).Should().Equal(alex.Person, sam.Person);
        before.Settings = new AlertScreenSettings(AlertSeverity.Critical, Sound: false);
        before.Remove(sam.Person);

        var after = new TvStorage(_directory);

        after.Links.Should().Equal(alex with { RefreshToken = "refresh-1" });
        after.Settings.Should().Be(before.Settings);
        Directory.GetFiles(_directory).Should().ContainSingle()
            .Which.Should().Match(f => !File.ReadAllText(f).Contains("secret-of-sam"));
    }

    [Fact]
    public void Everything_read_from_JSON_can_be_read_by_the_NET_of_the_TV()
    {
        var types = typeof(TvStorage).Assembly.GetTypes().Where(t => t.IsClass && t.GetInterface("IReadFromJson") is not null).ToList();

        types.Should().HaveCountGreaterThan(5);
        types.Should().OnlyContain(t => t.GetConstructor(Type.EmptyTypes) != null)
            .And.OnlyContain(t => t.GetProperties().All(p => p.SetMethod != null && p.SetMethod.IsPublic));
        typeof(TvStorage).Assembly.GetReferencedAssemblies().Single(a => a.Name == "System.Text.Json").Version
            .Should().Be(new Version(4, 0, 1, 0), "a TV of 2022 can have that one, and refuses code that asks for a newer one");
    }

    [Fact]
    public void A_file_that_cannot_be_read_starts_over()
    {
        File.WriteAllText(Path.Combine(_directory, "tv.json"), "{ half a fi");

        new TvStorage(_directory).Links.Should().BeEmpty();
    }

    [Fact]
    public void Storage_that_fails_at_the_start_is_read_later_and_nothing_is_changed_before()
    {
        var alex = LinkTo("alex");
        var settings = new AlertScreenSettings(AlertSeverity.Critical, Sound: false);
        new TvStorage(_directory) { Settings = settings }.Save(alex);
        var file = Path.Combine(_directory, "tv.json");
        File.Move(file, file + ".kept");
        Directory.CreateDirectory(file);

        var storage = new TvStorage(_directory);

        storage.WasRead.Should().BeFalse();
        storage.Save(LinkTo("sam"));
        storage.Settings = new AlertScreenSettings();
        storage.SaveAgain();
        storage.WasRead.Should().BeFalse();
        storage.Links.Should().BeEmpty();

        Directory.Delete(file);
        File.Move(file + ".kept", file);
        storage.SaveAgain();

        storage.WasRead.Should().BeTrue();
        storage.Links.Should().Equal(alex);
        storage.Settings.Should().Be(settings);
        new TvStorage(_directory).Links.Should().Equal(alex);
    }

    [Fact]
    public void Nothing_can_be_chosen_until_the_storage_was_read()
    {
        _actions.WasRead = false;

        Main.Should().BeEquivalentTo(new { Focus = SetupFocus.None, CanSet = false });
        Main.Start!.Text.Should().StartWith("It cannot read its connections");
        _setup.Press(RemoteKey.Down);
        _setup.Press(RemoteKey.Ok).Should().BeTrue();
        _setup.Press(RemoteKey.Back).Should().BeFalse();

        _actions.WasRead = true;
        On.Should().Be("Connect to Nocturne");
    }

    [Fact]
    public void Hidden_alerts_are_kept_with_the_link_and_go_with_it()
    {
        var (alex, sam) = (LinkTo("alex"), LinkTo("sam"));
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var before = new TvStorage(_directory);
        before.Save(alex);
        before.Save(sam);
        before.KeepHidden(alex.Person, [first, second]);
        before.KeepHidden(sam.Person, [first]);
        before.KeepHidden(Guid.NewGuid(), [first]);
        before.Save(alex with { RefreshToken = "refresh-1" });

        var after = new TvStorage(_directory);
        after.HiddenOf(alex.Person).Should().BeEquivalentTo([first, second], "a renewed token changes nothing about them");
        after.HiddenOf(sam.Person).Should().Equal(first);
        after.KeepHidden(alex.Person, [second]);
        after.Remove(sam.Person);

        var last = new TvStorage(_directory);
        last.HiddenOf(alex.Person).Should().Equal(second);
        last.HiddenOf(sam.Person).Should().BeEmpty();
        File.ReadAllText(Path.Combine(_directory, "tv.json")).Should().NotContain(first.ToString());
    }

    [Fact]
    public async Task A_link_forgotten_during_a_renewal_is_not_stored_again()
    {
        var storage = new TvStorage(_directory);
        var link = LinkTo("alex");
        storage.Save(link);
        var site = new SlowSite();
        var client = new SiteClient(new HttpClient(site), link, storage, () => DateTimeOffset.UtcNow);

        var renewal = client.AccessTokenAsync(CancellationToken.None);
        await site.Asked.Task;
        var forgetting = client.ForgetAsync();
        site.Answer.SetResult();
        await Task.WhenAll(renewal, forgetting);

        storage.Links.Should().BeEmpty();
        site.Revoked.Should().Contain("refresh-1", "the token the site gave last is the one to end");
        await client.Invoking(c => c.AccessTokenAsync(CancellationToken.None)).Should().ThrowAsync<SiteLinkEndedException>();
    }

    private sealed class SlowSite : HttpMessageHandler
    {
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Revoked { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/api/oauth/revoke")
            {
                Revoked = await request.Content!.ReadAsStringAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (request.RequestUri.AbsolutePath != "/api/oauth/token")
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            Asked.SetResult();
            await Answer.Task;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"access_token":"a","expires_in":3600,"refresh_token":"refresh-1"}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}
