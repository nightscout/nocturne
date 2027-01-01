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

    private void Choose(string label)
    {
        var rows = _setup.View.Rows;
        var index = rows.ToList().FindIndex(r => r.Label == label);
        index.Should().BeGreaterThanOrEqualTo(0, $"'{label}' is on the page '{_setup.View.Title}'");
        while (_setup.View.Selected > index)
            _setup.Press(RemoteKey.Up);
        while (_setup.View.Selected < index)
            _setup.Press(RemoteKey.Down);
        _setup.Press(RemoteKey.Ok).Should().BeTrue();
    }

    private void Enter(string text, string button = "Connect")
    {
        _setup.View.Typing.Should().BeTrue();
        _setup.Typed(text);
        Choose(button);
    }

    private void RunUntil(string title)
    {
        while (_setup.View.Title != title)
        {
            _posted.TryTake(out var action, TimeSpan.FromSeconds(20)).Should().BeTrue($"'{title}' was to show by now");
            action!();
        }
    }

    private static FollowedPerson Followed(Guid person, string name, bool inContact = true) =>
        new(person, name, inContact, GlucosePanel.Of(name, null, inContact, DateTimeOffset.UtcNow));

    [Theory]
    [InlineData(true, "Connected")]
    [InlineData(false, "No connection")]
    public void A_person_is_listed_with_whether_their_site_answers(bool inContact, string shown)
    {
        _actions.Followed.Add(Followed(Guid.NewGuid(), "Alex", inContact));

        _setup.View.Rows.Should().Contain(r => r.Label == "Alex" && r.Value == shown);
    }

    [Fact]
    public void Everyone_has_their_glucose_beside_the_rows_and_the_page_of_a_person_only_theirs()
    {
        IEnumerable<string?> Shown() => _setup.View.Panels.Select(p => p.Name);
        Shown().Should().BeEmpty();
        _actions.Followed.Add(Followed(Guid.NewGuid(), "Alex"));
        _actions.Followed.Add(Followed(Guid.NewGuid(), "Sam"));

        Shown().Should().Equal("Alex", "Sam");

        Choose("Sam");
        Shown().Should().Equal("Sam");
        Choose("Change name");
        Shown().Should().BeEmpty("the keyboard needs the room");
    }

    private static FollowedPerson Charted(Guid person, string name)
    {
        var chart = new TreatmentChart { PumpModes = [new ChartSpan(DateTimeOffset.UtcNow, null, "Manual", "")], Profiles = [new ChartSpan(DateTimeOffset.UtcNow, null, "Day", "")] };
        var followed = Followed(person, name);
        return followed with { Panel = followed.Panel with { Chart = chart } };
    }

    private ChartPart? Press(params RemoteKey[] keys)
    {
        foreach (var key in keys)
            _setup.Press(key).Should().BeTrue();
        return _setup.View.Chart!.Selected;
    }

    [Fact]
    public void The_remote_goes_through_the_legend_and_back_to_the_rows()
    {
        _actions.Followed.Add(Charted(Guid.NewGuid(), "Alex"));
        _setup.View.Chart!.Legend.Select(i => i.Name).Should()
            .Equal("Glucose", "Basal", "IOB", "COB", "Bolus", "Carbs", "Pump mode", "Profile");

        Press(RemoteKey.Right).Should().Be(ChartPart.Glucose);
        Press(RemoteKey.Right, RemoteKey.Right).Should().Be(ChartPart.Iob);
        Press(RemoteKey.Down).Should().Be(ChartPart.Profiles, "the last line is shorter");
        Press(RemoteKey.Down, RemoteKey.Right).Should().Be(ChartPart.Profiles);
        Press(RemoteKey.Up).Should().Be(ChartPart.Basal);
        Press(RemoteKey.Left, RemoteKey.Left).Should().BeNull();
        Press(RemoteKey.Right, RemoteKey.Back).Should().BeNull("Back leaves the legend before the page");
        _setup.View.Selected.Should().Be(0);
        _setup.Press(RemoteKey.Back).Should().BeFalse();
    }

    [Fact]
    public void A_part_is_shown_and_hidden_for_one_person_only()
    {
        _actions.Followed.Add(Charted(Guid.NewGuid(), "Alex"));
        _actions.Followed.Add(Charted(Guid.NewGuid(), "Sam"));
        bool[] Shown() => [.. _setup.View.Chart!.Legend.Take(3).Select(i => i.Shown)];
        _setup.View.Chart.Should().BeNull("the chart of two people has no legend");

        Choose("Sam");
        Press(RemoteKey.Right, RemoteKey.Right, RemoteKey.Ok).Should().Be(ChartPart.Basal);
        Shown().Should().Equal(true, false, true);
        Press(RemoteKey.Back).Should().BeNull();
        _setup.Press(RemoteKey.Back);
        Choose("Alex");

        Shown().Should().Equal(true, true, true);
    }

    [Fact]
    public void The_remote_is_back_on_the_rows_when_the_part_it_is_on_has_no_data_any_more()
    {
        var person = Guid.NewGuid();
        _actions.Followed.Add(Charted(person, "Alex"));
        Press(RemoteKey.Right, RemoteKey.Down).Should().Be(ChartPart.PumpModes);

        _actions.Followed[0] = Followed(person, "Alex");

        _setup.View.Chart.Should().BeEquivalentTo(new SetupChart(person, [], null), "the chart is still asked for");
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

        Choose("Alexandra");
        Choose("Show insulin and carbs");
        RunUntil(title);

        _actions.AskedToAcknowledge.Should().BeTrue("the TV keeps what it may do");
        _actions.Replaced.Should().ContainSingle().Which.Should().Match<SiteLink>(l => l.Person == link.Person && l.Name == "Alexandra" && l.RefreshToken == "r");
        _actions.Linked.Should().HaveCount(1);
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
        Choose("Connect to Nocturne");
        Enter(typed);
        Choose("No, only hide alerts here");
        RunUntil("Scan to log in");
        _setup.View.LogIn!.Code.Should().Be("ABCD-EFGH");
        _setup.View.LogIn.Scan.Should().Be("https://alex.example.test/device");
        _actions.Linked.Should().BeEmpty("nobody approved it yet");

        _actions.Approved.SetResult();
        RunUntil("Connected");

        _actions.Linked.Should().ContainSingle().Which.Address.Should().Be(new Uri(address));
        _actions.AskedToAcknowledge.Should().BeFalse();
        Choose("OK");
        _setup.View.Rows.Should().Contain(r => r.Label == _actions.Linked[0].Name && r.Value == "Connected");
    }

    [Fact]
    public void Acknowledging_is_asked_for_only_when_chosen_and_is_not_the_first_choice()
    {
        Choose("Connect to Nocturne");
        Enter("alex.example.test");
        _setup.View.Rows[_setup.View.Selected].Label.Should().Be("No, only hide alerts here");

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
        Choose("Connect to Nocturne");

        Enter(typed);

        _setup.View.Should().BeEquivalentTo(new { Title = "Nocturne address", Field = typed });
        _setup.View.Text.Should().StartWith("That is not a web address");
    }

    [Fact]
    public void Closing_the_keyboard_goes_on_to_the_button_and_the_address_can_still_be_changed()
    {
        Choose("Connect to Nocturne");
        _setup.View.Should().BeEquivalentTo(new { Typing = true, Selected = SetupScreen.OnField });

        _setup.Typed("alex.exmple.test");
        _setup.View.Should().BeEquivalentTo(new { Typing = false, Field = "alex.exmple.test", Selected = 0 });
        _setup.View.Rows[0].Label.Should().Be("Connect");

        _setup.Press(RemoteKey.Up);
        _setup.View.Selected.Should().Be(SetupScreen.OnField);
        _setup.Press(RemoteKey.Ok);
        _setup.View.Should().BeEquivalentTo(new { Typing = true, Field = "alex.exmple.test" });

        Enter("alex.example.test");
        _setup.View.Title.Should().Be("Acknowledge from this TV?");
    }

    [Fact]
    public void A_site_that_does_not_answer_brings_the_address_back()
    {
        _actions.SiteDown = true;
        Choose("Connect to Nocturne");
        Enter("alex.example.test");
        Choose("No, only hide alerts here");

        RunUntil("Nocturne address");

        _setup.View.Field.Should().Be("alex.example.test");
        _setup.View.Text.Should().StartWith("Could not connect to alex.example.test");
    }

    [Fact]
    public void A_site_that_was_asked_too_often_says_to_wait()
    {
        _actions.Registering = HttpStatusCode.TooManyRequests;
        Choose("Connect to Nocturne");
        Enter("alex.example.test");
        Choose("No, only hide alerts here");

        RunUntil("Not connected");

        _setup.View.Text.Should().StartWith("There were too many tries");
    }

    [Fact]
    public void An_approval_by_someone_who_may_not_see_alerts_connects_nothing_and_says_why()
    {
        _actions.Answer = """{"access_token":"a","expires_in":3600,"refresh_token":"r","scope":"glucose.read device.notify"}""";
        Choose("Connect to Nocturne");
        Enter("alex.example.test");
        Choose("No, only hide alerts here");
        _actions.Approved.SetResult();

        RunUntil("Not connected");

        _setup.View.Text.Should().StartWith("The person who approved this TV may not see alerts");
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
        Choose("Connect to Nocturne");
        Enter("alex.example.test");
        Choose("No, only hide alerts here");
        _actions.Approved.SetResult();

        RunUntil("Not connected");

        _actions.Linked.Should().BeEmpty();
    }

    [Fact]
    public void Leaving_the_code_page_stops_the_pairing()
    {
        Choose("Connect to Nocturne");
        Enter("alex.example.test");
        Choose("No, only hide alerts here");
        RunUntil("Scan to log in");

        _setup.Press(RemoteKey.Back).Should().BeTrue();
        _actions.Approved.SetResult();

        _posted.TryTake(out var late, TimeSpan.FromMilliseconds(300));
        late?.Invoke();
        _setup.View.Title.Should().Be("Nocturne");
        _actions.Linked.Should().BeEmpty();
        _actions.Abandoned.Should().BeEmpty("it asked the site for nothing any more");
    }

    [Fact]
    public void A_link_that_comes_after_someone_left_the_page_is_ended()
    {
        _actions.AnswersAfterLeaving = true;
        Choose("Connect to Nocturne");
        Enter("alex.example.test");
        Choose("No, only hide alerts here");
        RunUntil("Scan to log in");

        _setup.Press(RemoteKey.Back);
        _actions.Approved.SetResult();
        _posted.TryTake(out var late, TimeSpan.FromSeconds(20)).Should().BeTrue();
        late!();

        _actions.Abandoned.Should().ContainSingle().Which.RefreshToken.Should().Be("r");
        _actions.Linked.Should().BeEmpty();
        _setup.View.Title.Should().Be("Nocturne");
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
        _setup.View.Text.Should().StartWith("This TV could not store its connections");

        Directory.Delete(blocked);
        storage.SaveAgain();
        storage.Saved.Should().BeTrue();
        new TvStorage(_directory).Links.Should().Equal(link);
    }

    [Fact]
    public void A_person_can_be_renamed_and_disconnecting_asks_first()
    {
        _actions.Follow(LinkTo("alex"));
        Choose("alex");
        Choose("Change name");
        Enter("  Alex B  ", "Save");
        _setup.View.Title.Should().Be("Alex B");

        Choose("Disconnect");
        _setup.Press(RemoteKey.Ok);
        _actions.Followed.Should().ContainSingle("Cancel is selected first");

        Choose("Disconnect");
        Choose("Disconnect");
        _actions.Followed.Should().BeEmpty();
        _setup.View.Title.Should().Be("Nocturne");
    }

    [Theory]
    [InlineData("glucose.read alerts.read device.notify", true)]
    [InlineData("glucose.read alerts.read alerts.readwrite device.notify", false)]
    public void A_TV_that_was_to_acknowledge_but_may_not_says_so(string scope, bool said)
    {
        _actions.Answer = $$"""{"access_token":"a","expires_in":3600,"refresh_token":"r","scope":"{{scope}}"}""";
        Choose("Connect to Nocturne");
        Enter("alex.example.test");
        Choose("Yes, allow it");
        RunUntil("Scan to log in");
        _actions.Approved.SetResult();
        RunUntil("Connected");

        _setup.View.Text!.Contains("cannot acknowledge").Should().Be(said);
    }

    [Fact]
    public void A_fifth_person_cannot_be_added()
    {
        foreach (var name in new[] { "a", "b", "c", "d" })
            _actions.Follow(LinkTo(name));

        _setup.View.Rows.Select(r => r.Label).Should().NotContain("Add a person").And.Contain("a").And.Contain("d");
    }

    [Fact]
    public void Settings_change_in_place_and_Back_on_the_first_page_leaves_the_app()
    {
        Choose("Sound for critical alerts");
        Choose("Alerts to show");

        _actions.Settings.Should().Be(new AlertScreenSettings(AlertSeverity.Critical, Sound: false));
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

        _setup.View.Text.Should().StartWith("This TV cannot read its connections");
        _setup.View.Rows.Should().BeEmpty();
        _setup.Press(RemoteKey.Down);
        _setup.Press(RemoteKey.Ok).Should().BeTrue();
        _setup.Press(RemoteKey.Back).Should().BeFalse();

        _actions.WasRead = true;
        _setup.View.Rows.Should().Contain(r => r.Label == "Connect to Nocturne");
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
