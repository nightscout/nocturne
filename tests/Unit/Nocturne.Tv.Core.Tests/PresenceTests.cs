using FluentAssertions;
using Nocturne.Tv.Core.Speech;
using Xunit;

namespace Nocturne.Tv.Core.Tests;

[Trait("Category", "Unit")]
public class PresenceTests
{
    private readonly Presence _presence = new();
    private DateTimeOffset _now = new(2026, 12, 29, 21, 0, 0, TimeSpan.Zero);

    public PresenceTests() => _presence.Opened(_now);

    /// <summary>What the TV says for some seconds, and what counts after that.</summary>
    private bool After(int seconds, bool inFront, bool isAlerting = false)
    {
        for (var i = 0; i < seconds; i++)
        {
            _now = _now.AddSeconds(1);
            _presence.Take(inFront, isAlerting, _now);
        }

        return _presence.IsInFront;
    }

    private (bool IsInFront, Viewer Viewer) State => (_presence.IsInFront, _presence.ViewerAt(false, _now));

    [Fact]
    public void Someone_asks_for_a_moment_after_a_key_also_during_an_alert()
    {
        _presence.Used(_now.AddSeconds(1));
        _presence.ViewerAt(true, _now.AddSeconds(19)).Should().Be(Viewer.Asks, "the glucose can still come");
        _now = _now.AddSeconds(20);
        _presence.ViewerAt(false, _now).Should().Be(Viewer.Here);
        _presence.ViewerAt(true, _now).Should().Be(Viewer.Unknown);
        _presence.Used(_now);
        _presence.ViewerAt(true, _now.AddSeconds(1)).Should().Be(Viewer.Asks);
        _presence.ViewerAt(true, _now.AddSeconds(2)).Should().Be(Viewer.Unknown);
    }

    [Fact]
    public void The_screen_is_left_once_the_tv_says_it_twice()
    {
        After(4, true).Should().BeTrue();
        After(1, false).Should().BeTrue();
        After(1, false).Should().BeFalse();
        After(1, true).Should().BeFalse();
        After(1, true).Should().BeTrue();
    }

    [Fact]
    public void A_tv_that_never_says_that_it_is_in_front_is_not_believed()
    {
        After(60, false).Should().BeTrue();
        _presence.Learns(_now).Should().BeFalse("it was asked for long enough");
        _presence.Wake(_now.AddHours(1));
        After(2, false).Should().BeTrue();
    }

    [Fact]
    public void What_was_there_before_does_not_count_while_the_app_opens()
    {
        After(4, true);
        After(4, false).Should().BeFalse();
        _presence.Opened(_now);
        After(2, false).Should().BeTrue();
        After(2, true).Should().BeTrue();
    }

    [Fact]
    public void During_an_alert_it_is_not_sure_until_the_tv_says_twice_after_it_where_the_screen_is()
    {
        After(20, true);
        State.Viewer.Should().Be(Viewer.Here);
        After(1, false);
        After(10, true, isAlerting: true).Should().BeTrue();
        State.Viewer.Should().Be(Viewer.Unknown, "an alert over a film also counts as the app");
        After(1, false);
        State.Should().Be((true, Viewer.Unknown));
        After(1, false);
        State.Should().Be((false, Viewer.Here));
        After(10, true, isAlerting: true).Should().BeFalse();
        _presence.Used(_now);
        State.Should().Be((true, Viewer.Asks), "someone pressed a key on it");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_a_time_without_asking_the_screen_is_silent_until_the_tv_says_where_it_is(bool inFront)
    {
        After(2, true);
        _now = _now.AddHours(1);
        _presence.Wake(_now);
        State.Should().Be((false, Viewer.Unknown));
        After(1, inFront).Should().BeFalse();
        After(1, inFront).Should().Be(inFront);
    }

    [Fact]
    public void What_the_tv_said_just_now_still_counts()
    {
        After(4, true);
        _presence.Wake(_now.AddSeconds(1));
        _presence.IsInFront.Should().BeTrue();
    }

    [Fact]
    public void The_tv_is_asked_while_the_app_opens_and_until_it_has_told()
    {
        _presence.Learns(_now.AddSeconds(30)).Should().BeTrue();
        After(1, true);
        _presence.Learns(_now.AddSeconds(1)).Should().BeTrue();
        _presence.Learns(_now.AddSeconds(30)).Should().BeFalse();
    }
}
