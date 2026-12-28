using System.Collections.Concurrent;
using FluentAssertions;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Widget.Contracts.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Live;

[Trait("Category", "Unit")]
public class LiveSummaryConnectionTests
{
    [Fact]
    public async Task A_server_that_is_down_at_the_start_is_joined_when_it_comes_back()
    {
        await using var h = new LiveSummaryHarness();
        h.Hubs.DataUp = h.Hubs.AlarmUp = false;

        h.Live.Start();
        await h.AdvanceUntilAsync("seven attempts on each hub", () => h.Hubs.Data.Count >= 7 && h.Hubs.Alarm.Count >= 7);
        h.Live.IsConnected.Should().BeFalse();
        h.Connections.Should().BeEmpty();

        h.Hubs.DataUp = h.Hubs.AlarmUp = true;
        await h.AdvanceUntilAsync("both hubs to be joined", () => h.Live.IsConnected && h.Hubs.Alarm[^1].Joined);

        h.Connections.Should().Equal(true);
    }

    [Fact]
    public async Task A_long_outage_ends_with_one_read_for_what_was_missed()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var before = h.Hubs.Data.Count;
        var reads = h.Source.Starts.Count;

        h.Hubs.DataUp = false;
        h.Hubs.Data[^1].Drop();
        await h.AdvanceUntilAsync("six failed attempts", () => h.Hubs.Data.Count >= before + 6);
        h.Live.IsConnected.Should().BeFalse();

        h.Source.Current = new() { Sgv = 90, Mills = 1 };
        h.ShownSgv.Should().Be(120);
        h.Hubs.DataUp = true;
        await h.AdvanceUntilAsync("the missed reading to be read", () => h.ShownSgv == 90);

        h.Live.IsConnected.Should().BeTrue();
        h.Connections.Should().Equal(true, false, true);
        await h.SettleAsync();
        h.Source.Starts.Should().HaveCount(reads + 1);
    }

    [Fact]
    public async Task Only_a_connection_that_held_for_a_minute_starts_the_waits_from_the_shortest_again()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var timers = new ConcurrentQueue<TimeSpan>();
        h.Clock.TimerCreated += timer => timers.Enqueue(timer.DueTime);

        for (var i = 0; i < 4; i++)
            await WaitAfterHoldingAsync(TimeSpan.FromSeconds(5));
        (await WaitAfterHoldingAsync(TimeSpan.FromSeconds(5))).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(30));
        (await WaitAfterHoldingAsync(LiveRetry.StableAfter)).Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(2));

        async Task<TimeSpan> WaitAfterHoldingAsync(TimeSpan held)
        {
            h.Clock.Advance(held);
            var made = h.Hubs.Data.Count;
            timers.Clear();
            h.Hubs.Data[^1].Drop();
            await h.AdvanceUntilAsync(
                "the next connection to be joined", () => h.Hubs.Data.Count > made && h.Live.IsConnected);

            // The rest are the limits of an attempt and a read, and the spacing of reads, which is 2 s or less.
            return timers.Where(due => due != LiveSummary.ReadLimit).Max();
        }
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("join")]
    public async Task An_attempt_that_never_answers_is_given_up_and_made_again(string step)
    {
        await using var h = new LiveSummaryHarness();
        var never = new TaskCompletionSource().Task;
        if (step == "connect")
            h.Hubs.Connecting = never;
        else
            h.Hubs.Answering = never;

        h.Live.Start();
        await Eventually.UntilAsync(
            "the attempt to hang",
            () => h.Hubs.Data is [{ } hub, ..] && (step == "connect" ? hub.StartAsked : hub.JoinAsked));
        h.Hubs.Connecting = h.Hubs.Answering = Task.CompletedTask;
        await h.AdvanceUntilAsync("the next attempt to be joined", () => h.Live.IsConnected);

        h.Hubs.Data.Should().HaveCount(2);
        h.Hubs.Data[0].Disposed.Should().BeTrue();
        h.Log.Warnings.Should().Contain(w => w.Contains("data hub is not joined"));
    }

    [Fact]
    public async Task A_restart_during_a_join_connects_with_the_new_session_only()
    {
        await using var h = new LiveSummaryHarness();
        var answering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Hubs.Answering = answering.Task;
        h.Live.Start();
        await Eventually.UntilAsync("the join to be asked for", () => h.Hubs.Data is [{ JoinAsked: true }, ..]);
        var old = h.Hubs.Data[0];

        h.Source.Session = new LiveSession("https://two.example", "token-2");
        h.Hubs.Answering = Task.CompletedTask;
        await h.Live.RestartAsync();
        answering.SetResult();
        await h.AdvanceUntilAsync("the new session to be joined", () => h.Live.IsConnected);

        old.Disposed.Should().BeTrue();
        h.Hubs.Data[^1].Url.Should().Be("https://two.example/hubs/data");
        h.Hubs.Data[^1].JoinToken.Should().Be("token-2");
        h.Connections.Should().Equal(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_alarm_of_an_ended_session_is_dropped(bool restarted)
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var old = h.Hubs.Alarm[^1];

        await (restarted ? h.Live.RestartAsync() : h.Live.StopAsync());
        old.Raise("urgent_alarm", new { title = "Low", message = "55 mg/dL", level = 2 });

        h.Alarms.Should().BeEmpty();
    }

    [Fact]
    public async Task A_stop_is_done_when_it_returns_and_a_start_right_after_it_takes_effect()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var made = h.Hubs.Data.Count;

        var stopped = h.Live.StopAsync();
        h.Live.LastRead.Should().BeNull();
        h.Live.IsConnected.Should().BeFalse();
        h.Live.Start();

        await stopped;
        await h.AdvanceUntilAsync("the new session to be joined", () => h.Hubs.Data.Count > made && h.Live.IsConnected);
        h.Connections.Should().Equal(true, false, true);
    }

    [Fact]
    public async Task It_is_not_connected_until_the_groups_are_joined()
    {
        await using var h = new LiveSummaryHarness();
        var answering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Hubs.Answering = answering.Task;

        h.Live.Start();
        await Eventually.UntilAsync("the data hub to start", () => h.Hubs.Data is [{ Started: true }, ..]);
        (await Eventually.HoldsWithinAsync(() => h.Live.IsConnected, TimeSpan.FromMilliseconds(200))).Should().BeFalse();

        answering.SetResult();
        await Eventually.UntilAsync("the data hub to be joined", () => h.Live.IsConnected);
    }

    [Theory]
    [InlineData("Authorize")]
    [InlineData("Subscribe")]
    public async Task A_refused_join_is_not_connected_and_is_logged_and_tried_again(string refused)
    {
        await using var h = new LiveSummaryHarness();
        h.Hubs.Refused[refused] = true;

        h.Live.Start();
        await h.AdvanceUntilAsync("a third attempt", () => h.Hubs.Data.Count >= 3);

        h.Live.IsConnected.Should().BeFalse();
        h.Connections.Should().BeEmpty();
        h.Hubs.Data.Take(2).Should().OnlyContain(hub => hub.Disposed);
        h.Log.Warnings.Where(w => w.Contains("data hub") && w.Contains("refused")).Should().ContainSingle();

        h.Hubs.Refused.Clear();
        await h.AdvanceUntilAsync("the data hub to be joined", () => h.Live.IsConnected);
    }

    [Fact]
    public async Task Alarms_arrive_while_the_data_hub_is_down()
    {
        await using var h = new LiveSummaryHarness();
        h.Hubs.DataUp = false;

        h.Live.Start();
        await Eventually.UntilAsync("the alarm hub to be joined", () => h.Hubs.Alarm is [{ Joined: true }, ..]);
        h.Hubs.Alarm[0].Raise("urgent_alarm", new { title = "Low", message = "55 mg/dL", level = 2 });

        h.Alarms.Should().Equal(new LiveAlarm("Low", "55 mg/dL", Urgent: true, Cleared: false));
        h.Live.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task Data_flows_while_the_alarm_hub_is_down_and_the_log_says_when_it_went_and_came_back()
    {
        await using var h = new LiveSummaryHarness();
        h.Hubs.AlarmUp = false;

        h.Live.Start();
        await h.AdvanceUntilAsync("four failed alarm attempts", () => h.Hubs.Alarm.Count >= 5 && h.Live.IsConnected);
        h.Source.Current = new() { Sgv = 90, Mills = 1 };
        h.Hubs.Data[^1].Raise("create", new { });
        await h.AdvanceUntilAsync("the event to be read", () => h.ShownSgv == 90);
        h.Log.Warnings.Where(w => w.Contains("alarm hub")).Should().ContainSingle()
            .Which.Should().Contain("not joined");

        h.Hubs.AlarmUp = true;
        await h.AdvanceUntilAsync("the return to be logged", () => h.Log.Warnings.Any(w => w.Contains("alarm hub is joined again")));
        h.Connections.Should().Equal(true);
    }

    [Fact]
    public async Task A_token_is_asked_for_at_each_connect()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        h.Hubs.Data[^1].JoinToken.Should().Be("token-1");
        var before = h.Hubs.Data.Count;

        h.Source.Session = new LiveSession("https://one.example", "token-2");
        h.Hubs.Data[^1].Drop();
        await h.AdvanceUntilAsync("a new connection to be joined", () => h.Hubs.Data.Count > before && h.Live.IsConnected);

        h.Hubs.Data[^1].JoinToken.Should().Be("token-2");
        h.Log.All.Should().NotContain(line => line.Contains("token-"));
    }

    [Fact]
    public async Task Nothing_connects_while_no_one_is_signed_in()
    {
        await using var h = new LiveSummaryHarness();
        var session = h.Source.Session;
        h.Source.Session = null;

        h.Live.Start();
        await h.SettleAsync();
        h.Hubs.All.Should().BeEmpty();

        h.Source.Session = session;
        await h.AdvanceUntilAsync("the data hub to be joined", () => h.Live.IsConnected);
    }

    [Fact]
    public async Task A_second_start_does_nothing()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var made = h.Hubs.All.Count;

        h.Live.Start();
        await h.SettleAsync();

        h.Hubs.All.Should().HaveCount(made);
    }

    [Fact]
    public async Task A_sign_out_during_a_retry_ends_the_retries()
    {
        await using var h = new LiveSummaryHarness();
        h.Hubs.DataUp = h.Hubs.AlarmUp = false;
        h.Live.Start();
        await h.AdvanceUntilAsync("two attempts on each hub", () => h.Hubs.Data.Count >= 2 && h.Hubs.Alarm.Count >= 2);

        await h.Live.StopAsync();
        var made = h.Hubs.All.Count;
        h.Hubs.DataUp = h.Hubs.AlarmUp = true;
        h.Clock.Advance(TimeSpan.FromMinutes(10));

        (await Eventually.HoldsWithinAsync(() => h.Hubs.All.Count > made, TimeSpan.FromMilliseconds(300))).Should().BeFalse();
        h.Live.LastRead.Should().BeNull();
        h.Live.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task A_sign_out_forgets_the_summary_and_closes_both_hubs()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();

        await h.Live.StopAsync();

        h.Live.LastRead.Should().BeNull();
        h.Connections.Should().Equal(true, false);
        h.Hubs.All.Should().OnlyContain(hub => hub.Disposed);
    }

    [Fact]
    public async Task A_stop_does_not_wait_for_a_connection_that_will_not_close()
    {
        var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        h.Hubs.CloseHangs = true;

        var stopped = h.Live.StopAsync();
        await h.AdvanceUntilAsync("the stop to end", () => stopped.IsCompleted);

        await stopped;
        h.Live.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task A_new_server_replaces_the_connections_and_the_summary()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var old = h.Hubs.All;

        h.Source.Session = new LiveSession("https://two.example/", "token-2");
        h.Source.Current = new() { Sgv = 200, Mills = 1 };
        h.Reads.Clear();
        await h.Live.RestartAsync();
        await h.AdvanceUntilAsync("the new server to be joined and read", () => h.Live.IsConnected && h.ShownSgv is not null);

        h.Reads.Should().OnlyContain(r => r.Latest!.Summary.Current!.Sgv == 200);
        old.Should().OnlyContain(hub => hub.Disposed);
        (await old[0].AccessToken()).Should().BeNull();
        h.Hubs.Data[^1].Url.Should().Be("https://two.example/hubs/data");
        h.Hubs.Data[^1].JoinToken.Should().Be("token-2");
        (await h.Hubs.Data[^1].AccessToken()).Should().Be("token-2");
    }

    [Fact]
    public async Task A_handler_that_starts_during_a_restart_leaves_one_session()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var made = h.Hubs.Data.Count;
        h.Live.ConnectionChanged += connected =>
        {
            if (!connected)
                h.Live.Start();
        };

        await h.Live.RestartAsync();
        await h.AdvanceUntilAsync("the new session to be joined", () => h.Live.IsConnected);
        await h.SettleAsync();

        h.Hubs.Data.Should().HaveCount(made + 1);
    }

    [Theory]
    [InlineData(1, 1, 2)]
    [InlineData(2, 2.5, 5)]
    [InlineData(3, 5, 10)]
    [InlineData(4, 15, 30)]
    [InlineData(5, 30, 60)]
    [InlineData(1000, 30, 60)]
    public void Waits_grow_to_a_minute_and_are_spread(int failures, double shortest, double longest)
    {
        LiveRetry.Wait(failures, 0).Should().Be(TimeSpan.FromSeconds(shortest));
        LiveRetry.Wait(failures, 0.999).Should()
            .BeGreaterThan(TimeSpan.FromSeconds(longest * 0.99)).And.BeLessThan(TimeSpan.FromSeconds(longest));
    }
}
