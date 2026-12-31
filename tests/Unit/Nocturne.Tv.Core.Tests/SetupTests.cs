using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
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

    private void RunUntil(string title)
    {
        while (_setup.View.Title != title)
        {
            _posted.TryTake(out var action, TimeSpan.FromSeconds(20)).Should().BeTrue($"'{title}' was to show by now");
            action!();
        }
    }

    private sealed class Actions : ISetupActions
    {
        public List<FollowedPerson> Followed { get; } = [];
        public List<SiteLink> Linked { get; } = [];
        public bool? AskedToAcknowledge { get; private set; }
        public bool SiteDown { get; set; }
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
            return SitePairing.StartAsync(new HttpClient(new Site(this)), address, mayAcknowledge, DateTimeOffset.UtcNow, ct, (_, _) => Task.CompletedTask);
        }

        public async Task<(PairingOutcome Outcome, SiteLink? Link)> WaitForPairingAsync(SitePairing pairing, CancellationToken ct)
        {
            await Approved.Task.WaitAsync(AnswersAfterLeaving ? default : ct);
            return await pairing.WaitAsync(() => DateTimeOffset.UtcNow, AnswersAfterLeaving ? default : ct);
        }

        public void Follow(SiteLink link)
        {
            Linked.Add(link);
            Followed.Add(new FollowedPerson(link.Person, link.Name, true));
        }

        public void Rename(Guid person, string name) =>
            Followed[Followed.FindIndex(p => p.Person == person)] = new FollowedPerson(person, name, true);

        public void Abandon(SiteLink link) => Abandoned.Add(link);

        public void Disconnect(Guid person) => Followed.RemoveAll(p => p.Person == person);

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
        _setup.Enter(typed);
        Choose("No, only hide alerts here");
        RunUntil("Approve this TV");
        _setup.View.Code.Should().Be("ABCD-EFGH");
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
        _setup.Enter("alex.example.test");
        _setup.View.Rows[_setup.View.Selected].Label.Should().Be("No, only hide alerts here");

        Choose("Yes, allow it");
        RunUntil("Approve this TV");

        _actions.AskedToAcknowledge.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("alex example")]
    [InlineData("ftp://alex.example.test")]
    public void Text_that_is_no_web_address_is_asked_for_again_with_what_was_typed(string typed)
    {
        Choose("Connect to Nocturne");

        _setup.Enter(typed);

        _setup.View.Should().BeEquivalentTo(new { Title = "Nocturne address", Field = typed });
        _setup.View.Text.Should().StartWith("That is not a web address");
    }

    [Fact]
    public void A_site_that_does_not_answer_brings_the_address_back()
    {
        _actions.SiteDown = true;
        Choose("Connect to Nocturne");
        _setup.Enter("alex.example.test");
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
        _setup.Enter("alex.example.test");
        Choose("No, only hide alerts here");

        RunUntil("Not connected");

        _setup.View.Text.Should().StartWith("There were too many tries");
    }

    [Fact]
    public void An_approval_by_someone_who_may_not_see_alerts_connects_nothing_and_says_why()
    {
        _actions.Answer = """{"access_token":"a","expires_in":3600,"refresh_token":"r","scope":"glucose.read device.notify"}""";
        Choose("Connect to Nocturne");
        _setup.Enter("alex.example.test");
        Choose("No, only hide alerts here");
        _actions.Approved.SetResult();

        RunUntil("Not connected");

        _setup.View.Text.Should().StartWith("The person who approved this TV may not see alerts");
        _actions.Linked.Should().BeEmpty();
    }

    [Fact]
    public void A_refused_code_connects_nothing()
    {
        _actions.Answer = """{"error":"access_denied"}""";
        Choose("Connect to Nocturne");
        _setup.Enter("alex.example.test");
        Choose("No, only hide alerts here");
        _actions.Approved.SetResult();

        RunUntil("Not connected");

        _actions.Linked.Should().BeEmpty();
    }

    [Fact]
    public void Leaving_the_code_page_stops_the_pairing()
    {
        Choose("Connect to Nocturne");
        _setup.Enter("alex.example.test");
        Choose("No, only hide alerts here");
        RunUntil("Approve this TV");

        _setup.Press(RemoteKey.Back).Should().BeTrue();
        _actions.Approved.SetResult();

        _posted.TryTake(out var late, TimeSpan.FromMilliseconds(300));
        late?.Invoke();
        _setup.View.Title.Should().Be("Nocturne");
        _actions.Linked.Should().BeEmpty();
    }

    [Fact]
    public void A_link_that_comes_after_someone_left_the_page_is_ended()
    {
        _actions.AnswersAfterLeaving = true;
        Choose("Connect to Nocturne");
        _setup.Enter("alex.example.test");
        Choose("No, only hide alerts here");
        RunUntil("Approve this TV");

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
        _setup.View.Text.Should().StartWith("This TV could not read or store its connections");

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
        _setup.Enter("  Alex B  ");
        _setup.View.Title.Should().Be("Alex B");

        Choose("Disconnect");
        _setup.Press(RemoteKey.Ok);
        _actions.Followed.Should().ContainSingle("Cancel is selected first");

        Choose("Disconnect");
        Choose("Disconnect");
        _actions.Followed.Should().BeEmpty();
        _setup.View.Title.Should().Be("Nocturne");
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
    public void Storage_that_fails_at_the_start_is_read_later_and_loses_no_link()
    {
        var (alex, sam) = (LinkTo("alex"), LinkTo("sam"));
        new TvStorage(_directory).Save(alex);
        var file = Path.Combine(_directory, "tv.json");
        File.Move(file, file + ".kept");
        Directory.CreateDirectory(file);

        var storage = new TvStorage(_directory);

        (storage.WasRead, storage.Saved).Should().Be((false, false));
        storage.Save(sam);
        storage.Links.Should().Equal(sam);
        storage.Saved.Should().BeFalse();

        Directory.Delete(file);
        File.Move(file + ".kept", file);
        storage.SaveAgain();

        (storage.WasRead, storage.Saved).Should().Be((true, true));
        storage.Links.Should().Equal(alex, sam);
        new TvStorage(_directory).Links.Should().Equal(alex, sam);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_site_connected_again_before_the_storage_can_be_read_has_one_link(bool disconnected)
    {
        var (old, sam) = (LinkTo("alex"), LinkTo("sam"));
        var again = LinkTo("alex");
        var before = new TvStorage(_directory);
        before.Save(old);
        before.Save(sam);
        var storage = ReadLater(late =>
        {
            late.Save(again);
            if (disconnected)
                late.Remove(again.Person);
        });

        storage.Links.Should().Equal(disconnected ? [sam] : [sam, again]);
        storage.Replaced.Should().Equal(old);
        var next = new TvStorage(_directory);
        next.Links.Should().Equal(storage.Links);
        next.Replaced.Should().BeEmpty();
    }

    [Fact]
    public void Settings_that_are_read_later_keep_all_but_what_was_changed_meanwhile()
    {
        new TvStorage(_directory).Settings = new AlertScreenSettings(AlertSeverity.Critical, Sound: false);

        ReadLater(_ => { }).Settings.Should().Be(new AlertScreenSettings(AlertSeverity.Critical, Sound: false));
        ReadLater(late => late.Settings = late.Settings with { From = AlertSeverity.Info })
            .Settings.Should().Be(new AlertScreenSettings(AlertSeverity.Info, Sound: false));
    }

    /// <summary>Starts with a file that cannot be read, makes the change, and reads the file after it.</summary>
    private TvStorage ReadLater(Action<TvStorage> change)
    {
        var file = Path.Combine(_directory, "tv.json");
        File.Move(file, file + ".kept");
        Directory.CreateDirectory(file);
        var storage = new TvStorage(_directory);
        change(storage);
        storage.WasRead.Should().BeFalse();
        Directory.Delete(file);
        File.Move(file + ".kept", file);
        storage.SaveAgain();
        storage.WasRead.Should().BeTrue();
        return storage;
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
