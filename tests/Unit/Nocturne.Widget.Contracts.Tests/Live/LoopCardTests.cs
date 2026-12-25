using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Widget.Contracts.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Live;

[Trait("Category", "Unit")]
public class LoopCardTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static LoopPage Page(
        TimeSpan age, bool? closedLoop = true, bool enacted = true, bool isStale = false) =>
        new(new ApsSnapshot
            {
                Timestamp = (Now - age).UtcDateTime,
                Iob = 1.5,
                EventualBg = 112,
                ClosedLoop = closedLoop,
                Enacted = enacted,
            },
            isStale);

    private static LoopCard Card(LoopPage page) => LoopCard.Of(page, null, Now)!;

    [Theory]
    [InlineData(0, true)]
    [InlineData(12 * 60, true)]
    [InlineData((12 * 60) + 1, false)]
    [InlineData(3 * 60 * 60, false)]
    public void The_values_of_an_old_cycle_are_unknown_though_the_answer_is_new(int ageSeconds, bool known)
    {
        var card = Card(Page(TimeSpan.FromSeconds(ageSeconds)));

        card.Iob.Should().Be(known ? 1.5 : null);
        card.EventualBg.Should().Be(known ? 112 : null);
        card.AgeMills.Should().Be(ageSeconds * 1000L);
    }

    [Fact]
    public void The_values_of_an_old_answer_are_unknown_though_the_cycle_looks_new()
    {
        var card = Card(Page(TimeSpan.Zero, isStale: true));

        card.Iob.Should().BeNull();
        card.EventualBg.Should().BeNull();
    }

    [Theory]
    [InlineData(0, "Looping", LoopCardTone.Good)]
    [InlineData((30 * 60) - 1, "Looping", LoopCardTone.Good)]
    [InlineData(30 * 60, "Not recent", LoopCardTone.Warning)]
    [InlineData((60 * 60) - 1, "Not recent", LoopCardTone.Warning)]
    [InlineData(60 * 60, "Not recent", LoopCardTone.Urgent)]
    public void A_late_loop_is_not_recent_whatever_its_mode_was(int ageSeconds, string word, LoopCardTone tone)
    {
        var card = Card(Page(TimeSpan.FromSeconds(ageSeconds)));

        (card.Word, card.Tone).Should().Be((word, tone));
    }

    [Theory]
    [InlineData(true, true, "Looping", LoopCardTone.Good)]
    [InlineData(true, false, "Looping", LoopCardTone.Good)]
    [InlineData(false, true, "Open loop", LoopCardTone.Warning)]
    [InlineData(false, false, "Open loop", LoopCardTone.Warning)]
    [InlineData(null, true, "Looping", LoopCardTone.Good)]
    [InlineData(null, false, "", LoopCardTone.None)]
    public void The_word_follows_the_reported_mode(bool? closedLoop, bool enacted, string word, LoopCardTone tone)
    {
        var card = Card(Page(TimeSpan.FromMinutes(1), closedLoop, enacted));

        (card.Word, card.Tone).Should().Be((word, tone));
    }

    [Fact]
    public void A_page_without_a_cycle_has_no_card()
    {
        LoopCard.Of(new LoopPage(null, IsStale: false), null, Now).Should().BeNull();
    }

    [Fact]
    public async Task The_cycle_is_aged_by_the_servers_clock_also_while_reads_fail()
    {
        await using var h = new LiveSummaryHarness();
        var latest = await ReadAsync(h);
        var wrongClock = h.Clock.GetUtcNow().AddHours(-3);
        var page = new LoopPage(new ApsSnapshot { Timestamp = h.Clock.GetUtcNow().UtcDateTime, Iob = 1.5 }, false);

        LoopCard.Of(page, latest, wrongClock)!.Iob.Should().Be(1.5);

        h.Clock.Advance(TimeSpan.FromMinutes(13));
        LoopCard.Of(page, latest, wrongClock)!.Iob.Should().BeNull();
    }

    [Theory]
    [InlineData(4, "Looping", LoopCardTone.Good)]
    [InlineData(5, "Not recent", LoopCardTone.Warning)]
    [InlineData(10, "Not recent", LoopCardTone.Urgent)]
    public async Task The_servers_limits_hold_for_a_cycle_newer_than_the_summarys(int ageMinutes, string word, LoopCardTone tone)
    {
        await using var h = new LiveSummaryHarness();
        var served = h.Clock.GetUtcNow().AddHours(-1).ToUnixTimeMilliseconds();
        h.Source.Loop = new V4LoopStatus
        {
            CycleMills = served, WarnFromMills = served + (5 * 60_000), UrgentFromMills = served + (10 * 60_000),
        };
        var latest = await ReadAsync(h);
        var cycle = new ApsSnapshot
        {
            Timestamp = h.Clock.GetUtcNow().AddMinutes(-ageMinutes).UtcDateTime,
            ClosedLoop = true,
        };

        var card = LoopCard.Of(new LoopPage(cycle, false), latest, h.Clock.GetUtcNow())!;

        (card.Word, card.Tone).Should().Be((word, tone));
    }

    [Fact]
    public async Task A_loop_status_without_limits_keeps_the_usual_ones()
    {
        await using var h = new LiveSummaryHarness();
        h.Source.Loop = new V4LoopStatus { CycleMills = h.Clock.GetUtcNow().ToUnixTimeMilliseconds() };
        var latest = await ReadAsync(h);

        var card = LoopCard.Of(
            new LoopPage(new ApsSnapshot { Timestamp = h.Clock.GetUtcNow().UtcDateTime, ClosedLoop = true }, false),
            latest,
            h.Clock.GetUtcNow())!;

        card.Word.Should().Be("Looping");
    }

    private static async Task<SummarySnapshot> ReadAsync(LiveSummaryHarness h)
    {
        await h.ConnectAsync();
        return h.Live.LastRead!.Latest!;
    }
}
