using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class ClockScreenStatusTests
{
    private static readonly DateTime Now = new(2026, 11, 22, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime JustInside = Now - ClockScreenStatus.PresenceWindow;
    private static readonly DateTime JustOutside = JustInside - TimeSpan.FromTicks(1);

    [Fact]
    public void A_face_no_screen_has_opened_reads_never()
    {
        var status = ClockScreenStatus.At(null, null, Now);

        status.State.Should().Be(ClockScreenState.Never);
        status.LastSeenAt.Should().BeNull();
    }

    [Fact]
    public void A_visible_heartbeat_at_the_edge_of_the_window_reads_on()
    {
        ClockScreenStatus.At(JustInside, JustInside, Now).State.Should().Be(ClockScreenState.On);
    }

    [Fact]
    public void A_visible_heartbeat_past_the_window_with_a_recent_hidden_one_reads_asleep()
    {
        ClockScreenStatus.At(Now, JustOutside, Now).State.Should().Be(ClockScreenState.Asleep);
    }

    [Fact]
    public void A_hidden_heartbeat_at_the_edge_of_the_window_with_no_visible_one_reads_asleep()
    {
        ClockScreenStatus.At(JustInside, null, Now).State.Should().Be(ClockScreenState.Asleep);
    }

    [Fact]
    public void A_heartbeat_past_the_window_reads_away_with_when_it_was_seen()
    {
        var status = ClockScreenStatus.At(JustOutside, JustOutside, Now);

        status.State.Should().Be(ClockScreenState.Away);
        status.LastSeenAt.Should().Be(JustOutside);
    }

    [Fact]
    public void A_hidden_heartbeat_after_a_visible_one_reads_asleep_at_once()
    {
        var visible = Now - TimeSpan.FromSeconds(10);

        ClockScreenStatus.At(Now, visible, Now).State.Should().Be(ClockScreenState.Asleep);
    }

    [Fact]
    public void The_last_seen_time_is_the_later_of_the_two()
    {
        var hidden = JustOutside - TimeSpan.FromSeconds(10);

        var status = ClockScreenStatus.At(hidden, JustOutside, Now);

        status.State.Should().Be(ClockScreenState.Away);
        status.LastSeenAt.Should().Be(JustOutside);
    }

    public static TheoryData<string, int?, int?, bool, bool> Heartbeats => new()
    {
        // seconds before now of last seen, of last visible; the heartbeat's visibility; whether it is due
        { "a first visible one", null, null, true, true },
        { "a first hidden one", null, null, false, true },
        { "a visible one inside the interval", 30, 30, true, false },
        { "a visible one past the interval", 61, 61, true, true },
        { "a hidden one inside the interval", 30, null, false, false },
        { "a hidden one past the interval", 61, null, false, true },
        { "a hidden one just after a visible one", 10, 10, false, true },
        { "a visible one just after a hidden one", 10, 20, true, true },
        { "a visible one at the interval's edge", 60, 60, true, false },
        { "a hidden one 3 s after a visible one", 3, 3, false, false },
        { "a hidden one 9 s after a visible one", 9, 9, false, false },
        { "a visible one 3 s after a hidden one", 3, 20, true, false },
        { "a visible one 10 s after a hidden one, never visible before", 10, null, true, true },
        { "a visible one 3 s after a hidden one, never visible before", 3, null, true, false },
    };

    [Theory]
    [MemberData(nameof(Heartbeats))]
    public void A_heartbeat_is_due_when_it_changes_the_state_or_its_interval_has_passed(
        string _, int? seenSecondsAgo, int? visibleSecondsAgo, bool visible, bool due)
    {
        DateTime? Ago(int? seconds) => seconds is { } s ? Now - TimeSpan.FromSeconds(s) : null;

        ClockScreenStatus.HeartbeatDue(Ago(seenSecondsAgo), Ago(visibleSecondsAgo), visible, Now).Should().Be(due);
    }

    [Fact]
    public void The_state_is_written_by_name()
    {
        var json = JsonSerializer.Serialize(ClockScreenStatus.At(JustInside, null, Now));

        json.Should().Contain("\"Asleep\"");
    }
}
