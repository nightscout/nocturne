using Nocturne.Infrastructure.Data.Services;
using TimePage = Nocturne.Infrastructure.Data.Services.HistoryReadWindow.TimePage;

namespace Nocturne.Infrastructure.Data.Tests.Services;

[Trait("Category", "Unit")]
public class HistoryReadWindowTests
{
    private static readonly DateTime From = new(2026, 4, 28, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(1);

    private readonly object _repository = new();

    /// <summary>A table: every row in order, and how often it was read. It cuts a bound to the microsecond, as PostgreSQL does.</summary>
    private sealed class Table(IEnumerable<DateTime> rows)
    {
        private readonly List<(DateTime At, int Id)> _rows = [.. rows.Order().Select((at, id) => (at, id))];

        public int Reads { get; private set; }

        public Task<List<(DateTime At, int Id)>> ReadAsync(TimePage page)
        {
            Reads++;
            return Task.FromResult(Answer(page));
        }

        public List<(DateTime At, int Id)> Answer(TimePage page)
        {
            var matching = _rows.Where(r => (page.From is not { } from || r.At >= from.AddTicks(-(from.Ticks % 10))) && (page.To is null || r.At <= page.To));
            return [.. (page.Descending ? matching.Reverse() : matching).Skip(page.Offset).Take(page.Limit)];
        }
    }

    private Task<List<(DateTime At, int Id)>?> PageAsync(Table table, TimePage page, string what = "all") =>
        HistoryReadWindow.PageAsync(_repository, what, page, row => row.At, table.ReadAsync);

    [Fact]
    public async Task A_page_is_the_one_the_table_answers_whatever_is_asked_for_and_in_whatever_order()
    {
        var random = new Random(6648);
        DateTime Instant(int hoursBack) => From.AddMinutes(random.Next(-hoursBack * 60, 26 * 60));
        // Several rows share an instant, and some lie on a bound that is asked for.
        var table = new Table(Enumerable.Range(0, 400).Select(_ => Instant(200)).SelectMany(at => new[] { at, at }));
        using var window = HistoryReadWindow.Open(From, To);

        for (var i = 0; i < 2000; i++)
        {
            var descending = random.Next(2) == 0;
            var to = Instant(150);
            DateTime? from = descending && random.Next(3) == 0 ? null : to.AddHours(-random.Next(0, 60)).AddTicks(random.Next(0, 2));
            var page = new TimePage(from, to, random.Next(4) == 0 ? int.MaxValue : random.Next(0, 30), random.Next(0, 4), descending);

            (await PageAsync(table, page)).Should().Equal(table.Answer(page), "{0} was asked for", page);
        }
        table.Reads.Should().BeLessThan(100);
    }

    [Fact]
    public async Task Steps_through_the_window_read_its_rows_once()
    {
        var table = new Table(Enumerable.Range(-600, 900).Select(i => From.AddMinutes(i * 5)));
        using var window = HistoryReadWindow.Open(From, To);

        for (var at = From; at < To; at = at.AddMinutes(5))
        {
            var page = new TimePage(at.AddHours(-32), at, int.MaxValue, 0, Descending: false);
            (await PageAsync(table, page)).Should().Equal(table.Answer(page));
        }

        table.Reads.Should().Be(1);
    }

    [Fact]
    public async Task The_newest_row_of_long_ago_is_read_once_until_a_newer_one_comes()
    {
        var table = new Table([From.AddDays(-90), From.AddHours(6)]);
        using var window = HistoryReadWindow.Open(From, To);

        for (var at = From; at < To; at = at.AddHours(1))
        {
            var page = new TimePage(null, at, 1, 0, Descending: true);
            (await PageAsync(table, page)).Should().Equal(table.Answer(page));
        }

        table.Reads.Should().Be(2, "the rows of the window and the newest before them are read");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_read_with_no_end_or_of_the_oldest_rows_runs_its_own_query(bool descending, bool hasEnd)
    {
        var table = new Table([From]);
        using var window = HistoryReadWindow.Open(From, To);

        (await PageAsync(table, new TimePage(null, hasEnd ? To : null, 1, 0, descending))).Should().BeNull();
    }

    [Fact]
    public async Task Without_an_open_window_nothing_is_held()
    {
        var table = new Table([From]);
        using (HistoryReadWindow.Open(From, To))
        {
        }

        (await PageAsync(table, new TimePage(From, To, 1, 0, true))).Should().BeNull();
        var reads = 0;
        for (var i = 0; i < 2; i++)
        {
            await HistoryReadWindow.HeldAsync(_repository, "setting", () => Task.FromResult(++reads));
            await HistoryReadWindow.BetweenChangesAsync(
                _repository, "span", [From], (_, _) => Task.FromResult(new List<DateTime>()), () => Task.FromResult(++reads));
        }
        reads.Should().Be(4);
    }

    [Fact]
    public async Task Each_repository_and_each_kind_of_row_is_held_apart()
    {
        var (mine, other) = (new Table([From]), new Table([From.AddHours(1)]));
        var page = new TimePage(From, To, 9, 0, Descending: false);
        using var window = HistoryReadWindow.Open(From, To);

        await PageAsync(mine, page);
        (await PageAsync(other, page, "of a kind")).Should().Equal(other.Answer(page));
        (await HistoryReadWindow.PageAsync(new object(), "all", page, row => row.At, other.ReadAsync))
            .Should().Equal(other.Answer(page));
    }

    /// <summary>
    /// A span from 6 to 12 with its start included and its end not, as <c>ActiveAt</c> reads it, and one with both
    /// included, as an overlap reads it.
    /// </summary>
    [Fact]
    public async Task An_answer_is_shared_only_between_instants_on_the_same_side_of_every_change()
    {
        var (start, end) = (From.AddHours(6), From.AddHours(12));
        string Answer(DateTime at) => $"{at >= start && at < end} {at >= start && at <= end}";
        var (reads, changeReads) = (0, 0);
        using var window = HistoryReadWindow.Open(From, To);

        DateTime[] steps =
        [
            From, start.AddMicroseconds(-1), start, start.AddMicroseconds(1), From.AddHours(9), end.AddMicroseconds(-1), end,
            end.AddMicroseconds(1), From.AddHours(20), To,
        ];
        foreach (var at in steps)
        {
            var read = await HistoryReadWindow.BetweenChangesAsync(
                _repository, "span", [at],
                (_, _) =>
                {
                    changeReads++;
                    return Task.FromResult(new List<DateTime> { end, start, start });
                },
                () =>
                {
                    reads++;
                    return Task.FromResult(Answer(at));
                });
            read.Should().Be(Answer(at), "it is {0:O}", at);
        }

        reads.Should().Be(5, "there is an answer before, on, between, on and after the two changes");
        changeReads.Should().Be(1);
    }

    /// <summary>A stored time has microseconds, so a query cuts the instant it is given to them.</summary>
    [Fact]
    public async Task An_instant_a_tick_after_a_change_is_on_it()
    {
        var change = From.AddHours(6);
        var reads = 0;
        using var window = HistoryReadWindow.Open(From, To);

        foreach (var at in new[] { change, change.AddTicks(1) })
            await HistoryReadWindow.BetweenChangesAsync(
                _repository, "span", [at], (_, _) => Task.FromResult(new List<DateTime> { change }), () => Task.FromResult(++reads));

        reads.Should().Be(1);
    }

    [Fact]
    public async Task An_instant_outside_the_held_time_runs_its_own_query()
    {
        var reads = 0;
        using var window = HistoryReadWindow.Open(From, To);

        for (var i = 0; i < 2; i++)
            foreach (var at in new[] { From.AddDays(-30), To.AddDays(30) })
                await HistoryReadWindow.BetweenChangesAsync(
                    _repository, "span", [From, at], (_, _) => Task.FromResult(new List<DateTime>()), () => Task.FromResult(++reads));

        reads.Should().Be(4);
    }

    [Fact]
    public async Task A_failed_load_fails_its_own_read_and_the_next_one_loads_again()
    {
        var table = new Table([From]);
        var failing = true;
        var page = new TimePage(From, To, 9, 0, Descending: false);
        using var window = HistoryReadWindow.Open(From, To);

        Task<int> Held() => HistoryReadWindow.HeldAsync(
            _repository, "setting", () => failing ? Task.FromException<int>(new TimeoutException()) : Task.FromResult(7));
        Task<List<(DateTime At, int Id)>?> Page() => HistoryReadWindow.PageAsync(
            _repository, "all", page, row => row.At, asked => failing ? throw new TimeoutException() : table.ReadAsync(asked));

        await FluentActions.Awaiting(Held).Should().ThrowAsync<TimeoutException>();
        await FluentActions.Awaiting(Page).Should().ThrowAsync<TimeoutException>();
        failing = false;

        (await Held()).Should().Be(7);
        (await Page()).Should().Equal(table.Answer(page));
    }
}
