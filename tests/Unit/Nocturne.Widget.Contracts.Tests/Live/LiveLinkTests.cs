using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.V4;
using Nocturne.Widget.Contracts.Live;
using Xunit;

namespace Nocturne.Widget.Contracts.Tests.Live;

[Trait("Category", "Unit")]
public class LiveLinkTests
{
    private const string Card = "card-1";

    private static Task<PaginatedResponse<ApsSnapshot>?> Page(double iob) =>
        Task.FromResult<PaginatedResponse<ApsSnapshot>?>(new() { Data = [new ApsSnapshot { Iob = iob }] });

    private static Task<PaginatedResponse<ApsSnapshot>?> NoAnswer() =>
        Task.FromResult<PaginatedResponse<ApsSnapshot>?>(null);

    private static LiveSummaryHarness Started()
    {
        var h = new LiveSummaryHarness();
        h.Live.Start();
        return h;
    }

    [Fact]
    public async Task Each_card_keeps_its_own_page()
    {
        await using var h = Started();
        var link = h.Live.Link!;

        (await link.ReadLoopPageAsync(Card, () => Page(1.5))).Should().BeTrue();
        (await link.ReadLoopPageAsync("card-2", NoAnswer)).Should().BeFalse();

        link.LoopPageOf(Card)!.Cycle!.Iob.Should().Be(1.5);
        link.LoopPageOf("card-2").Should().BeNull();
    }

    [Fact]
    public async Task A_request_with_no_answer_forgets_the_page_the_card_no_longer_shows()
    {
        await using var h = Started();
        var link = h.Live.Link!;
        await link.ReadLoopPageAsync(Card, () => Page(1.5));

        await link.ReadLoopPageAsync(Card, NoAnswer);

        link.LoopPageOf(Card).Should().BeNull();
    }

    [Fact]
    public async Task A_page_without_a_cycle_is_an_answer()
    {
        await using var h = Started();
        var link = h.Live.Link!;

        var answered = await link.ReadLoopPageAsync(
            Card, () => Task.FromResult<PaginatedResponse<ApsSnapshot>?>(new()));

        answered.Should().BeTrue();
        link.LoopPageOf(Card).Should().Be(new LoopPage(null, IsStale: false));
    }

    [Fact]
    public async Task A_page_is_stale_by_the_time_since_it_was_asked_for()
    {
        await using var h = Started();
        var link = h.Live.Link!;
        await link.ReadLoopPageAsync(Card, () =>
        {
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            return Page(1.5);
        });

        h.Clock.Advance(TimeSpan.FromMinutes(GlucoseConstants.StaleAfterMinutes - 1));
        link.LoopPageOf(Card)!.IsStale.Should().BeFalse();

        h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        link.LoopPageOf(Card)!.IsStale.Should().BeTrue();
    }

    [Fact]
    public async Task A_restart_makes_a_link_that_has_no_page_of_the_last_one()
    {
        await using var h = Started();
        var old = h.Live.Link!;
        await old.ReadLoopPageAsync(Card, () => Page(1.5));
        var late = new TaskCompletionSource<PaginatedResponse<ApsSnapshot>?>();
        var running = old.ReadLoopPageAsync(Card, () => late.Task);

        var restarted = h.Live.RestartAsync();
        late.SetResult(await Page(2.5));
        await running;
        await restarted;

        h.Live.Link.Should().NotBeNull().And.NotBeSameAs(old);
        h.Live.Link!.LoopPageOf(Card).Should().BeNull();
    }

    [Fact]
    public async Task A_stopped_summary_has_no_link()
    {
        await using var h = Started();
        h.Live.Link.Should().NotBeNull();

        var stopped = h.Live.StopAsync();

        h.Live.Link.Should().BeNull("the link ends before the connections close");
        await stopped;
    }
}
