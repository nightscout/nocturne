using FluentAssertions;
using Nocturne.Core.Models.LiveActivities;
using Xunit;

namespace Nocturne.Core.Models.Tests.LiveActivities;

[Trait("Category", "Unit")]
public class LiveActivityTimingTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 20, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset Ago(double minutes) => Now - TimeSpan.FromMinutes(minutes);

    /// <summary>An activity that runs, was updated a minute ago and cannot need a new one yet.</summary>
    private static readonly LiveActivityState Running = new()
    {
        StartedAt = Ago(60),
        UpdatedAt = Ago(1),
        UpdateAnswer = LiveActivityAnswer.Taken,
        CanStart = true,
        StartTriedAt = Ago(60),
        StartAnswer = LiveActivityAnswer.Taken,
    };

    [Theory]
    [InlineData(4.99, false, false)]
    [InlineData(5, false, true)]
    [InlineData(0, true, true)]
    public void The_same_content_goes_out_every_five_minutes_and_a_change_at_once(double minutes, bool changed, bool sends) =>
        LiveActivityTiming.SendsUpdate(Running with { UpdatedAt = Ago(minutes), ContentChanged = changed }, Now).Should().Be(sends);

    [Theory]
    [InlineData(LiveActivityAnswer.Refused, 4.99, false)]
    [InlineData(LiveActivityAnswer.Refused, 5, true)]
    [InlineData(LiveActivityAnswer.None, 0.1, true)]
    public void After_a_refusal_it_waits_and_after_no_answer_it_does_not(LiveActivityAnswer answer, double minutes, bool sends)
    {
        foreach (var changed in new[] { true, false })
        {
            LiveActivityTiming.SendsUpdate(
                Running with { UpdateAnswer = answer, UpdatedAt = Ago(minutes), ContentChanged = changed }, Now).Should().Be(sends);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(479.9, true)]
    public void Only_an_activity_gets_an_update(double? startedMinutesAgo, bool sends) =>
        LiveActivityTiming.SendsUpdate(
            Running with { StartedAt = startedMinutesAgo is { } minutes ? Ago(minutes) : null, UpdatedAt = null, ContentChanged = true }, Now)
            .Should().Be(sends);

    [Theory]
    [InlineData(419.9, 419.9, false)]
    [InlineData(420d, 420d, true)]
    [InlineData(460d, 29.9, false)]
    [InlineData(460d, 30d, true)]
    [InlineData(600d, 30d, true)]
    [InlineData(null, 29.9, false)]
    [InlineData(null, 30d, true)]
    public void A_new_activity_starts_before_the_old_one_ends_and_a_try_comes_every_half_hour_at_most(
        double? startedMinutesAgo, double triedMinutesAgo, bool starts)
    {
        var state = Running with
        {
            StartedAt = startedMinutesAgo is { } minutes ? Ago(minutes) : null,
            StartTriedAt = Ago(triedMinutesAgo),
            UpdatedAt = Now,
            UpdateAnswer = LiveActivityAnswer.Taken,
        };

        foreach (var answer in Enum.GetValues<LiveActivityAnswer>())
            LiveActivityTiming.SendsStart(state with { StartAnswer = answer }, Now).Should().Be(starts);
        LiveActivityTiming.SendsStart(state with { CanStart = false }, Now).Should().BeFalse();
        LiveActivityTiming.SendsStart(state with { Dismissed = true }, Now).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(4, 240)]
    [InlineData(5, 240)]
    [InlineData(int.MaxValue, 240)]
    public void The_wait_grows_with_each_start_that_nobody_answers_up_to_four_hours(int unanswered, int minutes)
    {
        var state = Running with { StartedAt = null, UnansweredStarts = unanswered };

        LiveActivityTiming.SendsStart(state with { StartTriedAt = Ago(minutes) }, Now).Should().BeTrue();
        LiveActivityTiming.SendsStart(state with { StartTriedAt = Ago(minutes - 0.1) }, Now).Should().BeFalse();
    }

    [Theory]
    [InlineData(450d, 0d, true)]
    [InlineData(450d, 1d, false)]
    [InlineData(450d, null, false)]
    [InlineData(480d, null, false)]
    [InlineData(480d, 0.1, false)]
    [InlineData(480d, 0d, true)]
    [InlineData(490d, 10d, true)]
    public void An_activity_is_only_renewed_after_an_update_whose_answer_says_whether_it_is_there(
        double startedMinutesAgo, double? updatedMinutesAgo, bool starts) =>
        LiveActivityTiming.SendsStart(
            Running with
            {
                StartedAt = Ago(startedMinutesAgo),
                StartTriedAt = Ago(60),
                UpdatedAt = updatedMinutesAgo is { } minutes ? Ago(minutes) : null,
            },
            Now).Should().Be(starts);

    [Theory]
    [InlineData(LiveActivityAnswer.Taken, true, true)]
    [InlineData(LiveActivityAnswer.Refused, false, true)]
    [InlineData(LiveActivityAnswer.None, false, false)]
    public void A_start_needs_an_update_that_was_taken_and_after_the_limit_any_answer(
        LiveActivityAnswer answer, bool startsBefore, bool startsAfter)
    {
        var state = Running with { StartedAt = Ago(450), StartTriedAt = Ago(60), UpdatedAt = Now, UpdateAnswer = answer };

        LiveActivityTiming.SendsStart(state, Now).Should().Be(startsBefore);
        LiveActivityTiming.SendsStart(state with { StartedAt = Ago(480) }, Now).Should().Be(startsAfter);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(300d, true)]
    [InlineData(20.1, true)]
    [InlineData(20d, false)]
    [InlineData(1d, false)]
    public void An_activity_past_its_limit_gets_updates_until_there_is_an_answer(double? updatedMinutesAgo, bool sends)
    {
        foreach (var answer in Enum.GetValues<LiveActivityAnswer>())
        {
            LiveActivityTiming.SendsUpdate(
                Running with
                {
                    StartedAt = Ago(500),
                    ContentChanged = true,
                    UpdatedAt = updatedMinutesAgo is { } minutes ? Ago(minutes) : null,
                    UpdateAnswer = answer,
                },
                Now).Should().Be(sends || answer == LiveActivityAnswer.None);
        }
    }

    [Theory]
    [InlineData(0d, true)]
    [InlineData(180d, true)]
    [InlineData(464.9, true)]
    [InlineData(465d, false)]
    [InlineData(480d, false)]
    [InlineData(700d, false)]
    public void An_activity_that_ends_well_before_the_limit_was_swiped_away(double ageInMinutes, bool dismissed) =>
        LiveActivityTiming.WasDismissed(Running, Running.StartedAt!.Value.AddMinutes(ageInMinutes)).Should().Be(dismissed);

    [Theory]
    [InlineData(1, LiveActivityAnswer.Taken, 5d, false)]
    [InlineData(1, LiveActivityAnswer.Refused, 5d, false)]
    [InlineData(0, LiveActivityAnswer.None, 5d, false)]
    [InlineData(0, LiveActivityAnswer.Refused, 5d, true)]
    [InlineData(0, LiveActivityAnswer.Taken, 5d, true)]
    [InlineData(0, null, 5d, true)]
    [InlineData(0, LiveActivityAnswer.None, 430d, true)]
    public void An_activity_whose_successor_may_be_there_was_not_swiped_away(
        int unanswered, LiveActivityAnswer? answer, double triedMinutesAgo, bool dismissed) =>
        LiveActivityTiming.WasDismissed(
            Running with
            {
                StartedAt = Ago(430),
                UnansweredStarts = unanswered,
                StartAnswer = answer,
                StartTriedAt = Ago(triedMinutesAgo),
            },
            Now).Should().Be(dismissed);

    [Fact]
    public void Without_an_activity_none_was_swiped_away() =>
        LiveActivityTiming.WasDismissed(Running with { StartedAt = null }, Now).Should().BeFalse();

    [Fact]
    public void There_is_room_for_two_tries_before_Apple_ends_the_activity() =>
        (LiveActivityTiming.RenewAfter + LiveActivityTiming.BetweenStarts).Should().BeLessThan(LiveActivityTiming.LongestRun);

    [Theory]
    [InlineData(419, true, 419, LiveActivityAnswer.Refused, false)]
    [InlineData(419, false, 419, LiveActivityAnswer.None, false)]
    [InlineData(421, true, 1, LiveActivityAnswer.Taken, false)]
    [InlineData(421, true, 1, LiveActivityAnswer.Refused, true)]
    [InlineData(421, true, 1, LiveActivityAnswer.None, true)]
    [InlineData(421, true, 421, LiveActivityAnswer.Refused, false)]
    [InlineData(421, false, 421, LiveActivityAnswer.Taken, true)]
    [InlineData(450, true, 30, LiveActivityAnswer.Taken, true)]
    public void A_renewal_failed_when_no_new_activity_can_come_or_came(
        double startedMinutesAgo, bool canStart, double triedMinutesAgo, LiveActivityAnswer answer, bool failed) =>
        LiveActivityTiming.RenewalFailed(
            Running with
            {
                StartedAt = Ago(startedMinutesAgo),
                CanStart = canStart,
                StartTriedAt = Ago(triedMinutesAgo),
                StartAnswer = answer,
            },
            Now).Should().Be(failed);

    [Fact]
    public void Without_an_activity_no_renewal_failed() =>
        LiveActivityTiming.RenewalFailed(Running with { StartedAt = null, CanStart = false }, Now).Should().BeFalse();
}
