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
    private DateTimeOffset _time = Now;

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
        _speech.Show(own, alerts ?? NoAlerts, Now, _time, again);
        return [.. _voice.Said.Skip(before)];
    }

    /// <summary>Ends what is being said, and gives what comes after it while the screen stays as it is.</summary>
    private string[] Then(SetupView? own, ScreenView? alerts = null)
    {
        _voice.Text = TextState.Said;
        return Show(own, alerts);
    }

    /// <summary>Shows it, and gives all that is said until nothing is left.</summary>
    private string[] Say(SetupView? own, ScreenView? alerts = null, bool again = false)
    {
        List<string> said = [.. Show(own, alerts, again)];
        while (_voice.Text == TextState.Speaking)
            said.AddRange(Then(own, alerts));
        return [.. said];
    }

    private sealed class Voice : IVoice
    {
        public List<string> Said { get; } = [];

        public bool IsReady { get; set; } = true;

        public TextState Text { get; set; } = TextState.Said;

        /// <summary>What it does not take.</summary>
        public Func<string, bool> Refuses { get; set; } = _ => false;

        public bool Say(string text)
        {
            (IsReady, Text == TextState.Speaking).Should().Be((true, false));
            if (Refuses(text))
                return false;
            Said.Add(text);
            Text = TextState.Speaking;
            return true;
        }

        public int Stops { get; private set; }

        public void Stop() => (Text, Stops) = (TextState.Said, Stops + 1);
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
        Say(Two(Sam), pill).Should().ContainSingle("only the page changed");
        _speech.ForgetOwn();
        Say(Two(Sam), pill).Should().HaveCount(2);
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
        var right = Cards(critical with { Selected = CardChoice.Acknowledge }, warning);
        Show(null, right).Should().Equal("Acknowledge, button.");
        Then(null, right).Should().Equal(
            ["Critical alert. Urgent low. Started 1 minute ago. Acknowledge, button."], "nobody heard to what the button belongs");
        Then(null, right).Should().Equal("Warning. High. Started 1 minute ago.");
        Show(null, Cards(critical with { Selected = CardChoice.Acknowledge })).Should().BeEmpty();
        _voice.Text.Should().Be(TextState.Said, "the warning is gone");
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
        _voice.Text = TextState.Said;
        At(5);
        _voice.Said.Select(s => s.Split(". Started")[0]).Should().BeEquivalentTo("Critical alert. Alex: Urgent low", "Critical alert. Sam: No data");
        _voice.Said[0].Should().EndWith("Hide, button.").And.NotBe(_voice.Said[1]);

        _voice.Text = TextState.Said;
        At(59);
        At(61);
        _voice.Text = TextState.Said;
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
        _voice.IsReady = false;
        Show(null, Cards(card)).Should().BeEmpty();
        _voice.IsReady = true;
        _voice.Refuses = _ => true;
        Show(null, Cards(card)).Should().BeEmpty();
        _voice.Refuses = _ => false;
        Show(null, Cards(card)).Should().BeEmpty("it is not asked many times in a second");

        _time = Now.AddSeconds(5);
        _speech.Show(null, Cards(card), Now.AddMinutes(4), _time);
        _voice.Said.Should().Equal("Critical alert. Urgent low. Started 5 minutes ago. Hide, button.");
        _voice.Text = TextState.Failed;
        Show(null, Cards(card)).Should().BeEmpty();
        _time = _time.AddSeconds(10);
        Show(null, Cards(card)).Should().ContainSingle("it failed while it read");

        _voice.Text = TextState.Failed;
        Show(null, NoAlerts).Should().Equal(["Alert card closed."], "the alert is gone");
    }

    [Fact]
    public void A_voice_that_was_slow_but_said_it_is_not_asked_to_say_it_again()
    {
        Show(One()).Should().ContainSingle();
        (_voice.IsReady, _voice.Text) = (false, TextState.Said);
        Show(One()).Should().BeEmpty();
        _voice.IsReady = true;
        Say(One()).Should().BeEmpty();
    }

    [Fact]
    public void A_text_that_the_voice_refuses_does_not_keep_the_rest_waiting()
    {
        var (bad, warning) = (Card(rule: "\u2620"), Card(AlertSeverity.Warning, null, rule: "High"));
        var asked = 0;
        _voice.Refuses = text => text.Contains('\u2620') && ++asked > 0;
        Show(One(), Cards(bad, warning)).Should().BeEmpty();
        Say(One(), Cards(bad, warning)).Select(s => s.Split('.')[0]).Should().Equal("Warning", "Current glucose");
        for (var second = 0; second < 600; second++)
        {
            _time = _time.AddSeconds(1);
            Say(One(), Cards(bad, warning)).Should().BeEmpty();
        }

        asked.Should().BeInRange(5, 10);
    }

    [Fact]
    public void A_screen_that_the_voice_refuses_does_not_keep_the_remote_silent()
    {
        _voice.Refuses = text => text.Contains("Sam");
        Say(Two(Alex)).Should().BeEmpty();
        Say(Two(Alex) with { Focus = SetupFocus.Settings }).Should().Equal("Settings, button.");
        Say(Two(Alex)).Should().ContainSingle().Which.Should().StartWith("Alex. 6.7").And.EndWith("1 of 2.");
    }

    [Fact]
    public void A_warning_cuts_off_the_glucose_and_is_read_also_after_the_time_of_its_card()
    {
        var screen = new AlertScreen(new AlertScreenSettings());
        screen.Follow(Alex, "Alex", Now);
        TvAlert Of(string rule, AlertSeverity severity) => new(new AlertKey(Alex, Guid.NewGuid()), rule, severity, Now, false, false);
        string[] At(double seconds, bool ends = false)
        {
            if (ends)
                _voice.Text = TextState.Said;
            return Show(One(), screen.View(Now.AddSeconds(seconds)));
        }

        At(0).Single().Should().StartWith("Current glucose.");
        var (warning, next, critical) = (Of("High", AlertSeverity.Warning), Of("Rising", AlertSeverity.Warning), Of("Urgent low", AlertSeverity.Critical));
        screen.Update(Alex, [warning], Now);
        At(1).Single().Should().StartWith("Warning. High.");
        screen.Update(Alex, [warning, next, critical], Now);
        At(2).Single().Should().StartWith("Critical alert.");
        At(20).Should().BeEmpty();
        At(21, ends: true).Single().Should().StartWith("Warning. ");
        At(22).Should().BeEmpty();
        _voice.Text.Should().Be(TextState.Speaking, "the card had its time, but the alert is active");

        screen.Update(Alex, [critical], Now);
        At(23).Single().Should().StartWith("Current glucose.", "the warnings are over");
        At(24, ends: true).Should().BeEmpty();
    }

    [Fact]
    public void While_someone_can_have_left_only_what_they_ask_for_is_read_of_the_screen()
    {
        var critical = Card();
        var (card, pill, low) = (Cards(critical), new ScreenView([], [new AlertPill(critical.Alert, null, false)]), Person(Alex, null, "3.6", GlucoseField.Low, "Low"));
        string[] Unsure(SetupView own, ScreenView alerts, bool isKey = false, bool again = false)
        {
            var before = _voice.Said.Count;
            do
            {
                _voice.Text = TextState.Said;
                _speech.Show(own, alerts, Now, _time, again, isKey ? Viewer.Asks : Viewer.Unknown);
                (isKey, again) = (false, false);
            }
            while (_voice.Text == TextState.Speaking);
            return [.. _voice.Said.Skip(before)];
        }

        Show(One()).Should().ContainSingle();
        Show(One(), card).Single().Should().StartWith("Critical alert.");
        Unsure(One(), card).Should().BeEmpty("the glucose that it cut off can be behind a film now");
        Unsure(One(), pill).Should().ContainSingle().Which.Should().StartWith("Critical alert, still active.");
        Unsure(One(focus: SetupFocus.Legend), pill, isKey: true).Should().ContainSingle().Which.Should().StartWith("Current glucose.").And.EndWith("Basal, switch, on. 1 of 2.");

        Unsure(One(low, SetupFocus.Legend), pill).Should().BeEmpty();
        Unsure(One(low), pill, isKey: true).Should().Equal(["Settings, button.", "Current glucose. 3.6 millimoles per liter. Low. Rising slowly, up 0.4. 2 minutes ago."], "someone is there");
        Unsure(One(low), pill, isKey: true, again: true).Should().HaveCount(2);
        Unsure(One(), pill).Should().BeEmpty();
        Unsure(new SetupPage("Not connected", "The code expired.", null, null, false, [], 0), pill).Should().ContainSingle("someone began that");
        Unsure(One(), pill).Should().BeEmpty("nobody pressed a key");
        Say(One(), pill).Should().ContainSingle("it is sure again").Which.Should().StartWith("Current glucose. 6.7");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(15)]
    public void Someone_who_opens_the_app_during_an_alert_hears_the_glucose_that_comes_later(int seconds)
    {
        var presence = new Presence();
        var pill = new ScreenView([], [new AlertPill(Card().Alert, null, false)]);
        presence.Opened(Now);
        string[] At(double after, SetupView own)
        {
            var before = _voice.Said.Count;
            presence.Take(true, true, Now.AddSeconds(after));
            _speech.Show(own, pill, Now, Now.AddSeconds(after), viewer: presence.ViewerAt(true, Now.AddSeconds(after)));
            _voice.Text = TextState.Said;
            return [.. _voice.Said.Skip(before)];
        }

        var old = One(Person(Alex, null, field: GlucoseField.Old, state: "Old reading", detail: null, age: "1 h ago"));
        At(0, old).Single().Should().StartWith("Critical alert");
        At(0.1, old).Single().Should().StartWith("Last glucose. Old reading.");
        At(seconds, One(Person(Alex, null, "2.9", GlucoseField.VeryLow, "Very low"))).Single().Should().StartWith("Current glucose. 2.9");
    }

    [Fact]
    public void A_text_that_takes_the_place_of_another_during_an_alert_is_read_and_one_that_waits_ends_nothing()
    {
        var pill = new ScreenView([], [new AlertPill(Card().Alert, null, false)]);
        string[] Unsure(SetupView own, ScreenView alerts)
        {
            var before = _voice.Said.Count;
            _speech.Show(own, alerts, Now, _time, viewer: Viewer.Unknown);
            return [.. _voice.Said.Skip(before)];
        }

        Say(null, pill);
        var none = One(Person(Alex, null, "\u2013", GlucoseField.None, "No connection", null, "The TV keeps trying.", null));
        Show(none, pill).Single().Should().StartWith("Glucose. No connection.");
        Unsure(One(), pill).Single().Should().StartWith("Current glucose. 6.7");

        _voice.Text = TextState.Said;
        Say(One(), Cards(Card()));
        Unsure(One(), NoAlerts).Should().Equal("Alert card closed.");
        Unsure(One(focus: SetupFocus.Legend), NoAlerts).Should().BeEmpty();
        _voice.Text.Should().Be(TextState.Speaking);

        var log = new SetupPage("Connecting", null, null, null, false, [], 0);
        Unsure(log, NoAlerts).Should().Equal("Connecting.");
        Unsure(log with { Title = "Scan to log in" }, NoAlerts).Should().Equal("Scan to log in.");
    }

    [Fact]
    public void A_range_that_changed_is_read_after_the_key_that_cut_it_off()
    {
        var low = Person(Alex, null, "3.6", GlucoseField.Low, "Low", detail: null, age: null);
        Say(One());
        Show(One(low)).Should().Equal("Current glucose. 3.6 millimoles per liter. Low.");
        Say(One(low, SetupFocus.Legend)).Should().Equal("Basal, switch, on. 1 of 2.", "Current glucose. 3.6 millimoles per liter. Low.");
    }

    [Fact]
    public void The_alert_that_has_the_remote_goes_first()
    {
        var (first, second) = (Card(), Card(selected: null, rule: "No data"));
        _voice.IsReady = false;
        Show(null, Cards(second));
        Show(null, Cards(first, second));
        _voice.IsReady = true;
        Say(null, Cards(first, second)).Select(s => s.Split('.')[1]).Should().Equal(" Urgent low", " No data");
    }

    [Fact]
    public void An_alert_that_gets_more_serious_while_it_is_read_is_not_read_to_its_end_first()
    {
        var card = Card(AlertSeverity.Warning, null);
        Show(null, Cards(card)).Should().ContainSingle();
        Show(null, Cards(card with { Alert = card.Alert with { Severity = AlertSeverity.Critical }, Selected = CardChoice.Hide })).Single()
            .Should().StartWith("Critical alert.");
    }

    [Fact]
    public void An_alert_that_the_tv_cut_off_is_read_once_more()
    {
        var card = Card(AlertSeverity.Warning, null);
        Show(null, Cards(card)).Should().ContainSingle();
        _voice.Text = TextState.CutOff;
        Show(null, Cards(card)).Should().ContainSingle();
        _voice.Text = TextState.CutOff;
        Show(null, Cards(card)).Should().BeEmpty();
        Say(One(), Cards(card)).Should().HaveCount(2, "the screen and the alert on it");
        Show(One(), again: true);
        _voice.Text = TextState.CutOff;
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
        _voice.Text.Should().Be(TextState.Said, "a film plays now");
        Say(One()).Should().Equal(all);
        _speech.ForgetOwn();
        Say(One()).Should().Equal(all);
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
