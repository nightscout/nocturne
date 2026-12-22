using FluentAssertions;
using Nocturne.Core.Models.Widget;
using Nocturne.Widget.Contracts.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Live;

[Trait("Category", "Unit")]
public class ShownAlarmTests
{
    private static V4AlarmState High(bool silenced = false) =>
        new() { Level = 1, Type = "high", Message = "High", IsSilenced = silenced };

    /// <summary>Reads until the newest summary is a new one that holds the alarm the source holds now.</summary>
    private static async Task<SummarySnapshot> ReadAsync(LiveSummaryHarness h)
    {
        var before = h.Live.LastRead?.Latest;
        h.Live.Start();
        h.Live.RequestRead();
        await h.AdvanceUntilAsync(
            "a new summary",
            () => h.Live.LastRead?.Latest is { } latest && latest != before
                && latest.Summary.AlarmKnown == h.Source.AlarmKnown
                && latest.Summary.Alarm?.IsSilenced == h.Source.Alarm?.IsSilenced);
        await h.SettleAsync();
        return h.Live.LastRead!.Latest!;
    }

    private static async Task<LiveSummaryHarness> WithAlarmShownAsync()
    {
        var h = new LiveSummaryHarness();
        h.Source.Alarm = High();
        (await ReadAsync(h)).ShownAlarm!.Text.Should().Be("High");
        return h;
    }

    [Fact]
    public async Task An_unknown_alarm_keeps_the_last_one_with_its_age_until_that_is_stale()
    {
        await using var h = await WithAlarmShownAsync();
        h.Source.Alarm = null;
        h.Source.AlarmKnown = false;

        var kept = await ReadAsync(h);

        kept.ShownAlarm!.Alarm.Message.Should().Be("High");
        kept.ShownAlarm.Text.Should().StartWith("High (Updated ");
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        kept.ShownAlarm!.Text.Should().EndWith("m ago)");
        h.Clock.Advance(TimeSpan.FromMinutes(7));
        kept.ShownAlarm.Should().BeNull();
    }

    [Fact]
    public async Task Repeated_unknown_answers_do_not_make_the_kept_alarm_younger()
    {
        await using var h = await WithAlarmShownAsync();
        h.Source.Alarm = null;
        h.Source.AlarmKnown = false;
        await ReadAsync(h);
        h.Clock.Advance(TimeSpan.FromMinutes(12));

        (await ReadAsync(h)).ShownAlarm.Should().BeNull();
    }

    [Fact]
    public async Task An_answer_that_no_alarm_is_active_clears_it_at_once()
    {
        await using var h = await WithAlarmShownAsync();
        h.Source.Alarm = null;

        (await ReadAsync(h)).ShownAlarm.Should().BeNull();
    }

    [Fact]
    public async Task A_silenced_alarm_is_not_shown_and_is_not_kept_as_one_that_sounds()
    {
        await using var h = await WithAlarmShownAsync();
        h.Source.Alarm = High(silenced: true);
        (await ReadAsync(h)).ShownAlarm.Should().BeNull();
        h.Source.Alarm = null;
        h.Source.AlarmKnown = false;

        (await ReadAsync(h)).ShownAlarm.Should().BeNull();
    }

    [Fact]
    public async Task A_snoozed_alarm_is_shown_again_once_the_snooze_ends_on_the_servers_clock()
    {
        await using var h = await WithAlarmShownAsync();
        h.Source.Alarm = High(silenced: true);
        var snoozed = await ReadAsync(h);
        snoozed.Summary.Alarm!.SilenceExpiresMills = snoozed.Summary.ServerMills + 300_000;

        snoozed.ShownAlarm.Should().BeNull();
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        snoozed.ShownAlarm!.Alarm.Message.Should().Be("High");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_alarm_of_an_earlier_link_is_not_kept(bool restarted)
    {
        await using var h = await WithAlarmShownAsync();
        h.Source.Alarm = null;
        h.Source.AlarmKnown = false;
        await (restarted ? h.Live.RestartAsync() : h.Live.StopAsync());

        (await ReadAsync(h)).ShownAlarm.Should().BeNull();
    }

    [Fact]
    public async Task A_server_that_does_not_say_whether_the_alarm_is_known_is_taken_at_its_word()
    {
        await using var h = await WithAlarmShownAsync();
        h.Source.Alarm = null;
        h.Source.Answer = () => Task.FromResult("""{"serverMills":1772366400000,"alarm":null}""");

        var answer = await ReadAsync(h);

        answer.Summary.AlarmKnown.Should().BeTrue();
        answer.ShownAlarm.Should().BeNull();
    }

    [Fact]
    public async Task The_alarm_of_the_newest_summary_stays_with_its_age_while_whole_reads_fail()
    {
        await using var h = await WithAlarmShownAsync();
        var newest = h.Live.LastRead!.Latest!;
        h.Source.Answer = () => Task.FromException<string>(new HttpRequestException("The server is down"));

        h.Clock.Advance(TimeSpan.FromMinutes(13));

        newest.ShownAlarm!.Text.Should().StartWith("High (Updated ").And.EndWith("m ago)");
    }
}
