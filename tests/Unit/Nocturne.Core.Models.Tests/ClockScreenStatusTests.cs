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

    private static readonly Guid Bedside = Guid.NewGuid();
    private static readonly Guid Phone = Guid.NewGuid();

    private static ClockScreenStatus Read(params ClockScreenHeartbeat[] screens) =>
        ClockScreenStatus.At(screens.Max(s => s.At), screens, Now);

    private static DateTime Ago(int seconds) => Now - TimeSpan.FromSeconds(seconds);

    [Fact]
    public void A_face_no_screen_has_opened_reads_never()
    {
        var status = ClockScreenStatus.At(null, [], Now);

        status.State.Should().Be(ClockScreenState.Never);
        status.LastSeenAt.Should().BeNull();
    }

    [Theory]
    [InlineData(true, ClockScreenState.On, 1)]
    [InlineData(false, ClockScreenState.Asleep, 0)]
    public void A_heartbeat_at_the_edge_of_the_window_counts(bool visible, ClockScreenState state, int on)
    {
        var status = Read(new ClockScreenHeartbeat(Bedside, JustInside, visible));

        status.State.Should().Be(state);
        status.ScreensOn.Should().Be(on);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_heartbeat_past_the_window_reads_away_with_when_it_was_seen(bool visible)
    {
        var status = Read(new ClockScreenHeartbeat(Bedside, JustOutside, visible));

        status.State.Should().Be(ClockScreenState.Away);
        status.ScreensOn.Should().Be(0);
        status.LastSeenAt.Should().Be(JustOutside);
    }

    [Fact]
    public void A_face_last_seen_before_its_screens_were_kept_reads_away()
    {
        ClockScreenStatus.At(Now, [], Now).State.Should().Be(ClockScreenState.Away);
    }

    [Fact]
    public void A_newer_hidden_screen_does_not_hide_one_that_shows_the_face()
    {
        var status = Read(
            new ClockScreenHeartbeat(Bedside, Ago(40), true), new ClockScreenHeartbeat(Phone, Now, false));

        status.State.Should().Be(ClockScreenState.On);
        status.ScreensOn.Should().Be(1);
        status.LastSeenAt.Should().Be(Now);
    }

    [Fact]
    public void A_screen_that_stopped_reporting_leaves_the_hidden_one_asleep()
    {
        Read(new ClockScreenHeartbeat(Bedside, JustOutside, true), new ClockScreenHeartbeat(Phone, Now, false))
            .State.Should().Be(ClockScreenState.Asleep);
    }

    [Theory]
    [InlineData(30, true, true, false)]
    [InlineData(110, true, true, false)]
    [InlineData(111, true, true, true)]
    [InlineData(30, false, false, false)]
    [InlineData(111, false, false, true)]
    [InlineData(9, true, false, false)]
    [InlineData(10, true, false, true)]
    [InlineData(9, false, true, false)]
    [InlineData(10, false, true, true)]
    public void One_screens_heartbeat_is_written_when_it_changes_the_state_or_its_interval_has_passed(
        int secondsAgo, bool was, bool visible, bool written)
    {
        var kept = ClockScreenStatus.Record(
            Ago(secondsAgo), [new ClockScreenHeartbeat(Bedside, Ago(secondsAgo), was)],
            new ClockScreenHeartbeat(Bedside, Now, visible));

        if (written)
            kept.Should().Equal(new ClockScreenHeartbeat(Bedside, Now, visible));
        else
            kept.Should().BeNull();
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    public void A_new_screen_waits_for_the_faces_write_floor(int secondsAgo, bool written)
    {
        var bedside = new ClockScreenHeartbeat(Bedside, Ago(secondsAgo), true);

        var kept = ClockScreenStatus.Record(bedside.At, [bedside], new ClockScreenHeartbeat(Phone, Now, false));

        (kept is not null).Should().Be(written);
        if (written)
            kept.Should().Equal(bedside, new ClockScreenHeartbeat(Phone, Now, false));
    }

    [Fact]
    public void A_heartbeat_with_no_screen_id_is_one_screen_of_its_own()
    {
        var unnamed = new ClockScreenHeartbeat(null, Ago(20), true);
        var beat = new ClockScreenHeartbeat(Phone, Now, true);

        ClockScreenStatus.Record(Ago(20), [unnamed], beat).Should().BeEquivalentTo([unnamed, beat]);
        ClockScreenStatus.Record(Ago(20), [unnamed], beat with { Screen = null }).Should().BeNull();
    }

    [Fact]
    public void A_write_drops_the_screens_past_the_window()
    {
        var beat = new ClockScreenHeartbeat(Phone, Now, false);

        ClockScreenStatus.Record(Ago(20), [new ClockScreenHeartbeat(Bedside, JustOutside, true)], beat)
            .Should().Equal(beat);
    }

    private static ClockScreenHeartbeat[] Full(bool visible) =>
        Enumerable.Range(0, ClockScreenStatus.MaxScreens)
            .Select(i => new ClockScreenHeartbeat(Guid.NewGuid(), Ago(20 + i), visible))
            .ToArray();

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void A_full_face_drops_its_oldest_screen_for_a_new_one(bool held, bool visible)
    {
        var full = Full(held);
        var beat = new ClockScreenHeartbeat(Phone, Now, visible);

        ClockScreenStatus.Record(Ago(20), full, beat).Should().BeEquivalentTo([beat, .. full[..^1]]);
    }

    [Fact]
    public void A_full_face_of_showing_screens_does_not_take_a_hidden_one()
    {
        ClockScreenStatus.Record(Ago(20), Full(visible: true), new ClockScreenHeartbeat(Phone, Now, false))
            .Should().BeNull();
    }

    /// <summary>
    /// Screens that load together, as after a power cut, stay in step, so each round of polls falls
    /// within one write floor and the same screen is always first.
    /// </summary>
    [Theory]
    [InlineData(4, 0)]
    [InlineData(1, 3)]
    public void Screens_that_poll_in_step_are_all_counted_once_each_had_a_turn(int showing, int hidden)
    {
        var ids = Enumerable.Range(0, showing + hidden).Select(_ => Guid.NewGuid()).ToArray();
        DateTime? seen = null;
        IReadOnlyList<ClockScreenHeartbeat> screens = [];

        for (var round = 0; round < 60; round++)
        {
            var start = Now + TimeSpan.FromSeconds(30 * round);
            for (var i = 0; i < ids.Length; i++)
            {
                // The hidden ones come first, and poll each minute.
                if (i < hidden && round % 2 == 1)
                    continue;
                var beat = new ClockScreenHeartbeat(ids[i], start + TimeSpan.FromSeconds(i), i >= hidden);
                if (ClockScreenStatus.Record(seen, screens, beat) is { } kept)
                    (seen, screens) = (beat.At, kept);
            }

            if (round >= 6)
                ClockScreenStatus.At(seen, screens, start + TimeSpan.FromSeconds(29)).ScreensOn
                    .Should().Be(showing, "round {0}", round);
        }
    }

    [Fact]
    public void The_state_is_written_by_name()
    {
        var json = JsonSerializer.Serialize(Read(new ClockScreenHeartbeat(Bedside, JustInside, false)));

        json.Should().Contain("\"Asleep\"");
    }
}
