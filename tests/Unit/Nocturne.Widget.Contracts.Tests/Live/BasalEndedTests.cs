using FluentAssertions;
using Nocturne.Core.Models.Widget;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Widget.Contracts.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Live;

[Trait("Category", "Unit")]
public class BasalEndedTests
{
    private static readonly TimeSpan Millisecond = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// Has read a basal that holds for a minute. The hubs are down, so that no join asks for a read of its own.
    /// </summary>
    private static async Task<LiveSummaryHarness> WithBasalAsync()
    {
        var h = new LiveSummaryHarness();
        h.Hubs.DataUp = h.Hubs.AlarmUp = false;
        h.Source.Basal = EndsIn(h, TimeSpan.FromSeconds(60));
        h.Live.Start();
        await FollowedAsync(h, 1);
        return h;
    }

    /// <summary>
    /// Returns once the timer for the end of the <paramref name="nth"/> basal is set. Each holds for a minute when it
    /// is read, and the clock moved before then would race the timer.
    /// </summary>
    private static Task FollowedAsync(LiveSummaryHarness h, int nth) =>
        h.Clock.WaitForChangedAsync(
            nth, timer => timer.DueTime == TimeSpan.FromSeconds(60) + Millisecond, "the end of the basal to be timed");

    private static V4BasalStatus EndsIn(LiveSummaryHarness h, TimeSpan left) =>
        new() { Rate = 1.2, HoldsUntilMills = (h.Clock.GetUtcNow() + left).ToUnixTimeMilliseconds() };

    private static async Task<TaskCompletionSource<string>> StartReadThatHangsAsync(LiveSummaryHarness h)
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Source.Answer = () => answer.Task;
        var before = h.Source.Starts.Count;
        h.Live.RequestRead();
        await Eventually.UntilAsync("the read to start", () => h.Source.Starts.Count == before + 1);
        return answer;
    }

    [Fact]
    public async Task It_is_raised_at_the_end_while_the_server_does_not_answer()
    {
        await using var h = await WithBasalAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(59));
        await StartReadThatHangsAsync(h);

        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.BasalEnds.Should().BeEmpty("the basal still holds at its last instant");
        h.Clock.Advance(Millisecond);
        await Eventually.UntilAsync("the end", () => !h.BasalEnds.IsEmpty);

        h.BasalEnds.Should().ContainSingle().Which.Should().BeNull("a display must not find the basal held when it draws");
        h.Reads.Should().ContainSingle("the end does not wait for the read");
        h.Source.Starts.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_read_for_the_next_basal_follows_after_the_margin()
    {
        await using var h = await WithBasalAsync();

        h.Clock.Advance(TimeSpan.FromSeconds(60) + Millisecond);
        await Eventually.UntilAsync("the end", () => !h.BasalEnds.IsEmpty);
        h.Source.Starts.Should().ContainSingle();

        h.Source.Basal = null;
        h.Clock.Advance(LiveSummary.BasalEndMargin);
        await Eventually.UntilAsync("the read", () => h.Source.Starts.Count == 2);
        h.BasalEnds.Should().ContainSingle();
    }

    [Fact]
    public async Task An_end_during_a_read_that_answers_after_it_asks_for_no_other_read()
    {
        await using var h = await WithBasalAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(59));
        var answer = await StartReadThatHangsAsync(h);
        h.Clock.Advance(TimeSpan.FromSeconds(1) + Millisecond);
        await Eventually.UntilAsync("the end", () => !h.BasalEnds.IsEmpty);
        h.Clock.Advance(LiveSummary.BasalEndMargin);

        h.Source.Basal = null;
        h.Source.Answer = null;
        answer.SetResult(h.Source.Body());
        await Eventually.UntilAsync("the answer", () => h.Reads.Count == 2);
        await h.SettleAsync();

        h.Source.Starts.Should().HaveCount(2);
        h.BasalEnds.Should().ContainSingle();
    }

    [Fact]
    public async Task A_basal_that_ended_before_its_answer_came_is_raised_at_once()
    {
        await using var h = new LiveSummaryHarness();
        h.Hubs.DataUp = h.Hubs.AlarmUp = false;
        h.Source.Basal = EndsIn(h, TimeSpan.FromSeconds(1));
        var early = h.Source.Body();
        h.Source.Basal = null;
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Source.Answer = () => answer.Task;
        h.Live.Start();
        await Eventually.UntilAsync("the read to start", () => h.Source.Starts.Count == 1);
        h.Clock.Advance(TimeSpan.FromSeconds(2));

        h.Source.Answer = null;
        answer.SetResult(early);
        await Eventually.UntilAsync("the end", () => !h.BasalEnds.IsEmpty);
        h.Source.Starts.Should().ContainSingle();

        h.Clock.Advance(LiveSummary.BasalEndMargin);
        await Eventually.UntilAsync("the read for the next basal", () => h.Reads.Count == 2);
        h.BasalEnds.Should().ContainSingle();
    }

    [Fact]
    public async Task An_end_further_ahead_than_a_timer_can_wait_is_waited_for_in_steps()
    {
        var poll = TimeSpan.FromSeconds(60);
        await using var h = new LiveSummaryHarness(poll);
        h.Hubs.DataUp = h.Hubs.AlarmUp = false;
        h.Source.Basal = EndsIn(h, TimeSpan.FromDays(60));
        h.Live.Start();
        await h.Clock.WaitForChangedAsync(1, timer => timer.DueTime == poll, "the first step");

        h.Clock.Advance(poll);

        await Eventually.UntilAsync("the poll", () => h.Reads.Count == 2);
        h.BasalEnds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_newer_summary_moves_the_end()
    {
        await using var h = await WithBasalAsync();
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        h.Source.Basal = EndsIn(h, TimeSpan.FromSeconds(60));
        h.Live.RequestRead();
        await FollowedAsync(h, 2);

        h.Clock.Advance(TimeSpan.FromSeconds(60));
        (await Eventually.HoldsWithinAsync(() => !h.BasalEnds.IsEmpty, TimeSpan.FromMilliseconds(200)))
            .Should().BeFalse();

        h.Clock.Advance(Millisecond);
        await Eventually.UntilAsync("the end", () => !h.BasalEnds.IsEmpty);
    }

    [Fact]
    public async Task It_is_not_raised_after_a_stop()
    {
        await using var h = await WithBasalAsync();
        await h.Live.StopAsync();

        h.Clock.Advance(TimeSpan.FromMinutes(2));

        (await Eventually.HoldsWithinAsync(() => !h.BasalEnds.IsEmpty, TimeSpan.FromMilliseconds(200)))
            .Should().BeFalse();
    }
}
