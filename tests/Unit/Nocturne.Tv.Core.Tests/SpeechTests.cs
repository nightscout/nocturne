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

    private readonly ScreenSpeech _speech = new();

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

    private string[] Say(SetupView? own, ScreenView? alerts = null, bool again = false) =>
        [.. _speech.Next(own, alerts ?? NoAlerts, Now, again).Select(u => (u.Interrupts ? "! " : "") + u.Text)];

    [Fact]
    public void The_screen_is_read_when_it_opens_and_then_only_what_the_remote_goes_to()
    {
        Say(One()).Should().Equal(
            "! Current glucose. 6.7 millimoles per liter. In range. Rising slowly, up 0.4. 2 minutes ago. Settings, button.");
        Say(One()).Should().BeEmpty();
        Say(One(focus: SetupFocus.Legend)).Should().Equal("! Basal, switch, on. 1 of 2.");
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
    public void The_first_glucose_takes_the_place_of_saying_that_there_is_none_unless_an_alert_is_read()
    {
        var none = One(Person(Alex, null, "\u2013", GlucoseField.None, "No connection", null, "The TV keeps trying.", null));
        Say(none);
        Say(One()).Should().ContainSingle().Which.Should().StartWith("! Current glucose. 6.7");

        var card = Cards(Card());
        Say(none, card);
        Say(One(), card).Should().ContainSingle().Which.Should().StartWith("Current glucose. 6.7");
    }

    [Fact]
    public void A_glucose_that_is_not_current_says_so_before_the_number()
    {
        Say(One(Person(Alex, null, field: GlucoseField.Old, state: "Old reading", detail: null, age: "1 h ago"))).Single()
            .Should().StartWith("! Current glucose. Old reading. 6.7 millimoles per liter. 1 hour ago.");
        Say(One(Person(Alex, null, "\u2013", GlucoseField.None, "No connection", null, "The TV keeps trying.", null))).Single()
            .Should().Be("Current glucose. No connection. The TV keeps trying.");
    }

    [Theory]
    [InlineData("LOW", null, "Very low", "Below the sensor range", "The sensor reads low. Very low. Below the sensor range.")]
    [InlineData("121", "mg/dL", "In range", "Stable, 0", "121 milligrams per deciliter. In range. Stable, no change.")]
    [InlineData("121", "mg/dL", "In range", "-12", "121 milligrams per deciliter. In range. down 12.")]
    public void A_glucose_is_read_in_whole_words(string value, string? unit, string state, string detail, string expected) =>
        Say(One(Person(Alex, null, value, state: state, unit: unit, detail: detail, age: null))).Single()
            .Should().Be($"! Current glucose. {expected} Settings, button.");

    [Fact]
    public void Each_of_several_people_is_read_with_the_name_first_when_the_remote_goes_to_them()
    {
        Say(Two(Alex)).Should().Equal("! Alex. 6.7 millimoles per liter. In range. Rising slowly, up 0.4. 2 minutes ago. 1 of 2.");
        Say(Two(Sam)).Should().Equal("! Sam. 3.4 millimoles per liter. Low. Falling, down 0.3. 2 minutes ago. 2 of 2.");
    }

    [Fact]
    public void A_key_that_goes_nowhere_reads_all_of_it_again()
    {
        var all = Say(One());
        Say(One(), again: true).Should().Equal(all);
        Say(One(focus: SetupFocus.Legend), again: true).Should().Equal(["! Basal, switch, on. 1 of 2."], "the key did something");
    }

    [Fact]
    public void The_settings_are_read_with_how_each_is_set()
    {
        static SetupMain Open(int selected, bool sound) => One(focus: SetupFocus.Panel) with
        {
            Panel = new SetupPanel(
                "Settings", "Alerts show over what is playing.",
                [
                    new SetupGroup("Alerts to show", [new SetupRow("Critical") { Kind = RowKind.Choice, On = true }]),
                    new SetupGroup(null, [new SetupRow("Sound for critical alerts", sound ? "On" : "Off") { Kind = RowKind.Switch, On = sound }]),
                ], selected, "Press Back to close."),
        };
        Say(One());
        Say(Open(0, true)).Should().Equal(
            "! Settings. Alerts show over what is playing. Press Back to close. Alerts to show. Critical, selected. 1 of 2.");
        Say(Open(1, true)).Should().Equal("! Sound for critical alerts, switch, on. 2 of 2.");
        Say(Open(1, false)).Should().Equal("! Sound for critical alerts, switch, off. 2 of 2.");
        Say(One()).Should().Equal("! Settings, button.");
    }

    [Fact]
    public void The_code_to_log_in_is_spelled_out()
    {
        var page = new SetupPage("Scan to log in", null, new SetupLogIn("https://x", "alex.example.test/device", "WX4-9B"), null, false, [], 0);
        Say(page).Should().Equal(
            "! Scan to log in. Scan the QR code with your phone, or do this. Visit alex.example.test/device and enter code W, X, 4, 9, B. Press Back to cancel.");
        Say(page, again: true).Should().ContainSingle();
    }

    [Fact]
    public void A_critical_alert_goes_before_all_else_and_says_what_the_remote_can_do()
    {
        var card = Card(canAcknowledge: true, person: "Alex");
        Say(One(), Cards(card)).Last().Should().Be(
            "! Critical alert. Alex: Urgent low. Started 1 minute ago. Hide, button. To acknowledge, press Right, then OK.");
        Say(One(), Cards(card)).Should().BeEmpty();
        Say(One(), Cards(card with { Selected = CardChoice.Acknowledge })).Should().Equal("! Acknowledge, button.");
        Say(One(), Cards(card with { Selected = CardChoice.Acknowledge }), again: true).Should().Equal(
            "! Critical alert. Alex: Urgent low. Started 1 minute ago. Acknowledge, button.");
    }

    [Fact]
    public void A_warning_waits_and_never_cuts_off_a_critical_alert()
    {
        var critical = Card();
        var warning = Card(AlertSeverity.Warning, null, rule: "High");
        Say(null, Cards(warning)).Should().Equal("Warning. High. Started 1 minute ago.");
        Say(null, NoAlerts).Should().BeEmpty();
        Say(null, Cards(critical));
        Say(null, Cards(critical, warning)).Should().Equal("Warning. High. Started 1 minute ago.");
    }

    [Fact]
    public void Of_two_critical_alerts_at_once_both_are_read_and_the_next_again_when_it_takes_the_remote()
    {
        var (first, second) = (Card(), Card(selected: null, rule: "No data"));
        Say(null, Cards(first, second)).Should().Equal(
            "! Critical alert. Urgent low. Started 1 minute ago. Hide, button.", "Critical alert. No data. Started 1 minute ago.");
        Say(null, Cards(second with { Selected = CardChoice.Hide })).Should().Equal(
            "! Critical alert. No data. Started 1 minute ago. Hide, button.");
    }

    [Fact]
    public void A_card_that_goes_does_not_say_that_the_alert_is_over()
    {
        var card = Card();
        Say(null, Cards(card));
        Say(null, new ScreenView([], [new AlertPill(card.Alert, null, false)])).Should().Equal("Still active. Urgent low.");

        Say(null, NoAlerts).Should().BeEmpty();
        Say(null, Cards(card));
        Say(null, NoAlerts).Should().Equal("! Alert card closed.");
    }

    [Fact]
    public void A_failed_acknowledgement_lost_contact_and_an_ended_link_are_read()
    {
        var card = Card();
        Say(null, Cards(card));
        Say(null, Cards(card with { AcknowledgeFailed = true })).Should().Equal(
            "! Critical alert. Urgent low. Could not acknowledge. The alert is still active. Hide, button.");
        Say(null, Cards(card with { AcknowledgeFailed = true, Stale = true })).Should().Equal(
            "No contact with Nocturne. The alerts on the TV can be out of date.");
        Say(null, new ScreenView([], []) { Ended = ["Sam"] }).Last().Should().Be(
            "No more alerts for Sam. Open the Nocturne app to reconnect.");
    }

    [Fact]
    public void All_is_read_again_after_the_voice_was_off()
    {
        var card = Card();
        Say(One(), Cards(card));
        _speech.Forget();
        Say(One(), Cards(card)).Should().HaveCount(2);
    }
}
