using FluentAssertions;
using Nocturne.Tv.Core.Alerts;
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
        After(0.1).Should().BeEquivalentTo(new ScreenView([], []));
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
        _screen.TakeRequests().Should().BeEmpty("it already made its sound");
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

        After(0.1);
        Press(RemoteKey.Ok);
        _screen.View(_now).Cards.Should().BeEmpty();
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
    public void Only_a_critical_alert_sounds_once_unless_the_sound_is_off(bool on, AlertSeverity severity, bool sounds)
    {
        _screen.Settings = new AlertScreenSettings(Sound: on);
        var alert = Alert(severity);

        Show(alert);
        After(5);
        Show(alert);

        _screen.TakeRequests().Should().Equal(sounds ? [new PlaySound(alert.Key)] : []);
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
    public void A_site_out_of_contact_is_marked_and_then_its_alerts_leave_the_screen()
    {
        Show(Alert());

        After(119).Pills.Single().Stale.Should().BeFalse();
        After(1).Pills.Single().Stale.Should().BeTrue();
        After(13 * 60).Pills.Should().BeEmpty();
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
