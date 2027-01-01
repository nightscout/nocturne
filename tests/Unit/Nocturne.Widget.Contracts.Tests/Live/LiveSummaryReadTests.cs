using System.Net;
using FluentAssertions;
using Nocturne.Core.Models.Widget;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Widget.Contracts.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Live;

[Trait("Category", "Unit")]
public class LiveSummaryReadTests
{
    private const string ServerDown = "server down";

    [Theory]
    [InlineData("dataUpdate")]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("trackerUpdate")]
    [InlineData("trackerDefinitionUpdate")]
    public async Task An_event_is_a_cue_and_its_payload_is_not_shown(string eventName)
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();

        h.Source.Current = new() { Sgv = 95, Mills = 0 };
        h.Hubs.Data[^1].Raise(eventName, new { colName = "entries", doc = new { sgv = 300, mills = 5 } });
        await h.AdvanceUntilAsync("the corrected reading", () => h.ShownSgv == 95);

        h.Reads.Should().OnlyContain(r => r.Latest!.Summary.Current!.Sgv != 300);
    }

    [Fact]
    public async Task A_deleted_reading_is_gone_after_the_event()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();

        h.Source.Current = null;
        h.Hubs.Data[^1].Raise("delete", new { colName = "entries", identifier = "x" });
        await h.AdvanceUntilAsync(
            "a summary without the reading",
            () => h.Live.LastRead is { Succeeded: true, Latest.Summary.Current: null });
    }

    [Fact]
    public async Task A_burst_causes_few_reads_and_one_at_a_time()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var before = h.Source.Starts.Count;

        h.Source.Current = new() { Sgv = 95, Mills = 1 };
        for (var i = 0; i < 500; i++)
            h.Hubs.Data[^1].Raise("create", new { });
        await h.AdvanceUntilAsync("the burst to be read", () => h.ShownSgv == 95);
        await h.SettleAsync();

        (h.Source.Starts.Count - before).Should().BeInRange(1, 3);
        h.Source.MostRunning.Should().Be(1);
    }

    [Fact]
    public async Task Events_that_never_stop_do_not_starve_the_display()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var before = h.Source.Starts.Count;

        for (var sgv = 101; sgv <= 110; sgv++)
        {
            h.Source.Current = new() { Sgv = sgv, Mills = 1 };
            var expected = sgv;
            await Eventually.UntilAsync(
                $"{expected} to be shown",
                () => h.ShownSgv == expected,
                eachStep: () =>
                {
                    h.Hubs.Data[^1].Raise("create", new { });
                    h.Clock.Advance(TimeSpan.FromMilliseconds(500));
                });
        }

        // A step of the clock may fall between the spacing and the start the source sees.
        var starts = h.Source.Starts.Skip(before).ToList();
        starts.Zip(starts.Skip(1), (a, b) => b - a).Should()
            .OnlyContain(gap => gap >= LiveSummary.ReadSpacing - TimeSpan.FromSeconds(1));
        h.Source.MostRunning.Should().Be(1);
    }

    [Fact]
    public async Task An_event_during_a_read_causes_one_more_read_after_it()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var before = h.Source.Starts.Count;
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = h.Source.Body();
        h.Source.Answer = () => answer.Task;

        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the read to start", () => h.Source.Starts.Count == before + 1);
        for (var i = 0; i < 3; i++)
            h.Hubs.Data[^1].Raise("update", new { });
        h.Source.Current = new() { Sgv = 95, Mills = 1 };
        h.Source.Answer = null;
        h.Source.Starts.Should().HaveCount(before + 1);
        answer.SetResult(old);

        await h.AdvanceUntilAsync("the reading of the later event", () => h.ShownSgv == 95);
        await h.SettleAsync();
        h.Source.Starts.Should().HaveCount(before + 2);
        h.Source.MostRunning.Should().Be(1);
    }

    [Fact]
    public async Task An_alarm_does_not_wait_for_a_read()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var before = h.Source.Starts.Count;
        h.Source.Answer = () => new TaskCompletionSource<string>().Task;
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the read to start", () => h.Source.Starts.Count > before);

        h.Hubs.Alarm[^1].Raise("alarm", new { Title = "High", Level = 1 });

        h.Alarms.Should().Equal(new LiveAlarm("High", null, Urgent: false, Cleared: false));
    }

    [Fact]
    public async Task A_cleared_alarm_is_raised_and_the_summary_is_read_for_it()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var before = h.Source.Starts.Count;

        h.Hubs.Alarm[^1].Raise("clear_alarm", "all clear");

        h.Alarms.Should().Equal(new LiveAlarm(null, null, Urgent: false, Cleared: true));
        await h.AdvanceUntilAsync("a read", () => h.Source.Starts.Count > before);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.BadGateway, false)]
    [InlineData(null, false)]
    public async Task A_read_the_server_refuses_is_told_from_a_lost_connection(HttpStatusCode? status, bool refused)
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        h.Reads.Clear();

        h.Source.Answer = () => Task.FromException<string>(new HttpRequestException("no", null, status));
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the read to fail", () => h.Reads.Any(r => !r.Succeeded));

        h.Reads.Should().OnlyContain(r => r.Refused == refused);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("<html>Sign in to the network</html>")]
    [InlineData(ServerDown)]
    public async Task A_failed_read_keeps_the_last_summary_and_its_age_grows(string body)
    {
        await using var h = new LiveSummaryHarness();
        h.Source.Current = new() { Sgv = 120, Mills = h.Clock.GetUtcNow().ToUnixTimeMilliseconds() };
        await h.ConnectAsync();
        var kept = h.Live.LastRead!.Latest!;
        var reading = kept.Summary.Current!;
        var age = kept.AgeMillsOf(reading);
        h.Reads.Clear();

        h.Source.Answer = body == ServerDown
            ? () => Task.FromException<string>(new HttpRequestException("The server is down"))
            : () => Task.FromResult(body);
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the read to fail", () => h.Reads.Any(r => !r.Succeeded));

        h.Live.LastRead!.Latest.Should().BeSameAs(kept);
        h.Reads.Should().OnlyContain(r => !r.Succeeded && r.Latest == kept);
        var after = kept.AgeMillsOf(reading);
        h.Clock.Advance(TimeSpan.FromMinutes(20));
        after.Should().BeGreaterThanOrEqualTo(age);
        kept.AgeMillsOf(reading).Should().Be(after + (20 * 60 * 1000));
    }

    [Fact]
    public async Task The_end_of_the_basal_is_a_cue()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var end = h.Clock.GetUtcNow().AddSeconds(60);
        h.Source.Basal = new() { Rate = 1.2, HoldsUntilMills = end.ToUnixTimeMilliseconds() };
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the basal", () => h.Live.LastRead?.Latest?.HeldBasal is not null);
        var before = h.Source.Starts.Count;
        h.Source.Basal = null;

        await h.AdvanceUntilAsync("a read", () => h.Source.Starts.Count > before);

        // The clock may step while the summary is served, which makes the summary look that much older.
        h.Source.Starts.ElementAt(before).Should().BeOnOrAfter(end.AddSeconds(-2));
        await h.AdvanceUntilAsync(
            "the summary without it", () => h.Live.LastRead is { Succeeded: true, Latest.Summary.Basal: null });
    }

    [Fact]
    public async Task An_answer_from_just_before_the_end_of_the_basal_is_asked_for_again()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        h.Source.Basal = EndsAt(h.Clock.GetUtcNow().AddMilliseconds(100));
        var early = h.Source.Body();
        h.Source.Basal = null;
        var before = h.Source.Starts.Count;
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Source.Answer = () =>
            h.Source.Starts.Count == before + 1 ? answer.Task : Task.FromResult(h.Source.Body());
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the read to start", () => h.Source.Starts.Count == before + 1);
        h.Reads.Clear();

        h.Clock.Advance(TimeSpan.FromSeconds(1));
        answer.SetResult(early);

        await h.AdvanceUntilAsync("one more read", () => h.Reads.Count == 2);
        h.Reads.First().Latest!.Summary.Basal.Should().NotBeNull();
        h.Reads.First().Latest!.HeldBasal.Should().BeNull();
        h.Reads.Last().Latest!.Summary.Basal.Should().BeNull();
    }

    [Fact]
    public async Task A_server_that_repeats_an_ended_basal_is_asked_until_its_clock_passes_the_end()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var end = h.Clock.GetUtcNow().AddMilliseconds(100);
        h.Source.Basal = EndsAt(end);
        var early = h.Source.Body();
        h.Source.Answer = () => Task.FromResult(early);
        var before = h.Source.Starts.Count;

        h.Live.RequestRead();
        await h.AdvanceUntilAsync("repeated reads", () => h.Source.Starts.Count >= before + 5);

        // A step of the clock may fall between the spacing and the start the source sees.
        var starts = h.Source.Starts.Skip(before).ToList();
        starts.Zip(starts.Skip(1), (a, b) => b - a).Should()
            .OnlyContain(gap => gap >= LiveSummary.ReadSpacing - TimeSpan.FromSeconds(1));

        h.Source.Answer = null;
        await h.AdvanceUntilAsync(
            "an answer from after the end",
            () => h.Live.LastRead?.Latest?.Summary.ServerMills > end.ToUnixTimeMilliseconds());
        var asked = h.Source.Starts.Count;
        await h.SettleAsync();
        h.Source.Starts.Should().HaveCount(asked);
    }

    [Fact]
    public async Task An_ended_basal_does_not_shorten_the_waits_after_failures()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        h.Source.Basal = EndsAt(h.Clock.GetUtcNow().AddMilliseconds(100));
        var early = h.Source.Body();
        h.Source.Answer = () => Task.FromResult(early);
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the basal", () => h.Live.LastRead?.Latest?.Summary.Basal is not null);
        var before = h.Source.Starts.Count;
        h.Source.Answer = () => Task.FromException<string>(new HttpRequestException(ServerDown));

        await h.AdvanceUntilAsync("five failures", () => h.Source.Starts.Count >= before + 5);

        // The fourth wait is at least 15 seconds, less a step of the clock on either side.
        var starts = h.Source.Starts.Skip(before).ToList();
        (starts[4] - starts[3]).Should().BeGreaterThan(TimeSpan.FromSeconds(12));
    }

    [Fact]
    public async Task A_reading_an_older_server_sends_without_a_value_is_no_reading()
    {
        await using var h = new LiveSummaryHarness();
        h.Source.Answer = () => Task.FromResult(
            """{"serverMills":1772366400000,"current":{"sgv":0,"mills":3}}""");

        await h.ConnectAsync();

        h.Live.LastRead!.Latest!.Summary.Current.Should().BeNull();
    }

    private static V4BasalStatus EndsAt(DateTimeOffset end) =>
        new() { Rate = 1.2, HoldsUntilMills = end.ToUnixTimeMilliseconds() };

    [Fact]
    public async Task A_kept_basal_is_held_until_its_end_and_not_after()
    {
        await using var h = new LiveSummaryHarness();
        h.Source.Basal = new()
        {
            Rate = 1.2,
            HoldsUntilMills = h.Clock.GetUtcNow().AddSeconds(60).ToUnixTimeMilliseconds(),
        };
        h.Live.Start();
        await Eventually.UntilAsync("the read", () => h.Live.LastRead is not null);
        var kept = h.Live.LastRead!.Latest!;
        h.Source.Answer = () => Task.FromException<string>(new HttpRequestException(ServerDown));

        h.Clock.Advance(TimeSpan.FromSeconds(60));
        kept.HeldBasal.Should().BeSameAs(kept.Summary.Basal);

        h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        kept.HeldBasal.Should().BeNull();
    }

    [Fact]
    public async Task A_first_read_that_fails_has_no_summary()
    {
        await using var h = new LiveSummaryHarness();
        h.Source.Answer = () => Task.FromException<string>(new HttpRequestException("The server is down"));

        h.Live.Start();
        await Eventually.UntilAsync("the read to fail", () => h.Live.LastRead is not null);

        h.Live.LastRead.Should().Be(new SummaryRead(null, Succeeded: false));
    }

    [Fact]
    public async Task A_read_that_never_answers_fails_and_the_next_one_is_made()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        h.Reads.Clear();
        h.Source.Answer = () => new TaskCompletionSource<string>().Task;

        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the read to be given up", () => h.Reads.Any(r => !r.Succeeded));

        h.Source.Answer = null;
        h.Source.Current = new() { Sgv = 95, Mills = 1 };
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the next read", () => h.ShownSgv == 95);
    }

    [Fact]
    public async Task A_read_of_an_ended_session_is_not_shown()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var before = h.Source.Starts.Count;
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Source.Answer = () => answer.Task;
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the read to start", () => h.Source.Starts.Count > before);
        h.Reads.Clear();

        await h.Live.StopAsync();
        answer.SetResult(h.Source.Body());

        (await Eventually.HoldsWithinAsync(() => !h.Reads.IsEmpty, TimeSpan.FromMilliseconds(200))).Should().BeFalse();
        h.Live.LastRead.Should().BeNull();
    }

    [Fact]
    public async Task A_read_of_the_session_before_a_restart_is_not_shown()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        var before = h.Source.Starts.Count;
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = h.Source.Body();
        h.Source.Answer = () => answer.Task;
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the read to start", () => h.Source.Starts.Count > before);

        h.Source.Answer = null;
        h.Source.Current = new() { Sgv = 200, Mills = 1 };
        h.Reads.Clear();
        await h.Live.RestartAsync();
        answer.SetResult(old);
        await h.AdvanceUntilAsync("the new session to be read", () => h.ShownSgv is not null);
        await h.SettleAsync();

        h.Reads.Should().OnlyContain(r => r.Latest!.Summary.Current!.Sgv == 200);
    }

    [Fact]
    public async Task An_event_whose_read_fails_is_shown_without_another_event_or_a_poll()
    {
        await using var h = new LiveSummaryHarness();
        await h.ConnectAsync();
        h.Reads.Clear();
        h.Source.Answer = () => Task.FromException<string>(new HttpRequestException("The server is down"));
        h.Source.Current = new() { Sgv = 95, Mills = 1 };

        h.Hubs.Data[^1].Raise("create", new { });
        await h.AdvanceUntilAsync("two reads to fail", () => h.Reads.Count(r => !r.Succeeded) >= 2);
        h.Source.Answer = null;

        await h.AdvanceUntilAsync("the reading of the event", () => h.ShownSgv == 95);
    }

    [Fact]
    public async Task Reads_that_keep_failing_are_made_further_apart()
    {
        await using var h = new LiveSummaryHarness();
        h.Hubs.DataUp = h.Hubs.AlarmUp = false;
        h.Source.Answer = () => Task.FromException<string>(new HttpRequestException("The server is down"));

        h.Live.Start();
        await h.AdvanceUntilAsync("six reads", () => h.Source.Starts.Count >= 6);

        var starts = h.Source.Starts.ToList();
        (starts[5] - starts[4]).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(29));
    }

    [Fact]
    public async Task The_poll_reads_while_the_hubs_are_down()
    {
        await using var h = new LiveSummaryHarness(TimeSpan.FromSeconds(60));
        h.Hubs.DataUp = h.Hubs.AlarmUp = false;
        h.Live.Start();
        await h.AdvanceUntilAsync("the first read", () => h.ShownSgv == 120);

        h.Source.Current = new V4GlucoseReading { Sgv = 95, Mills = 1 };
        await h.AdvanceUntilAsync("the poll", () => h.ShownSgv == 95);

        h.Live.IsConnected.Should().BeFalse();
    }

    [Fact]
    public async Task A_handler_that_throws_does_not_end_the_reads()
    {
        await using var h = new LiveSummaryHarness();
        h.Live.ReadFinished += _ => throw new InvalidOperationException("handler");
        await h.ConnectAsync();

        h.Source.Current = new() { Sgv = 95, Mills = 1 };
        h.Live.RequestRead();
        await h.AdvanceUntilAsync("the next read", () => h.ShownSgv == 95);
    }
}
