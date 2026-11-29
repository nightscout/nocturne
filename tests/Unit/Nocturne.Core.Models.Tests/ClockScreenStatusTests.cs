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
    public void A_face_on_two_screens_one_asleep_reads_on()
    {
        var hiddenScreen = Now;
        var visibleScreen = Now - TimeSpan.FromSeconds(50);

        ClockScreenStatus.At(hiddenScreen, visibleScreen, Now).State.Should().Be(ClockScreenState.On);
    }

    [Fact]
    public void The_state_is_written_by_name()
    {
        var json = JsonSerializer.Serialize(ClockScreenStatus.At(JustInside, null, Now));

        json.Should().Contain("\"Asleep\"");
    }
}
