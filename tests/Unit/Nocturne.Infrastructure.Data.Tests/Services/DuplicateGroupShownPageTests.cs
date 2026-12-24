using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services.Deduplication;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Services;

/// <summary>
/// A page of the spans <see cref="DuplicateGroupServing.ReadShownPageAsync{TResult}"/> shows is the start of what
/// <see cref="DuplicateGroupServing.ReadShownOnceAsync{TResult}"/> shows of the whole window, at every page size,
/// for each shape of duplicate group: led by a span the table does not serve, led by a deleted span, shown
/// through a copy that starts outside every page, hidden by a primary outside the window, a deleted copy,
/// copies that tie other spans on the start, and copies stored together, of which the lowest id is shown.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DuplicateGroupShownPageTests : IDisposable
{
    private const string Served = "Override";
    private const string Unserved = "Exercise";

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000009");
    private static readonly DateTime Origin = new(2026, 8, 1, 6, 0, 0, DateTimeKind.Utc);

    private readonly StatementRecorder _statements = new();
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;

    public DuplicateGroupShownPageTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test", _statements);
        _context = _db.CreateContext();
        Seed();
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task Every_page_is_the_start_of_the_whole_window(bool descending, bool includingDeleted, bool keepDeleted)
    {
        var whole = await WholeAsync(descending, includingDeleted, keepDeleted);

        for (var limit = 1; limit <= whole.Count; limit++)
        {
            var page = await DuplicateGroupServing.ReadShownPageAsync(
                _context, Rows(includingDeleted), Shown(), keepDeleted,
                new ShownPage(s => s.StartTimestamp, descending, limit),
                (shown, token) => InOrder(shown, descending).Take(limit).Select(s => s.LegacyId!).ToListAsync(token),
                default);
            page.Should().Equal(whole.Take(limit), $"a page of {limit}");
        }
    }

    [Fact]
    public async Task A_page_whose_spans_are_all_shown_whatever_their_groups_reads_no_group()
    {
        _statements.Clear();

        (await DuplicateGroupServing.ReadShownPageAsync(
                _context, Rows(includingDeleted: false), Shown(), keepDeleted: false,
                new ShownPage(s => s.StartTimestamp, Descending: true, 1),
                (shown, token) => InOrder(shown, descending: true).Take(1).Select(s => s.LegacyId!).ToListAsync(token),
                default))
            .Should().Equal("e1");
        _statements.All.Should().NotContain(s => s.Contains("linked_records", StringComparison.OrdinalIgnoreCase),
            "no copy sorts at or before the newest span that is no copy");
    }

    [Fact]
    public async Task The_whole_window_shows_each_group_once()
    {
        (await WholeAsync(descending: true, includingDeleted: false, keepDeleted: false))
            .Should().Equal("e1", "a", "b1", "x80a", "c2", "x80b", "d2", "m3", "g2", "k1", "h30", "h20", "f3");
        (await WholeAsync(descending: false, includingDeleted: true, keepDeleted: true))
            .Should().Equal("f3", "h20", "h30", "k", "k1", "g2", "m3", "d1", "d2", "x80a", "c2", "x80b", "b1", "a", "e1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_that_runs_on_past_its_last_span_holds_the_copies_it_runs_on_to(bool descending)
    {
        var ordered = await WholeAsync(descending, includingDeleted: false, keepDeleted: false);
        var starts = ordered.ToDictionary(key => key, key => Shape(key).Start);

        for (var limit = 1; limit <= ordered.Count; limit++)
        {
            var reach = Reach(starts[ordered[limit - 1]], descending);
            var expected = ordered.Where((key, i) => i < limit || Reaches(starts[key], reach, descending));

            var page = await DuplicateGroupServing.ReadShownPageAsync(
                _context, Rows(includingDeleted: false), Shown(), keepDeleted: false,
                new ShownPage(s => s.StartTimestamp, descending, limit, last => last.AddMinutes(descending ? -10 : 10)),
                async (shown, token) =>
                {
                    var spans = await InOrder(shown, descending).ToListAsync(token);
                    var through = Reach((int)(spans[limit - 1].StartTimestamp - Origin).TotalMinutes, descending);
                    return spans.Where((s, i) => i < limit || Reaches((int)(s.StartTimestamp - Origin).TotalMinutes, through, descending))
                        .Select(s => s.LegacyId!).ToList();
                },
                default);
            page.Should().Equal(expected, $"a page of {limit} runs on ten minutes past its last span");
        }
    }

    private static int Reach(int start, bool descending) => descending ? start - 10 : start + 10;

    private static bool Reaches(int start, int reach, bool descending) => descending ? start >= reach : start <= reach;

    private Task<List<string>> WholeAsync(bool descending, bool includingDeleted, bool keepDeleted) =>
        DuplicateGroupServing.ReadShownOnceAsync(
            _context, Rows(includingDeleted), Shown(), keepDeleted,
            (shown, token) => InOrder(shown, descending).Select(s => s.LegacyId!).ToListAsync(token),
            default);

    private IQueryable<StateSpanEntity> Rows(bool includingDeleted) =>
        (includingDeleted ? _context.StateSpans.IncludingDeleted() : _context.StateSpans).AsNoTracking()
            .Where(s => s.Category == Served && s.StartTimestamp <= Origin.AddMinutes(150));

    private IQueryable<StateSpanEntity> Shown() => _context.StateSpans.AsNoTracking().Where(s => s.Category == Served);

    private static IQueryable<StateSpanEntity> InOrder(IQueryable<StateSpanEntity> spans, bool descending) =>
        (descending ? spans.OrderByDescending(s => s.StartTimestamp) : spans.OrderBy(s => s.StartTimestamp)).ThenBy(s => s.Id);

    /// <summary>One span: its id's last digits, start and arrival in minutes, and its group.</summary>
    private sealed record SpanShape(
        string Key, int Id, int Start, int Arrived, bool Served = true, bool Copy = false, bool Deleted = false, string? Group = null);

    /// <summary>
    /// <c>e0</c> starts outside the window (150 minutes) and hides its copy <c>e2</c>, and only here is
    /// a group <c>m</c>, whose copies <c>m2</c> and <c>m3</c> were stored in one save; the rest as in the API's <c>ShownOncePlanFixture.Shapes</c>.
    /// </summary>
    private static readonly SpanShape[] Shapes =
    [
        new("a", 10, 100, 100),
        new("b1", 21, 90, 90, Group: "b"),
        new("b2", 20, 90, 91, Copy: true, Group: "b"),
        new("c1", 31, 80, 80, Served: false, Group: "c"),
        new("c2", 32, 80, 81, Copy: true, Group: "c"),
        new("x80a", 30, 80, 80),
        new("x80b", 33, 80, 80),
        new("d1", 41, 70, 70, Deleted: true, Group: "d"),
        new("d2", 42, 70, 71, Copy: true, Group: "d"),
        new("e1", 51, 140, 60),
        new("e0", 50, 200, 59, Group: "e0"),
        new("e2", 52, 60, 61, Copy: true, Group: "e0"),
        new("f1", 61, 50, 50, Served: false, Group: "f"),
        new("f2", 62, 50, 53, Copy: true, Group: "f"),
        new("f3", 63, 10, 51, Copy: true, Group: "f"),
        new("g1", 91, 40, 40, Served: false, Group: "g"),
        new("g2", 92, 40, 41, Copy: true, Group: "g"),
        new("g3", 93, 5, 42, Copy: true, Group: "g"),
        new("k1", 71, 35, 35, Group: "k"),
        new("k", 70, 35, 36, Copy: true, Deleted: true, Group: "k"),
        new("m1", 101, 45, 45, Served: false, Group: "m"),
        new("m2", 103, 45, 46, Copy: true, Group: "m"),
        new("m3", 102, 45, 46, Copy: true, Group: "m"),
        new("h30", 80, 30, 30),
        new("h20", 81, 20, 20),
    ];

    private static SpanShape Shape(string key) => Shapes.Single(s => s.Key == key);

    private void Seed()
    {
        var canonicals = new Dictionary<string, Guid>();
        foreach (var shape in Shapes)
        {
            var id = Guid.Parse($"00000000-0000-0000-0000-{shape.Id:D12}");
            _context.StateSpans.Add(new StateSpanEntity
            {
                Id = id,
                TenantId = TenantId,
                Category = shape.Served ? Served : Unserved,
                State = "Active",
                StartTimestamp = Origin.AddMinutes(shape.Start),
                LegacyId = shape.Key,
            });
            _context.SaveChanges();

            var arrived = Origin.AddMinutes(shape.Arrived);
            DateTime? deleted = shape.Deleted ? arrived : null;
            _context.StateSpans.IgnoreQueryFilters().Where(s => s.Id == id).ExecuteUpdate(s => s
                .SetProperty(e => e.IsDuplicate, shape.Copy)
                .SetProperty(e => e.CreatedAt, arrived)
                .SetProperty(e => e.DeletedAt, deleted));

            if (shape.Group is { } group)
            {
                _context.LinkedRecords.Add(new LinkedRecordEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = TenantId,
                    CanonicalId = canonicals.TryGetValue(group, out var canonical) ? canonical : canonicals[group] = Guid.NewGuid(),
                    RecordType = "statespan",
                    RecordId = id,
                    DataSource = "loop",
                    IsPrimary = !shape.Copy,
                });
                _context.SaveChanges();
            }
        }
    }
}
