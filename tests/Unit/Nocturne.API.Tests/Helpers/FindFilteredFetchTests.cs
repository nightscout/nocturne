using FluentAssertions;
using Nocturne.API.Helpers;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Helpers;

[Trait("Category", "Unit")]
public class FindFilteredFetchTests
{
    private static readonly string[] Source = Enumerable.Range(0, 1_000).Select(i => $"r{i}").ToArray();

    [Fact]
    public async Task ReadsGrowingPagesUntilEnoughMatch()
    {
        var pages = new List<(int Limit, int Offset)>();

        var (matches, truncated) = await FindFilteredFetch.MatchAsync(
            Pager(pages), record => record.EndsWith("7"), key: record => record, needed: 30, budget: 10_000);

        matches.Should().HaveCount(60).And.StartWith(["r7", "r17"]);
        truncated.Should().BeFalse();
        pages.Should().Equal((120, 0), (480, 120));
    }

    [Fact]
    public async Task StopsAtTheBudgetAndSaysSo()
    {
        var pages = new List<(int Limit, int Offset)>();

        var (matches, truncated) = await FindFilteredFetch.MatchAsync(
            Pager(pages), _ => false, key: record => record, needed: 1, budget: 250);

        matches.Should().BeEmpty();
        truncated.Should().BeTrue();
        pages.Should().Equal((100, 0), (150, 100));
    }

    [Fact]
    public async Task AnExhaustedSourceIsNotTruncated()
    {
        var (matches, truncated) = await FindFilteredFetch.MatchAsync(
            Pager([]), _ => true, key: record => record, needed: 5_000, budget: 2_000);

        matches.Should().HaveCount(1_000);
        truncated.Should().BeFalse();
    }

    [Fact]
    public async Task ARecordShiftedIntoTheNextPageIsKeptOnce()
    {
        var (matches, _) = await FindFilteredFetch.MatchAsync(
            (limit, offset) => Task.FromResult<IReadOnlyList<string>>(
                Source.Skip(Math.Max(0, offset - 1)).Take(limit).ToArray()),
            _ => true, key: record => record, needed: 700, budget: 10_000);

        matches.Should().OnlyHaveUniqueItems().And.HaveCount(1_000);
    }

    [Fact]
    public async Task WindowMode_RereadsTheNewestWholeAtEachLargerWindow()
    {
        var windows = new List<int>();

        var (matches, truncated) = await FindFilteredFetch.MatchWindowAsync(
            Newest(windows), record => record.EndsWith("7"), needed: 30, budget: 10_000);

        windows.Should().Equal(120, 480);
        matches.Should().HaveCount(48).And.OnlyHaveUniqueItems();
        truncated.Should().BeFalse();
    }

    [Fact]
    public async Task WindowMode_StopsAtTheBudgetAndSaysSo()
    {
        var windows = new List<int>();

        var (matches, truncated) = await FindFilteredFetch.MatchWindowAsync(
            Newest(windows), _ => false, needed: 1, budget: 250);

        windows.Should().Equal(100, 250);
        matches.Should().BeEmpty();
        truncated.Should().BeTrue();
    }

    [Fact]
    public async Task WindowMode_AnExhaustedSourceIsNotTruncated()
    {
        var windows = new List<int>();

        var (matches, truncated) = await FindFilteredFetch.MatchWindowAsync(
            Newest(windows), _ => true, needed: 5_000, budget: 100_000);

        windows.Should().Equal(20_000);
        matches.Should().HaveCount(1_000);
        truncated.Should().BeFalse();
    }

    private static Func<int, Task<IReadOnlyList<string>>> Newest(List<int> windows) =>
        limit =>
        {
            windows.Add(limit);
            return Task.FromResult<IReadOnlyList<string>>(Source.Take(limit).ToArray());
        };

    private static Func<int, int, Task<IReadOnlyList<string>>> Pager(List<(int Limit, int Offset)> pages) =>
        (limit, offset) =>
        {
            pages.Add((limit, offset));
            return Task.FromResult<IReadOnlyList<string>>(Source.Skip(offset).Take(limit).ToArray());
        };

    private static readonly DateTime Latest = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The page read of a store that holds <paramref name="stored"/>, noting the bound of each page.</summary>
    private static Func<DateTime?, int, Task<IReadOnlyList<DateTime>>> NewestOf(
        IReadOnlyList<DateTime> stored, List<DateTime?>? bounds = null, Func<DateTime, bool>? served = null) =>
        (to, limit) =>
        {
            bounds?.Add(to);
            return Task.FromResult<IReadOnlyList<DateTime>>(
                [.. stored.Where(at => to is null || at <= to).OrderDescending().Take(limit).Where(served ?? (_ => true))]);
        };

    private static Task<long> CountAsync(
        IReadOnlyList<DateTime> stored, int pageSize, DateTime? to = null, Func<DateTime, bool>? matches = null,
        List<DateTime?>? bounds = null, Func<DateTime, bool>? served = null) =>
        FindFilteredFetch.CountAsync(
            NewestOf(stored, bounds, served), at => at.ToMills(), matches ?? (_ => true), to, pageSize);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(100)]
    [InlineData(1_000)]
    public async Task ACount_ReadsEveryPageToTheEnd(int pageSize)
    {
        var stored = Enumerable.Range(0, 250).Select(i => Latest.AddMinutes(-5 * i)).ToList();

        (await CountAsync(stored, pageSize)).Should().Be(250);
        (await CountAsync(stored, pageSize, matches: at => at.Minute == 0)).Should().Be(21);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(9)]
    public async Task ACount_TakesTheRecordsOfOneMillisecondOnceWhereverThePageEnds(int pageSize)
    {
        var stored = Enumerable.Range(0, 30)
            .SelectMany(i => Enumerable.Range(0, 1 + i % 6).Select(k => Latest.AddMinutes(-i).AddMicroseconds(150 * k)))
            .ToList();

        (await CountAsync(stored, pageSize)).Should().Be(stored.Count);
    }

    [Fact]
    public async Task ACount_ReadsPastRowsTheSourceLeavesOutOfAPage()
    {
        var stored = Enumerable.Range(0, 100).Select(i => Latest.AddMinutes(-i)).ToList();

        (await CountAsync(stored, pageSize: 10, served: at => at.Minute % 3 != 0)).Should().Be(stored.Count(at => at.Minute % 3 != 0));
    }

    [Fact]
    public async Task ACount_EndsAtARecordWithTheEarliestTimeThereIs()
    {
        (await CountAsync([Latest, DateTime.MinValue, DateTime.MinValue], pageSize: 1)).Should().Be(3);
    }

    [Fact]
    public async Task ACount_NeverReadsPastTheEndOfItsRange()
    {
        var to = Latest.AddMilliseconds(5);
        var bounds = new List<DateTime?>();

        var count = await CountAsync([to, to.AddMicroseconds(1), Latest], pageSize: 1, to, bounds: bounds);

        count.Should().Be(2);
        bounds.Should().OnlyContain(bound => bound <= to);
    }

    [Fact]
    public async Task ACount_FailsOnASourceThatIgnoresItsBound()
    {
        var count = () => FindFilteredFetch.CountAsync(
            (_, _) => Task.FromResult<IReadOnlyList<DateTime>>([Latest, Latest.AddMinutes(-1)]),
            at => at.ToMills(), _ => true, to: null, pageSize: 10);

        await count.Should().ThrowAsync<InvalidOperationException>();
    }
}
