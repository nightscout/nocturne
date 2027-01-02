using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Setup;
using Nocturne.Tv.Core.Speech;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

[Trait("Category", "Unit")]
public class SpeechTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 21, 0, 0, TimeSpan.Zero);
    private static readonly Guid Alex = Guid.NewGuid();
    private static readonly Guid Sam = Guid.NewGuid();
    private static readonly ScreenView NoAlerts = new([], []);

    private readonly Voice _voice = new();
    private readonly ScreenSpeech _speech;

    public SpeechTests() => _speech = new ScreenSpeech(_voice);

    private static ShownPerson Person(
        Guid person, string? name, string value = "6.7", GlucoseField field = GlucoseField.InRange, string state = "In range",
        string? unit = "mmol/L", string? detail = "Rising slowly, +0.4", string? age = "2 min ago") =>
        new(person, new GlucosePanel(name, field, value, unit, null, state, detail, age, null));

    private static SetupMain One(ShownPerson? person = null, SetupFocus focus = SetupFocus.Settings) =>
        new([person ?? Person(Alex, null)], focus)
        {
            CanSet = true,
            Chart = new SetupChart(
                Alex, [new LegendItem(ChartPart.Basal, "Basal", true), new LegendItem(ChartPart.Iob, "IOB", false)],
                focus == SetupFocus.Legend ? ChartPart.Basal : null),
        };

    private static SetupMain Two(Guid focused) =>
        new([Person(Alex, "Alex"), Person(Sam, "Sam", "3.4", GlucoseField.Low, "Low", detail: "Falling, -0.3")], SetupFocus.Person)
        {
            CanSet = true, Focused = focused,
        };

    private static AlertCard Card(
        AlertSeverity severity = AlertSeverity.Critical, CardChoice? selected = CardChoice.Hide, bool canAcknowledge = false,
        string rule = "Urgent low", string? person = null) =>
        new(new TvAlert(new AlertKey(Alex, Guid.NewGuid()), rule, severity, Now.AddMinutes(-1), false, canAcknowledge), person, selected, false, false);

    private static ScreenView Cards(params AlertCard[] cards) => new(cards, []);

    /// <summary>Shows it, and gives what was begun to be said.</summary>
    private string[] Show(SetupView? own, ScreenView? alerts = null, bool again = false)
    {
        var before = _voice.Said.Count;
        _speech.Show(own, alerts ?? NoAlerts, Now, Now, again);
        return [.. _voice.Said.Skip(before)];
    }

    /// <summary>Ends what is being said, and gives what comes after it while the screen stays as it is.</summary>
    private string[] Then(SetupView? own, ScreenView? alerts = null)
    {
        _voice.State = VoiceState.Ready;
        return Show(own, alerts);
    }

    /// <summary>Shows it, and gives all that is said until nothing is left.</summary>
    private string[] Say(SetupView? own, ScreenView? alerts = null, bool again = false)
    {
        List<string> said = [.. Show(own, alerts, again)];
        while (_voice.State == VoiceState.Speaking)
            said.AddRange(Then(own, alerts));
        return [.. said];
    }

    private sealed class Voice : IVoice
    {
        public List<string> Said { get; } = [];

        public VoiceState State { get; set; } = VoiceState.Ready;

        public bool Works { get; set; } = true;

        public bool Say(string text)
        {
            State.Should().BeOneOf(VoiceState.Ready, VoiceState.CutOff);
            if (!Works)
                return false;
            Said.Add(text);
            State = VoiceState.Speaking;
            return true;
        }

        public int Stops { get; private set; }

        public void Stop() => (State, Stops) = (VoiceState.Ready, Stops + 1);
    }

    [Fact]
    public void The_screen_is_read_when_it_opens_and_then_only_what_the_remote_goes_to()
    {
        Say(One()).Should().Equal(
            "Current glucose. 6.7 millimoles per liter. In range. Rising slowly, up 0.4. 2 minutes ago. Settings, button.");
        Say(One()).Should().BeEmpty();
        Say(One(focus: SetupFocus.Legend)).Should().Equal("Basal, switch, on. 1 of 2.");
        Say(null).Should().BeEmpty();
        Say(One()).Should().ContainSingle("it opened again");
    }

    [Fact]
    public void A_new_glucose_is_read_only_when_the_range_changed_and_waits_for_what_is_being_said()
    {
        Say(One());
        Say(One(Person(Alex, null, "6.9", age: "just now"))).Should().BeEmpty();
        Say(One(Person(Alex, null, "3.6", GlucoseField.Low, "Low", detail: "Falling, -0.3", age: "1 min ago"))).Should().Equal(
            "Current glucose. 3.6 millimoles per liter. Low. Falling, down 0.3. 1 minute ago.");
    }

    [Fact]
    public void The_first_glucose_takes_the_place_of_saying_that_there_is_none()
    {
        var none = One(Person(Alex, null, "\u2013", GlucoseField.None, "No connection", null, "The TV keeps trying.", null));
        Show(none).Should().Equal("Glucose. No connection. The TV keeps trying. Settings, button.");
        Show(One()).Should().ContainSingle().Which.Should().StartWith("Current glucose. 6.7").And.EndWith("Settings, button.");
    }

    [Fact]
    public void A_glucose_that_is_not_current_says_so_before_the_number()
    {
        Say(One(Person(Alex, null, field: GlucoseField.Old, state: "Old reading", detail: null, age: "1 h ago"))).Single()
            .Should().StartWith("Last glucose. Old reading. 6.7 millimoles per liter. 1 hour ago.");
        Say(One(Person(Alex, null, "\u2013", GlucoseField.None, "No connection", null, "The TV keeps trying.", null))).Single()
            .Should().Be("Glucose. No connection. The TV keeps trying.");
    }

    [Theory]
    [InlineData("LOW", null, "Very low", "Below the sensor range", "The sensor reads low. Very low. Below the sensor range.")]
    [InlineData("HIGH", null, "Very high", "Above the sensor range", "The sensor reads high. Very high. Above the sensor range.")]
    [InlineData("121", "mg/dL", "In range", "Stable, 0", "121 milligrams per deciliter. In range. Stable, no change.")]
    [InlineData("121", "mg/dL", "In range", "-12", "121 milligrams per deciliter. In range. down 12.")]
    public void A_glucose_is_read_in_whole_words(string value, string? unit, string state, string detail, string expected) =>
        Say(One(Person(Alex, null, value, state: state, unit: unit, detail: detail, age: null))).Single()
            .Should().Be($"Current glucose. {expected} Settings, button.");

    [Fact]
    public void Each_of_several_people_is_read_with_the_name_first_when_the_remote_goes_to_them()
    {
        Say(Two(Alex)).Should().Equal(
            "Alex. 6.7 millimoles per liter. In range. Rising slowly, up 0.4. 2 minutes ago. 1 of 2. Sam. 3.4 millimoles per liter. Low.");
        Say(Two(Sam)).Should().Equal("Sam. 3.4 millimoles per liter. Low. Falling, down 0.3. 2 minutes ago. 2 of 2.");
    }

    [Fact]
    public void A_key_that_goes_nowhere_reads_all_of_it_again()
    {
        var all = Say(One());
        Say(One(), again: true).Should().Equal(all);
        Say(Two(Sam));
        Say(Two(Sam), again: true).Should().Equal(
            "Sam. 3.4 millimoles per liter. Low. Falling, down 0.3. 2 minutes ago. 2 of 2. Alex. 6.7 millimoles per liter. In range.");

        var pill = new ScreenView([], [new AlertPill(Card().Alert, null, false)]);
        Say(One(), pill);
        Say(One(), pill, again: true).Should().Equal([.. all, "Critical alert, still active. Urgent low. Started 1 minute ago."]);
    }

    [Fact]
    public void A_new_glucose_of_the_person_the_remote_is_on_is_not_read_while_the_range_is_the_same()
    {
        Say(Two(Alex));
        Say(Two(Alex) with { People = [Person(Alex, "Alex", "6.9"), Two(Alex).People[1]] }).Should().BeEmpty();
    }

    [Fact]
    public void A_notice_and_a_sound_that_is_off_are_read()
    {
        Say(One() with { SoundOff = true }).Single().Should().Contain("The sound for critical alerts is off.");
        Say(One() with { Notice = "This TV could not store its connections" }).Should().Equal("This TV could not store its connections.");
    }

    [Fact]
    public void A_part_of_the_legend_has_its_whole_name_and_says_when_it_is_switched()
    {
        static SetupMain On(bool shown) => One(focus: SetupFocus.Legend) with
        {
            Chart = new SetupChart(
                Alex, [new LegendItem(ChartPart.Iob, "IOB", shown), new LegendItem(ChartPart.Cob, "COB", true)], ChartPart.Iob),
        };
        Say(One());
        Say(On(true)).Should().Equal("Insulin on board, switch, on. 1 of 2.");
        Say(On(false)).Should().Equal("Insulin on board, switch, off. 1 of 2.");
    }

    [Fact]
    public void The_settings_are_read_with_how_each_is_set()
    {
        static SetupMain Open(int selected, bool sound) => One(focus: SetupFocus.Panel) with
        {
            Panel = new SetupPanel(
                "Settings", "Alerts show over what is playing.",
                [
                    new SetupGroup("Alerts to show", [new SetupRow("Critical") { Kind = RowKind.Choice, On = true }, new SetupRow("Warning and critical") { Kind = RowKind.Choice }]),
                    new SetupGroup(null, [new SetupRow("Sound for critical alerts", sound ? "On" : "Off") { Kind = RowKind.Switch, On = sound }]),
                ], selected, "Press Back to close."),
        };
        Say(One());
        Say(Open(0, true)).Should().Equal(
            "Settings. Alerts show over what is playing. Press Back to close. Alerts to show. Critical, selected. 1 of 3.");
        Say(Open(1, true)).Should().Equal("Alerts to show. Warning and critical, not selected. 2 of 3.");
        Say(Open(2, true)).Should().Equal("Sound for critical alerts, switch, on. 3 of 3.");
        Say(Open(2, false)).Should().Equal("Sound for critical alerts, switch, off. 3 of 3.");
        Say(One()).Should().Equal("Settings, button.");
    }

    [Fact]
    public void The_code_to_log_in_is_spelled_out()
    {
        var page = new SetupPage("Scan to log in", null, new SetupLogIn("https://x", "alex.example.test/device", "WX4-9B"), null, false, [], 0);
        Say(page).Should().Equal(
            "Scan to log in. Scan the QR code with your phone, or do this. Visit alex.example.test/device and enter code W, X, 4, 9, B. Press Back to cancel.");
        Say(page, again: true).Should().ContainSingle();
    }

    [Fact]
    public void A_critical_alert_goes_before_all_else_and_says_what_the_remote_can_do()
    {
        var card = Card(canAcknowledge: true, person: "Alex");
        Show(One()).Should().ContainSingle();
        Show(One(), Cards(card)).Should().Equal(
            "Critical alert. Alex: Urgent low. Started 1 minute ago. Hide, button. To acknowledge, press Right, then OK.");
        Then(One(), Cards(card)).Should().ContainSingle("the screen that it cut off is read after it").Which.Should().StartWith("Current glucose.");

        Say(One(), Cards(card)).Should().BeEmpty();
        var right = Cards(card with { Selected = CardChoice.Acknowledge });
        Say(One(), right).Should().Equal("Acknowledge, button.");
        Say(One(), right, again: true).Should().Equal("Critical alert. Alex: Urgent low. Started 1 minute ago. Acknowledge, button.");
    }

    [Fact]
    public void Nothing_less_serious_cuts_off_a_critical_alert_and_all_of_it_is_read_after()
    {
        var (critical, warning) = (Card(), Card(AlertSeverity.Warning, null, rule: "High"));
        Show(One(), Cards(critical)).Single().Should().StartWith("Critical alert. Urgent low.");
        var page = new SetupPage("Not connected", "The code expired.", null, null, false, [new SetupRow("OK")], 0);
        Show(page, Cards(critical, warning) with { Ended = ["Sam"] }).Should().BeEmpty();
        Then(page, Cards(critical, warning) with { Ended = ["Sam"] }).Should().Equal("Warning. High. Started 1 minute ago.");
        Then(page, Cards(critical, warning) with { Ended = ["Sam"] }).Should().Equal("No more alerts for Sam. Open the Nocturne app to reconnect.");
        Then(page, Cards(critical, warning) with { Ended = ["Sam"] }).Should().Equal("Not connected. The code expired. OK, button.");
    }

    [Fact]
    public void A_warning_that_a_critical_alert_or_a_key_cut_off_is_read_again_while_it_is_up()
    {
        var (critical, warning) = (Card(), Card(AlertSeverity.Warning, null, rule: "High"));
        Show(null, Cards(warning)).Should().Equal("Warning. High. Started 1 minute ago.");
        Show(null, Cards(critical, warning)).Single().Should().StartWith("Critical alert.");
        Show(null, Cards(critical with { Selected = CardChoice.Acknowledge }, warning)).Should().Equal("Acknowledge, button.");
        Then(null, Cards(critical with { Selected = CardChoice.Acknowledge }, warning)).Should().Equal("Warning. High. Started 1 minute ago.");
        Show(null, Cards(critical with { Selected = CardChoice.Acknowledge })).Should().BeEmpty();
        _voice.State.Should().Be(VoiceState.Ready, "the warning is gone");
    }

    [Fact]
    public void Alerts_of_two_people_that_come_shortly_after_each_other_are_both_read()
    {
        var screen = new AlertScreen(new AlertScreenSettings());
        screen.Follow(Alex, "Alex", Now);
        screen.Follow(Sam, "Sam", Now);
        void At(double seconds) => _speech.Show(null, screen.View(Now.AddSeconds(seconds)), Now, Now.AddSeconds(seconds));
        TvAlert Of(Guid person, string rule) => new(new AlertKey(person, Guid.NewGuid()), rule, AlertSeverity.Critical, Now, false, false);

        screen.Update(Alex, [Of(Alex, "Urgent low")], Now);
        _speech.WaitUntil(Now.AddSeconds(1.35));
        At(0);
        _voice.Said.Should().BeEmpty("the sound plays");
        screen.Update(Sam, [Of(Sam, "No data")], Now.AddSeconds(0.5));
        At(0.5);
        At(1.4);
        _voice.State = VoiceState.Ready;
        At(5);
        _voice.Said.Select(s => s.Split(". Started")[0]).Should().BeEquivalentTo("Critical alert. Alex: Urgent low", "Critical alert. Sam: No data");
        _voice.Said[0].Should().EndWith("Hide, button.").And.NotBe(_voice.Said[1]);

        _voice.State = VoiceState.Ready;
        At(59);
        At(61);
        _voice.State = VoiceState.Ready;
        At(62);
        _voice.Said.Skip(2).Should().HaveCount(2).And.OnlyContain(s => s.StartsWith("Critical alert, still active. "));
    }

    [Fact]
    public void A_critical_alert_waits_for_the_end_of_another()
    {
        var (first, second) = (Card(), Card(selected: null, rule: "No data"));
        Show(null, Cards(first)).Should().ContainSingle();
        Show(null, Cards(first, second)).Should().BeEmpty();
        _voice.Stops.Should().Be(0);
        Then(null, Cards(first, second)).Should().Equal("Critical alert. No data. Started 1 minute ago.");
    }

    [Fact]
    public void The_next_critical_alert_is_read_again_when_it_takes_the_remote()
    {
        var (first, second) = (Card(), Card(selected: null, rule: "No data"));
        Say(null, Cards(first, second)).Should().Equal(
            "Critical alert. Urgent low. Started 1 minute ago. Hide, button.", "Critical alert. No data. Started 1 minute ago.");
        Say(null, Cards(second with { Selected = CardChoice.Hide })).Should().Equal(
            "Critical alert. No data. Started 1 minute ago. Hide, button.");
    }

    [Fact]
    public void A_card_that_loses_the_remote_while_it_is_read_is_read_again_after_the_one_that_got_it()
    {
        var (first, second) = (Card(), Card(rule: "No data"));
        Show(null, Cards(first));
        var now = Cards(second, first with { Selected = null });
        Show(null, now).Should().Equal("Critical alert. No data. Started 1 minute ago. Hide, button.");
        Then(null, now).Should().Equal("Critical alert. Urgent low. Started 1 minute ago.");
    }

    [Fact]
    public void An_alert_that_gets_more_serious_is_read_again()
    {
        var card = Card(AlertSeverity.Warning, null);
        Say(null, Cards(card));
        Say(null, Cards(card with { Alert = card.Alert with { Severity = AlertSeverity.Critical }, Selected = CardChoice.Hide })).Should().Equal(
            "Critical alert. Urgent low. Started 1 minute ago. Hide, button.");
        Say(null, Cards(card)).Should().Equal(["Warning. Urgent low. Started 1 minute ago."], "the card did not close");
    }

    [Fact]
    public void A_card_that_goes_does_not_say_that_the_alert_is_over()
    {
        var card = Card();
        Say(null, Cards(card));
        Say(null, new ScreenView([], [new AlertPill(card.Alert, null, false)])).Should().Equal("Critical alert, still active. Urgent low. Started 1 minute ago.");

        Say(null, NoAlerts).Should().BeEmpty();
        Show(null, Cards(card));
        Show(null, NoAlerts).Should().Equal("Alert card closed.");
    }

    [Fact]
    public void A_failed_acknowledgement_lost_contact_and_an_ended_link_are_read()
    {
        var card = Card();
        Say(null, Cards(card));
        Say(null, Cards(card with { AcknowledgeFailed = true })).Should().Equal(
            "Critical alert. Urgent low. Could not acknowledge. The alert is still active. Hide, button.");
        Say(null, Cards(card with { AcknowledgeFailed = true, Stale = true })).Should().Equal(
            "No contact with Nocturne. The alerts on the TV can be out of date.");

        var pill = new AlertPill(card.Alert, null, false);
        Say(null, new ScreenView([], [pill]));
        Say(null, new ScreenView([], [pill with { Stale = true }])).Should().Equal("No contact with Nocturne. The alerts on the TV can be out of date.");
        Say(null, new ScreenView([], []) { Ended = ["Sam"] }).Should().Equal("No more alerts for Sam. Open the Nocturne app to reconnect.");
    }

    [Fact]
    public void An_alert_waits_for_a_voice_that_is_late_or_fails_and_has_the_words_of_the_moment()
    {
        var card = Card();
        _voice.State = VoiceState.NotReady;
        Show(null, Cards(card)).Should().BeEmpty();
        _voice.Works = false;
        Then(null, Cards(card)).Should().BeEmpty();
        _voice.Works = true;

        _speech.Show(null, Cards(card), Now.AddMinutes(4), Now);
        _voice.Said.Should().Equal("Critical alert. Urgent low. Started 5 minutes ago. Hide, button.");
        _voice.State = VoiceState.NotReady;
        Show(null, Cards(card));
        Then(null, Cards(card)).Should().ContainSingle("it failed while it read");

        _voice.State = VoiceState.NotReady;
        Show(null, NoAlerts);
        Then(null, NoAlerts).Should().Equal(["Alert card closed."], "the alert is gone");
    }

    [Fact]
    public void An_alert_that_the_tv_cut_off_is_read_once_more()
    {
        var card = Card(AlertSeverity.Warning, null);
        Show(null, Cards(card)).Should().ContainSingle();
        _voice.State = VoiceState.CutOff;
        Show(null, Cards(card)).Should().ContainSingle();
        _voice.State = VoiceState.CutOff;
        Show(null, Cards(card)).Should().BeEmpty();
        Say(One(), Cards(card)).Should().HaveCount(2, "the screen and the alert on it");
        Show(One(), again: true);
        _voice.State = VoiceState.CutOff;
        Show(One()).Should().BeEmpty("only alerts are that important");
    }

    [Fact]
    public void A_screen_that_someone_opens_does_not_wait_for_the_word_that_a_card_closed()
    {
        Say(null, Cards(Card()));
        Show(null).Should().Equal("Alert card closed.");
        Show(One()).Should().ContainSingle().Which.Should().StartWith("Current glucose.");
    }

    [Fact]
    public void With_several_people_the_first_glucose_of_one_does_not_cut_off_that_of_another()
    {
        static ShownPerson None(Guid person, string name) => Person(person, name, "\u2013", GlucoseField.None, "No connection", null, "The TV keeps trying.", null);
        var two = Two(Alex);
        Say(two with { People = [None(Alex, "Alex"), None(Sam, "Sam")] });
        Show(two with { People = [None(Alex, "Alex"), two.People[1]] }).Single().Should().StartWith("Sam. 3.4");
        Show(two).Should().BeEmpty();
        Then(two).Single().Should().StartWith("Alex. 6.7");

        Say(two with { People = [two.People[0], None(Sam, "Sam")] }, again: true);
        Show(two with { People = [two.People[0], None(Sam, "Sam")] }, again: true);
        Show(two).Should().BeEmpty("the remote is on Alex, who is being read");
        Then(two).Single().Should().StartWith("Sam. 3.4");
    }

    [Fact]
    public void It_ends_when_the_screen_is_left_and_begins_again_when_it_is_opened_again()
    {
        var all = Show(One());
        Show(null).Should().BeEmpty();
        _voice.State.Should().Be(VoiceState.Ready, "a film plays now");
        Say(One()).Should().Equal(all);
        _speech.ForgetOwn();
        Say(One()).Should().Equal(all);
    }

    [Fact]
    public void The_screen_counts_as_left_only_once_the_tv_says_twice_that_it_was_in_front_and_is_not()
    {
        var presence = new Presence();
        bool Take(bool inFront, bool isAlerting = false)
        {
            presence.Take(inFront, isAlerting);
            return presence.IsInFront;
        }

        presence.Opened();
        (Take(false), Take(false)).Should().Be((true, true), "this TV can be one that never says it");
        (Take(true), Take(true), Take(false), Take(false)).Should().Be((true, true, true, false));
        (Take(true, isAlerting: true), Take(true, isAlerting: true), Take(true), Take(false)).Should().Be((false, false, false, false), "that was the card");
        (Take(true), Take(true)).Should().Be((false, true), "someone came back");
        (Take(false), Take(false)).Should().Be((true, false));
        presence.Opened();
        presence.IsInFront.Should().BeTrue();
    }

    [Fact]
    public void All_is_read_again_after_the_voice_was_off()
    {
        var alerts = new ScreenView([], [new AlertPill(Card().Alert, null, false)]);
        Say(One(), alerts).Should().HaveCount(2);
        _speech.Forget();
        Say(One(), alerts).Should().HaveCount(2);
    }
}
