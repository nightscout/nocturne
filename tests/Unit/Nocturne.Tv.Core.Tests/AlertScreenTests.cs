using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
using Nocturne.Tv.Core.Charts;
using Nocturne.Tv.Core.Drawing;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

[Trait("Category", "Unit")]
public class AlertScreenTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 21, 0, 0, TimeSpan.Zero);
    private static readonly Guid Alex = Guid.NewGuid();
    private static readonly Guid Sam = Guid.NewGuid();

    private readonly AlertScreen _screen = new(new AlertScreenSettings());
    private DateTimeOffset _now = Start;

    public AlertScreenTests() => _screen.Follow(Alex, "Alex", Start);

    private static TvAlert Alert(
        AlertSeverity severity = AlertSeverity.Critical, Guid? person = null, bool requested = false,
        bool canAcknowledge = true, int startedMinutesAgo = 0) =>
        new(new AlertKey(person ?? Alex, Guid.NewGuid()), severity.ToString(), severity,
            Start.AddMinutes(-startedMinutesAgo), requested, canAcknowledge);

    private ScreenView Show(params TvAlert[] alerts)
    {
        foreach (var person in alerts.GroupBy(a => a.Key.Person))
            _screen.Update(person.Key, [.. person], _now);
        return _screen.View(_now);
    }

    private ScreenView After(double seconds)
    {
        _now = _now.AddSeconds(seconds);
        return _screen.View(_now);
    }

    private bool Press(RemoteKey key) => _screen.Press(key, _now);

    private static IEnumerable<AlertKey> CardsOf(ScreenView view) => view.Cards.Select(c => c.Alert.Key);

    private static readonly GlucoseHistory History = new([new GlucosePoint(Start, 121)], new GlucoseLimits(54, 70, 180, 250), Mmol: true);

    private static Glucose Reading(string value) => new(value, "mmol/L", Start, TimeSpan.FromMinutes(12), History)
    {
        Range = GlucoseField.InRange, Trend = new TrendArrow(45, 1), Detail = "Rising slowly, +0.4",
    };

    private static GlucosePanel Without(string state) =>
        new(null, GlucoseField.None, "\u2013", null, null, state, state == "No connection" ? "The TV keeps trying." : null, null, null);

    [Fact]
    public void After_a_pause_a_person_has_neither_contact_nor_glucose_until_the_site_says_them_again()
    {
        FollowedPerson Shown() => _screen.People(_now).Single();
        _screen.Watch(displayOn: true, _now, _now);
        _screen.Update(Alex, [], _now);
        _screen.UpdateGlucose(Alex, Reading("6.7"), _now);
        (Shown().InContact, Shown().Panel.Value).Should().Be((true, "6.7"));
        var askedBefore = _now;

        // The TV slept for eight hours, for which its other clock stood still.
        After(1);
        _screen.Watch(displayOn: true, _now.AddHours(8), _now).Should().BeTrue();
        Shown().Should().Be(new FollowedPerson(Alex, "Alex", InContact: false, Without("No connection")));
        _screen.UpdateGlucose(Alex, Reading("6.7"), askedBefore);
        Shown().Panel.Should().Be(Without("No connection"), "that answer can be from before");

        _screen.Update(Alex, [], _now);
        _screen.UpdateGlucose(Alex, Reading("3.4"), _now);
        (Shown().InContact, Shown().Panel.Value).Should().Be((true, "3.4"));
    }

    [Fact]
    public void The_field_says_the_range_while_the_glucose_is_current_and_that_it_is_old_after()
    {
        GlucosePanel Panel() => _screen.People(_now).Single().Panel;
        _screen.Update(Alex, [], _now);
        Panel().Should().Be(Without("No reading"));

        _screen.UpdateGlucose(Alex, Reading("6.7"), _now);
        Panel().Should().Be(new GlucosePanel(
            null, GlucoseField.InRange, "6.7", "mmol/L", new TrendArrow(45, 1), "In range", "Rising slowly, +0.4", "just now", History));

        var old = new GlucosePanel(null, GlucoseField.Old, "6.7", "mmol/L", null, "Old reading", null, "12 min ago", History);
        After(12 * 60);
        _screen.Update(Alex, [], _now);
        Panel().Should().Be(Panel() with { Field = GlucoseField.InRange, Age = "12 min ago" });
        After(1);
        Panel().Should().Be(old);

        After(128 * 60);
        Panel().Should().Be(old with { State = "No connection", Detail = "The TV keeps trying.", Age = "2 h ago" });
    }

    [Theory]
    [InlineData(GlucoseField.VeryLow, "Very low")]
    [InlineData(GlucoseField.Low, "Low")]
    [InlineData(GlucoseField.High, "High")]
    [InlineData(GlucoseField.VeryHigh, "Very high")]
    [InlineData(GlucoseField.RangeNotKnown, "Range not known")]
    public void Each_range_is_named(GlucoseField range, string name)
    {
        GlucosePanel.Of(null, Reading("6.7") with { Range = range }, inContact: true, Start).State.Should().Be(name);
    }

    [Theory]
    [InlineData(1, 0, true, true)]
    [InlineData(1, 0, false, false)]
    [InlineData(60, 0, true, false)]
    [InlineData(1, 9, true, true)]
    [InlineData(1, 25, true, false)]
    [InlineData(2, 9, true, true)]
    [InlineData(2, 25, true, false)]
    public void A_forecast_from_a_glucose_that_is_not_current_is_not_shown(int minutes, int madeBefore, bool inContact, bool shown)
    {
        var glucose = Reading("6.7") with { Chart = new TreatmentChart() };
        var from = glucose.At.AddMinutes(-madeBefore);
        var forecast = new GlucoseForecast(TimeSpan.FromMinutes(30), false);
        glucose = glucose with
        {
            Forecast = minutes % 2 == 0
                ? forecast with { Lines = [new ForecastLine(ForecastCurve.Main, true, [new GlucosePoint(from, 120), new GlucosePoint(from.AddHours(1), 130)])] }
                : forecast with { Cone = [new ForecastSpread(from, 120, 120), new ForecastSpread(from.AddHours(1), 110, 130)] },
        };

        var panel = GlucosePanel.Of(null, glucose, inContact, glucose.At.AddMinutes(minutes));

        (panel.Chart is not null, panel.Forecast is not null).Should().Be((true, shown));
        ChartPart[] usual = [ChartPart.Glucose, ChartPart.Basal, ChartPart.Iob, ChartPart.Cob, ChartPart.Bolus, ChartPart.Carbs];
        panel.Parts.Should().Equal(shown ? [.. usual, ChartPart.Forecast] : usual);
    }

    [Fact]
    public void All_people_have_the_colors_of_the_first_one_whose_site_said_them_and_keep_them_without_a_reading()
    {
        var (trio, aaps) = (Theme.Of("trio", null), Theme.Of("aaps", null));
        _screen.Follow(Sam, "Sam", Start);
        _screen.Theme.Should().Be(Theme.Nocturne);

        _screen.UpdateGlucose(Sam, Reading("6.7") with { Theme = aaps }, Start);
        _screen.Theme.Should().Be(aaps);
        _screen.UpdateGlucose(Alex, Reading("6.7") with { Theme = trio }, Start);
        _screen.Theme.Should().Be(trio);
        _screen.UpdateGlucose(Alex, null, Start.AddMinutes(1));
        _screen.Theme.Should().Be(trio);
    }

    [Fact]
    public void An_earlier_glucose_that_arrives_late_does_not_replace_a_newer_one()
    {
        _screen.UpdateGlucose(Alex, Reading("3.4"), Start.AddSeconds(5));
        _screen.UpdateGlucose(Alex, Reading("6.7"), Start);

        _screen.People(_now).Single().Panel.Value.Should().Be("3.4");
    }

    [Fact]
    public void A_critical_alert_takes_the_remote_for_a_minute_and_then_stays_as_a_pill_until_it_ends()
    {
        var alert = Alert();

        Show(alert).Cards.Should().ContainSingle().Which.Should().Match<AlertCard>(c => c.Large && c.Selected == CardChoice.Hide);
        After(59).HoldsRemote.Should().BeTrue();

        var later = After(1);
        later.HoldsRemote.Should().BeFalse();
        later.Cards.Should().BeEmpty();
        later.Pills.Should().ContainSingle().Which.Alert.Should().Be(alert);

        _screen.Update(Alex, [], _now);
        _screen.View(_now).Pills.Should().BeEmpty();
    }

    [Fact]
    public void A_warning_is_a_small_card_for_fifteen_seconds_that_leaves_the_remote_alone()
    {
        var view = Show(Alert(AlertSeverity.Warning));

        view.Cards.Should().ContainSingle().Which.Should().Match<AlertCard>(c => !c.Large && c.Selected == null);
        After(5);
        Press(RemoteKey.Back).Should().BeFalse("the key belongs to what is playing");
        After(9.9).Cards.Should().ContainSingle();
        var after = After(0.1);
        after.Should().BeEquivalentTo(new ScreenView([], []) { Passed = after.Passed });
        after.Passed.Should().ContainSingle("it is still active").Which.Selected.Should().BeNull();
    }

    [Theory]
    [InlineData(AlertSeverity.Info, AlertSeverity.Info, false, false)]
    [InlineData(AlertSeverity.Info, AlertSeverity.Info, true, true)]
    [InlineData(AlertSeverity.Warning, AlertSeverity.Warning, false, true)]
    [InlineData(AlertSeverity.Critical, AlertSeverity.Warning, false, false)]
    [InlineData(AlertSeverity.Critical, AlertSeverity.Warning, true, true)]
    [InlineData(AlertSeverity.Critical, AlertSeverity.Critical, false, true)]
    public void An_alert_shows_from_the_chosen_severity_or_when_its_rule_names_the_TV(
        AlertSeverity from, AlertSeverity severity, bool requested, bool shows)
    {
        _screen.Settings = new AlertScreenSettings(from);

        Show(Alert(severity, requested: requested)).Cards.Should().HaveCount(shows ? 1 : 0);
    }

    [Theory]
    [InlineData(RemoteKey.Back)]
    [InlineData(RemoteKey.Ok)]
    public void Hiding_an_alert_lasts_until_it_ends_and_says_only_that_it_was_seen(RemoteKey key)
    {
        var alert = Alert();
        Show(alert);
        _screen.TakeRequests();
        After(2);

        Press(key).Should().BeTrue();

        _screen.TakeRequests().Should().Equal(new ReportSeen(alert.Key));
        After(3600 - 2);
        Show(alert).Should().BeEquivalentTo(new ScreenView([], []));

        _screen.Update(Alex, [], _now);
        Show(alert).Cards.Should().ContainSingle("it ended and started again");
    }

    [Theory]
    [InlineData(AlertSeverity.Warning, AlertSeverity.Critical, true)]
    [InlineData(AlertSeverity.Critical, AlertSeverity.Critical, true)]
    [InlineData(AlertSeverity.Critical, AlertSeverity.Warning, false)]
    [InlineData(AlertSeverity.Warning, AlertSeverity.Warning, false)]
    public void After_an_alert_is_hidden_only_a_critical_or_more_serious_one_of_the_same_person_appears(
        AlertSeverity hidden, AlertSeverity next, bool appears)
    {
        _screen.Follow(Sam, "Sam", _now);
        var first = Alert(AlertSeverity.Critical);
        Show(first);
        After(2);
        Press(RemoteKey.Back);
        first = first with { Severity = hidden };

        CardsOf(Show(first, Alert(next))).Should().HaveCount(appears ? 1 : 0);
        CardsOf(Show(Alert(next, Sam))).Should().HaveCount(appears ? 2 : 1, "what was hidden was Alex's");
    }

    [Fact]
    public void Hiding_one_of_two_critical_alerts_leaves_the_other_with_the_remote_and_its_own_sound()
    {
        var (noData, urgentLow) = (Alert(startedMinutesAgo: 20), Alert());
        Show(noData);
        After(2);
        Press(RemoteKey.Back);
        _screen.TakeRequests();

        Show(noData, urgentLow).Cards.Should().ContainSingle()
            .Which.Should().Match<AlertCard>(c => c.Alert == urgentLow && c.Selected == CardChoice.Hide);
        _screen.TakeRequests().Should().Equal(new PlaySound(urgentLow.Key));

        After(2);
        Press(RemoteKey.Back);
        Show(noData, urgentLow).Should().BeEquivalentTo(new ScreenView([], []));
    }

    [Fact]
    public void Acknowledging_takes_a_step_to_the_right_first_and_asks_the_site_for_everyone()
    {
        var alert = Alert();
        Show(alert);
        _screen.TakeRequests();
        After(2);

        Press(RemoteKey.Right);
        _screen.View(_now).Cards.Single().Selected.Should().Be(CardChoice.Acknowledge);
        Press(RemoteKey.Left);
        Press(RemoteKey.Right);
        Press(RemoteKey.Ok);

        _screen.TakeRequests().Should().Equal(new Acknowledge(alert.Key));
        Show(alert).Should().BeEquivalentTo(new ScreenView([], []), "the card goes at once, not when the site answers");
    }

    [Fact]
    public void Back_hides_and_never_acknowledges()
    {
        var alert = Alert();
        Show(alert);
        _screen.TakeRequests();
        After(2);
        Press(RemoteKey.Right);

        Press(RemoteKey.Back);

        _screen.TakeRequests().Should().Equal(new ReportSeen(alert.Key));
    }

    [Fact]
    public void An_acknowledgement_that_did_not_go_through_puts_the_card_back_and_says_so()
    {
        var alert = Alert();
        Show(alert);
        After(50);
        Press(RemoteKey.Right);
        Press(RemoteKey.Ok);
        _screen.TakeRequests();

        _screen.AcknowledgeFailed(alert.Key);

        var card = After(20).Cards.Should().ContainSingle().Subject;
        (card.AcknowledgeFailed, card.Selected).Should().Be((true, CardChoice.Hide));
        _screen.TakeRequests().Should().Equal([new PlaySound(alert.Key)], "nobody has answered it yet");
    }

    [Fact]
    public void An_alert_that_goes_on_after_its_acknowledgement_comes_back()
    {
        var alert = Alert();
        Show(alert);
        After(2);
        Press(RemoteKey.Right);
        Press(RemoteKey.Ok);
        var pressed = _now;
        _screen.Acknowledged(alert.Key, _now);

        After(1);
        _screen.Update(alert.Key.Person, [alert], _now, askedAt: pressed);
        After(0).Cards.Should().BeEmpty("the site was asked before it took the acknowledgement");

        _screen.Update(alert.Key.Person, [alert], _now);
        After(0).Cards.Should().ContainSingle().Which.AcknowledgeFailed.Should().BeTrue();
    }

    [Fact]
    public void A_TV_that_may_not_acknowledge_for_everyone_offers_only_to_hide()
    {
        var alert = Alert(canAcknowledge: false);
        Show(alert);
        _screen.TakeRequests();
        After(2);

        Press(RemoteKey.Right);
        Press(RemoteKey.Ok);

        _screen.TakeRequests().Should().Equal(new ReportSeen(alert.Key));
    }

    [Fact]
    public void A_choice_that_is_taken_away_while_it_is_selected_is_not_carried_out()
    {
        var alert = Alert();
        Show(alert);
        After(2);
        Press(RemoteKey.Right);
        _screen.TakeRequests();

        Show(alert with { CanAcknowledge = false }).Cards.Single().Selected.Should().Be(CardChoice.Hide);
        Press(RemoteKey.Ok);

        _screen.TakeRequests().Should().Equal(new ReportSeen(alert.Key));
    }

    [Fact]
    public void A_press_in_the_first_second_answers_nothing_and_does_not_reach_what_is_playing()
    {
        var alert = Alert();
        Show(alert);
        _screen.TakeRequests();

        After(0.9);
        Press(RemoteKey.Ok).Should().BeTrue();
        CardsOf(_screen.View(_now)).Should().Equal(alert.Key);

        _screen.Release(RemoteKey.Ok, _now);
        After(0.2);
        Press(RemoteKey.Ok);
        _screen.View(_now).Cards.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_key_held_from_the_first_second_on_answers_nothing_until_it_is_let_go(bool releasesBetweenRepeats)
    {
        var alert = Alert();
        Show(alert);
        for (var held = 0; held < 30; held++)
        {
            After(0.06);
            if (releasesBetweenRepeats)
                _screen.Release(RemoteKey.Ok, _now);
            After(0.04);
            Press(RemoteKey.Ok).Should().BeTrue();
        }

        CardsOf(_screen.View(_now)).Should().Equal(alert.Key);

        _screen.Release(RemoteKey.Ok, _now);
        After(0.2);
        Press(RemoteKey.Ok);
        _screen.View(_now).Cards.Should().BeEmpty();
    }

    [Fact]
    public void A_key_pressed_too_early_works_again_after_a_moment_on_a_remote_that_tells_no_release()
    {
        Show(Alert());
        After(0.5);
        Press(RemoteKey.Back);

        After(1);
        Press(RemoteKey.Back);

        _screen.View(_now).Cards.Should().BeEmpty();
    }

    [Fact]
    public void An_alert_that_starts_while_the_display_is_off_has_its_card_and_sound_when_it_is_on_again()
    {
        var alert = Alert();
        _screen.Watch(displayOn: false, _now, _now).Should().BeFalse();
        Show(alert).Should().BeEquivalentTo(new ScreenView([], []));
        After(300);
        _screen.TakeRequests().Should().BeEmpty();

        _screen.Watch(displayOn: true, _now, _now).Should().BeTrue();
        After(1);
        Show(alert).HoldsRemote.Should().BeTrue();
        _screen.TakeRequests().Should().Equal(new PlaySound(alert.Key));
    }

    [Fact]
    public void A_card_the_display_went_off_on_before_it_was_seen_starts_over()
    {
        var alert = Alert();
        Show(alert);
        _screen.Watch(displayOn: false, _now, _now);
        After(300);
        _screen.Watch(displayOn: true, _now, _now);

        Show(alert).Cards.Should().ContainSingle();
    }

    [Fact]
    public void A_warning_over_art_stays_until_the_art_is_off_and_someone_had_time_to_read_it()
    {
        _screen.ArtMode = true;
        var alert = Alert(AlertSeverity.Warning);
        Show(alert);
        for (var i = 0; i < 60; i++)
            CardsOf(After(10)).Should().Equal(alert.Key);

        _screen.ArtMode = false;
        After(14).Cards.Should().ContainSingle();
        After(1).Cards.Should().BeEmpty();
        _screen.ArtMode = true;
        After(1).Cards.Should().BeEmpty("it was already there to read");
    }

    [Fact]
    public void A_warning_over_art_is_back_after_the_display_was_off_and_goes_when_the_alert_is_over()
    {
        _screen.ArtMode = true;
        var alert = Alert(AlertSeverity.Warning);
        Show(alert);
        _screen.Drawn(alert.Key);
        _screen.Watch(displayOn: false, _now, _now);
        After(300);
        _screen.Watch(displayOn: true, _now, _now);

        CardsOf(Show(alert)).Should().Equal(alert.Key);
        _screen.Update(Alex, [], _now);
        After(0).Cards.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_warning_over_art_is_back_after_its_site_was_out_of_reach(bool stillArt)
    {
        _screen.ArtMode = true;
        var alert = Alert(AlertSeverity.Warning);
        Show(alert);
        for (var i = 0; i < 17; i++)
            After(60);
        _screen.View(_now).Cards.Should().BeEmpty();

        _screen.ArtMode = stillArt;
        CardsOf(Show(alert)).Should().Equal(alert.Key);
        After(20).Cards.Should().HaveCount(stillArt ? 1 : 0);
    }

    [Fact]
    public void Someone_new_comes_after_the_others_and_leaves_them_their_colors()
    {
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var screen = new AlertScreen(new AlertScreenSettings());
        foreach (var person in new[] { a, b, c })
            screen.Follow(person, "Someone", _now);
        screen.UpdateGlucose(b, Reading("6.7") with { Theme = Theme.Of("classic", null) }, _now);

        screen.Unfollow(a);
        screen.Follow(d, "Someone", _now);
        screen.UpdateGlucose(d, Reading("6.7") with { Theme = Theme.Nocturne }, _now);

        screen.People(_now).Select(p => p.Person).Should().Equal(b, c, d);
        screen.Theme.Should().Be(Theme.Of("classic", null));
    }

    [Fact]
    public void A_critical_alert_over_art_still_becomes_a_pill_after_a_minute()
    {
        _screen.ArtMode = true;
        Show(Alert());

        var view = After(60);

        (view.Cards.Count, view.Pills.Count).Should().Be((0, 1));
    }

    [Fact]
    public void After_a_pause_only_what_the_site_says_since_then_shows()
    {
        var alert = Alert();
        _screen.Watch(displayOn: true, _now, _now).Should().BeFalse();
        Show(alert);
        var askedBefore = _now;

        // The TV slept for eight hours, for which its other clock stood still.
        After(1);
        _screen.Watch(displayOn: true, _now.AddHours(8), _now).Should().BeTrue();
        _screen.View(_now).Should().BeEquivalentTo(new ScreenView([], []));
        _screen.Update(Alex, [alert], _now, askedBefore);
        _screen.View(_now).Should().BeEquivalentTo(new ScreenView([], []), "that answer can be from before");

        CardsOf(Show(alert)).Should().Equal(alert.Key);
        _screen.Watch(displayOn: true, _now.AddHours(8).AddSeconds(1), _now).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void An_alert_that_opens_again_after_an_answer_shows_unless_it_was_hidden_here(bool hidden, int cards)
    {
        var alert = Alert();
        Show(alert);
        After(2);
        if (hidden)
            Press(RemoteKey.Back);

        Show(alert with { Answered = true }).Should().BeEquivalentTo(new ScreenView([], []));
        After(600);

        var view = Show(alert);
        view.Cards.Should().HaveCount(cards).And.OnlyContain(c => !c.AcknowledgeFailed);
    }

    [Fact]
    public void An_acknowledged_alert_that_opens_again_is_a_new_one_and_no_failure()
    {
        var alert = Alert();
        Show(alert);
        After(2);
        Press(RemoteKey.Right);
        Press(RemoteKey.Ok);
        _screen.Acknowledged(alert.Key, _now);
        After(1);
        Show(alert with { Answered = true }).Cards.Should().BeEmpty();
        After(600);

        Show(alert).Cards.Should().ContainSingle().Which.AcknowledgeFailed.Should().BeFalse();
    }

    [Fact]
    public void A_site_that_ended_its_link_is_named_for_a_minute_from_when_the_display_is_on()
    {
        Show(Alert());
        _screen.Watch(displayOn: false, _now, _now);
        _screen.LinkEnded(Alex);
        _screen.LinkEnded(Alex);
        After(3600).Ended.Should().BeEmpty();

        _screen.Watch(displayOn: true, _now, _now);
        var view = After(1);
        (view.Cards, view.HoldsRemote).Should().BeEquivalentTo((Array.Empty<AlertCard>(), false));
        view.Ended.Should().Equal("Alex");
        After(59).Ended.Should().ContainSingle();
        After(1).Ended.Should().BeEmpty();
    }

    [Fact]
    public void The_next_card_to_take_the_remote_starts_over_on_Hide_and_ignores_the_first_second_too()
    {
        _screen.Follow(Sam, "Sam", _now);
        var (first, second) = (Alert(startedMinutesAgo: 5), Alert(person: Sam));
        CardsOf(Show(first, second)).Should().Equal(first.Key, second.Key);
        After(2);
        Press(RemoteKey.Right);
        Press(RemoteKey.Back);

        var next = _screen.View(_now).Cards.Should().ContainSingle().Subject;
        (next.Alert.Key, next.Selected).Should().Be((second.Key, CardChoice.Hide));
        Press(RemoteKey.Back);
        _screen.View(_now).Cards.Should().ContainSingle("the same press may repeat");
    }

    [Fact]
    public void The_most_serious_card_is_on_top_and_has_the_remote()
    {
        _screen.Follow(Sam, "Sam", _now);
        var (warning, critical) = (Alert(AlertSeverity.Warning, startedMinutesAgo: 30), Alert(person: Sam));

        var view = Show(warning, critical);

        view.Cards.Select(c => (c.Alert.Key, c.PersonName, c.Selected)).Should().Equal(
            (critical.Key, "Sam", CardChoice.Hide), (warning.Key, "Alex", null));
    }

    [Fact]
    public void One_person_is_not_named()
    {
        Show(Alert()).Cards.Single().PersonName.Should().BeNull();
    }

    [Theory]
    [InlineData(true, AlertSeverity.Critical, true)]
    [InlineData(false, AlertSeverity.Critical, false)]
    [InlineData(true, AlertSeverity.Warning, false)]
    public void Only_a_critical_alert_sounds_unless_the_sound_is_off(bool on, AlertSeverity severity, bool sounds)
    {
        _screen.Settings = new AlertScreenSettings(Sound: on);
        var alert = Alert(severity);

        Show(alert);
        After(4);
        Show(alert);

        _screen.TakeRequests().Should().Equal(sounds ? [new PlaySound(alert.Key)] : []);
    }

    private int SoundsIn(int seconds)
    {
        for (var i = 0; i < seconds; i++)
            After(1);
        return _screen.TakeRequests().OfType<PlaySound>().Count();
    }

    [Fact]
    public void The_sound_comes_again_while_a_large_card_is_up_and_not_once_it_is_a_pill()
    {
        // Two alerts at once still make one sound at a time.
        Show(Alert(), Alert());
        _screen.TakeRequests();

        SoundsIn(59).Should().Be(11);
        SoundsIn(60).Should().Be(0);
    }

    [Fact]
    public void Hiding_an_alert_or_turning_the_sound_off_ends_the_sound()
    {
        Show(Alert());
        SoundsIn(6).Should().Be(2);
        _screen.Settings = new AlertScreenSettings(Sound: false);
        SoundsIn(10).Should().Be(0);
        _screen.Settings = new AlertScreenSettings();
        SoundsIn(6).Should().BePositive();

        Press(RemoteKey.Back).Should().BeTrue();
        _screen.TakeRequests();
        SoundsIn(10).Should().Be(0);
    }

    [Fact]
    public void The_site_is_told_once_that_an_alert_was_shown_and_again_when_a_sound_follows()
    {
        var alert = Alert();
        Show(alert);
        _screen.TakeRequests();

        _screen.Drawn(alert.Key);
        _screen.Drawn(alert.Key);
        _screen.Sounded(alert.Key);
        _screen.Sounded(alert.Key);

        _screen.TakeRequests().Should().Equal(new ReportShown(alert.Key, false), new ReportShown(alert.Key, true));
    }

    [Fact]
    public void An_alert_that_was_only_heard_is_not_reported_as_shown()
    {
        var alert = Alert();
        Show(alert);
        _screen.TakeRequests();

        _screen.Sounded(alert.Key);
        _screen.TakeRequests().Should().BeEmpty();

        _screen.Drawn(alert.Key);
        _screen.TakeRequests().Should().Equal(new ReportShown(alert.Key, true));
    }

    [Fact]
    public void An_alert_that_became_more_serious_goes_on_in_the_same_place_as_a_large_card()
    {
        var alert = Alert(AlertSeverity.Warning);
        Show(alert);
        After(5);

        var view = Show(alert with { Severity = AlertSeverity.Critical });

        view.Cards.Should().ContainSingle().Which.Large.Should().BeTrue();
        _screen.TakeRequests().Should().Equal(new PlaySound(alert.Key));
    }

    [Fact]
    public void A_warning_that_left_the_screen_comes_back_when_it_becomes_critical()
    {
        var alert = Alert(AlertSeverity.Warning);
        Show(alert);
        After(120).Cards.Should().BeEmpty();

        Show(alert with { Severity = AlertSeverity.Critical }).Cards.Should().ContainSingle().Which.Large.Should().BeTrue();
    }

    [Fact]
    public void A_critical_alert_of_a_site_out_of_contact_stays_marked_until_the_site_answers()
    {
        var alert = Alert();
        Show(alert);

        After(119).Pills.Single().Stale.Should().BeFalse();
        After(1).Pills.Single().Stale.Should().BeTrue();
        After(8 * 3600).Pills.Should().ContainSingle().Which.Should().Match<AlertPill>(p => p.Stale && p.Alert == alert);

        Show(alert).Pills.Single().Stale.Should().BeFalse();
        _screen.Update(Alex, [], _now);
        _screen.View(_now).Pills.Should().BeEmpty();
    }

    [Fact]
    public void A_critical_alert_of_a_site_out_of_contact_leaves_when_the_link_ends()
    {
        Show(Alert());
        After(3600).Pills.Should().ContainSingle();

        _screen.LinkEnded(Alex);

        var view = _screen.View(_now);
        view.Pills.Should().BeEmpty();
        view.Ended.Should().Equal("Alex");
    }

    [Theory]
    [InlineData(14, 1)]
    [InlineData(15, 0)]
    public void A_warning_does_not_appear_long_after_the_last_contact(int minutes, int cards)
    {
        _screen.Settings = new AlertScreenSettings(AlertSeverity.Critical);
        Show(Alert(AlertSeverity.Warning));
        After(minutes * 60).Cards.Should().BeEmpty();

        _screen.Settings = new AlertScreenSettings();

        _screen.View(_now).Cards.Should().HaveCount(cards);
    }

    [Fact]
    public void What_was_hidden_before_a_restart_stays_hidden_until_it_ends()
    {
        var (hidden, ended, warning) = (Alert(), Guid.NewGuid(), Alert(AlertSeverity.Warning, Sam));
        _screen.Follow(Sam, "Sam", _now, [hidden.Key.Alert, ended]);
        hidden = hidden with { Key = hidden.Key with { Person = Sam } };
        _screen.HiddenOf(Sam).Should().BeEquivalentTo([hidden.Key.Alert, ended], "the site has not said yet what is active");

        Show(hidden, warning).Cards.Should().BeEmpty();
        _screen.TakeRequests().Should().BeEmpty();
        _screen.HiddenOf(Sam).Should().Equal(hidden.Key.Alert);

        Show(warning).Cards.Should().ContainSingle();
        _screen.HiddenOf(Sam).Should().BeEmpty();
        Show(hidden).Cards.Should().ContainSingle();
    }

    [Fact]
    public void A_person_no_longer_followed_leaves_the_screen_with_their_alerts()
    {
        var alert = Alert();
        Show(alert);

        _screen.Unfollow(Alex);

        Show(alert).Should().BeEquivalentTo(new ScreenView([], []));
    }
}
