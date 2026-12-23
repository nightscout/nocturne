using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
///     Paging a source that keeps created_at as text, sorts and compares it as text, and holds documents that do not
///     read as a record.
/// </summary>
[Trait("Category", "Unit")]
public class BackwardTimePagerTests
{
    private const int PageSize = 2;

    private sealed class Doc : ProcessableDocumentBase
    {
        public override string? Id { get; set; }
        public override string? CreatedAt { get; set; }
        public override long Mills { get; set; }
        public override int? UtcOffset { get; set; }
        public bool Unreadable { get; init; }
    }

    private static Doc[] Docs(params string[] createdAts) =>
        [.. createdAts.Select((at, i) => new Doc { Id = $"{i}", CreatedAt = at.TrimEnd('!'), Unreadable = at.EndsWith('!') })];

    /// <summary>The ids the crawl gives, of a source that serves at most <paramref name="cap"/> documents a page.</summary>
    private static async Task<List<string?>> CrawlAsync(
        Doc[] source, DateTime? from = null, int widest = 10, int cap = int.MaxValue, Func<Doc[], DateTime?>? oldestOf = null)
    {
        var ids = new List<string?>();
        await foreach (var page in BackwardTimePager.PageAsync<Doc>(
            from, null, PageSize, widest,
            (bound, count) =>
            {
                Doc[] served =
                [
                    .. source
                        .Where(d => bound is not { } at
                            || string.CompareOrdinal(d.CreatedAt, BackwardTimePager.CreatedAtUpperBound(at)) <= 0)
                        .OrderByDescending(d => d.CreatedAt, StringComparer.Ordinal)
                        .Take(Math.Min(count, cap)),
                ];
                return Task.FromResult(new TimePage<Doc>([.. served.Where(d => !d.Unreadable)], served.Length));
            },
            oldestOf ?? (page => BackwardTimePager.OldestWrittenCreatedAt(page, d => d.CreatedAt)),
            BackwardTimePager.CreatedAtAdmittedThrough,
            NullLogger.Instance, "test", "treatments"))
            ids.AddRange(page.Select(d => d.Id));
        return ids;
    }

    [Theory]
    [InlineData("+10:00")]
    [InlineData("-05:00")]
    public async Task RecordsWrittenWithAnOffsetAreAllReadOnce(string offset)
    {
        var source = Docs([.. Enumerable.Range(0, 15).Select(hour => $"2026-03-01T{hour:D2}:30:00{offset}")]);

        (await CrawlAsync(source)).Should().BeEquivalentTo(source.Select(d => d.Id));
    }

    [Theory]
    [InlineData("2026-03-01T10:00:00Z", true)]
    [InlineData("2026-03-01T12:00:00Z", true)]
    [InlineData("2026-03-01T09:59:59.999Z", false)]
    [InlineData("2026-03-01T12:00:00.001Z", false)]
    [InlineData("2026-03-01T06:00:00-05:00", true)]
    [InlineData("2026-03-01T21:00:00+10:00", true)]
    [InlineData("2026-03-01T11:00:00+10:00", false)]
    [InlineData("no date", true)]
    [InlineData(null, true)]
    public void AWindowIsComparedWithTheInstantOfARecord_AndKeepsOneItCannotDate(string? createdAt, bool within) =>
        BackwardTimePager.CreatedAtWithin(
                createdAt,
                new DateTime(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc))
            .Should().Be(within);

    [Fact]
    public async Task AFullPageWithAnUnreadableDocumentIsNotTheLast()
    {
        var source = Docs("2026-03-01T04:00:00Z", "2026-03-01T03:00:00Z!", "2026-03-01T02:00:00Z", "2026-03-01T01:00:00Z");

        (await CrawlAsync(source)).Should().Equal("0", "2", "3");
    }

    /// <summary>A caller that cannot go on without a time throws there, as the migration does.</summary>
    [Fact]
    public async Task AFullPageWithNoReadableDocumentAsksTheCallerForItsTime()
    {
        var crawl = () => CrawlAsync(
            Docs("2026-03-01T04:00:00Z!", "2026-03-01T03:00:00Z!", "2026-03-01T02:00:00Z"),
            oldestOf: page => page.Length == 0 ? throw new InvalidOperationException("No readable record.") : null);

        await crawl.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ACrowdedMillisecondWithAnUnreadableDocumentIsWidenedAndReadWhole()
    {
        const string crowded = "2026-03-01T04:00:00.500Z";
        var source = Docs(crowded, crowded + "!", crowded, crowded, crowded, "2026-03-01T03:00:00.000Z");

        (await CrawlAsync(source)).Should().BeEquivalentTo("0", "2", "3", "4", "5");
    }

    [Fact]
    public async Task SteppingOverACrowdedMillisecondSkipsNoOther()
    {
        const string crowded = "2026-03-01T04:00:00.500Z";
        var source = Docs(crowded, crowded, crowded, "2026-03-01T04:00:00.499Z", "2026-03-01T03:59:59.900Z");

        (await CrawlAsync(source, cap: PageSize)).Should().Contain(["3", "4"]);
    }

    [Fact]
    public async Task EveryRecordAtTheStartOfTheWindowIsRead()
    {
        const string start = "2026-03-01T04:00:00.000Z";

        (await CrawlAsync(Docs("2026-03-01T04:00:01.000Z", start, start), new DateTime(2026, 3, 1, 4, 0, 0, DateTimeKind.Utc)))
            .Should().BeEquivalentTo("0", "1", "2");
    }

    [Fact]
    public async Task ATimeFinerThanAMillisecondDoesNotStopTheCrawl()
    {
        const string fine = "2026-03-01T04:00:00.500500Z";

        (await CrawlAsync(Docs(fine, fine, "2026-03-01T03:00:00.000Z"))).Should().BeEquivalentTo("0", "1", "2");
    }

    [Theory]
    [InlineData(100, 1_000)]
    [InlineData(1_000, 10_000)]
    [InlineData(5_000, 10_000)]
    [InlineData(20_000, 20_000)]
    public void APageWidensTenfoldToAtMostTenThousand(int pageSize, int widest) =>
        BackwardTimePager.WidestPageSize(pageSize).Should().Be(widest);
}
