using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// What a public share is served of a state span: its start, its end and its kind, with the start clipped to
/// the window of a share without full history. SQLite holds no row level security, so a reader here sees every
/// row and only the repository narrows it.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class StateSpanShareReadTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WindowStart = Now.AddHours(-24);
    private static readonly Guid SpanId = Guid.Parse("0195a000-0000-7000-8000-00000000beef");

    private const string Kind = nameof(DataExclusionState.UserMarked);
    private const string Source = "secret-source";
    private const string OriginalId = "secret-original-id";
    private const string Category = nameof(StateSpanCategory.DataExclusion);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(Guid.NewGuid(), "test");
    private readonly NocturneDbContext _context;
    private readonly CategoryReadContext _reader = new();
    private readonly StateSpanRepository _spans;

    public StateSpanShareReadTests()
    {
        _context = _db.CreateContext();
        _context.Clock = new FakeTimeProvider(Now);
        _context.ReadingFrom(reader: _reader);
        _spans = new StateSpanRepository(
            _context.AsFactory(), Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<StateSpanRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
    }

    public enum Read { List, InCategories, ByCategory, ByCategories, ByCategoriesUnbounded, ActiveAt, AllCopies, Exclusions }

    /// <summary>Every list read, each with a flag off and on.</summary>
    public static TheoryData<Read, bool> EveryRead
    {
        get
        {
            var reads = new TheoryData<Read, bool>();
            foreach (var read in Enum.GetValues<Read>())
            {
                reads.Add(read, false);
                reads.Add(read, true);
            }

            return reads;
        }
    }

    private async Task<IReadOnlyList<StateSpan>> RunAsync(Read read, DateTime from, DateTime to) => read switch
    {
        Read.List => [.. await _spans.GetStateSpansAsync(StateSpanCategory.DataExclusion, from: from, to: to)],
        Read.InCategories => [.. await _spans.GetStateSpansInCategoriesAsync(
            [StateSpanCategory.DataExclusion], null, from, to, null, null, 100, 0, true)],
        Read.ByCategory => [.. await _spans.GetByCategory(StateSpanCategory.DataExclusion, from, to)],
        // The chart asks for every category it draws at once, pump modes included.
        Read.ByCategories => (await _spans.GetByCategories(
            [StateSpanCategory.PumpMode, StateSpanCategory.TemporaryTarget, StateSpanCategory.DataExclusion], from, to))
            [StateSpanCategory.DataExclusion],
        Read.ByCategoriesUnbounded => (await _spans.GetByCategories([StateSpanCategory.DataExclusion]))
            [StateSpanCategory.DataExclusion],
        Read.ActiveAt => await _spans.GetActiveAtAsync(StateSpanCategory.DataExclusion, null, to) is { } active ? [active] : [],
        Read.AllCopies => await _spans.GetAllCopiesAsync(StateSpanCategory.DataExclusion, from, to),
        _ => await _spans.GetDataExclusionsAsync(from, to),
    };

    private async Task SeedAsync(DateTime start, DateTime? end, string category = Category, string kind = Kind)
    {
        _context.StateSpans.Add(new StateSpanEntity
        {
            Id = SpanId,
            Category = category,
            State = kind,
            StartTimestamp = start,
            EndTimestamp = end,
            Source = Source,
            LegacyId = OriginalId,
            MetadataJson = """{"markedBy":"secret-maker"}""",
        });
        await _context.SaveChangesAsync();
    }

    private void ReadAsShare(bool fullHistory)
    {
        _reader.MarkShare();
        _reader.SetFullHistory(fullHistory);
    }

    [Theory]
    [MemberData(nameof(EveryRead))]
    public async Task AShare_IsServedOnlyTheBoundsAndKind(Read read, bool fullHistory)
    {
        await SeedAsync(Now.AddHours(-3), null);
        ReadAsShare(fullHistory);

        var span = (await RunAsync(read, Now.AddHours(-6), Now)).Should().ContainSingle().Subject;

        span.Should().BeEquivalentTo(new StateSpan
        {
            Category = StateSpanCategory.DataExclusion,
            State = Kind,
            StartTimestamp = Now.AddHours(-3),
        });
        JsonSerializer.Serialize(span).Should().NotContain("secret").And.NotContain(SpanId.ToString());
    }

    [Theory]
    [MemberData(nameof(EveryRead))]
    public async Task ASharesStart_IsTheWindowsStartOnlyWhenItsHistoryIsLimited(Read read, bool fullHistory)
    {
        await SeedAsync(Now.AddHours(-40), null);
        ReadAsShare(fullHistory);

        var span = (await RunAsync(read, Now.AddHours(-48), Now)).Should().ContainSingle().Subject;

        span.StartTimestamp.Should().Be(fullHistory ? Now.AddHours(-40) : WindowStart);
        span.EndTimestamp.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(EveryRead))]
    public async Task AMember_IsServedTheWholeSpanFromItsRealStart(Read read, bool clamped)
    {
        await SeedAsync(Now.AddHours(-40), null);
        if (clamped)
            _reader.ClampMemberHistory();

        var span = (await RunAsync(read, Now.AddHours(-48), Now)).Should().ContainSingle().Subject;

        span.StartTimestamp.Should().Be(Now.AddHours(-40));
        span.Id.Should().Be(OriginalId);
        span.Source.Should().Be(Source);
        span.Metadata.Should().ContainKey("markedBy");
        span.CreatedAt.Should().NotBeNull();
    }

    /// <summary>A share that asks by a time before its window would otherwise find out where the span really starts.</summary>
    [Theory]
    [MemberData(nameof(EveryRead))]
    public async Task AClampedShare_CannotFindTheRealStartByAskingForAnEarlierWindow(Read read, bool fullHistory)
    {
        await SeedAsync(Now.AddHours(-40), null);
        ReadAsShare(fullHistory);

        var found = await RunAsync(read, Now.AddHours(-50), Now.AddHours(-30));

        found.Should().HaveCount(fullHistory || read is Read.ByCategoriesUnbounded ? 1 : 0);
    }

    [Theory]
    [InlineData(-25, 0)]
    [InlineData(-23, 1)]
    public async Task AClampedShare_ReadsAPeriodThatEndedInsideItsWindowOnly(int endedHoursAgo, int expected)
    {
        await SeedAsync(Now.AddHours(-40), Now.AddHours(endedHoursAgo));
        ReadAsShare(fullHistory: false);

        var found = await RunAsync(Read.Exclusions, Now.AddHours(-48), Now);

        found.Should().HaveCount(expected);
        found.Should().OnlyContain(s => s.StartTimestamp == WindowStart && s.EndTimestamp == Now.AddHours(endedHoursAgo));
    }

    [Theory]
    [InlineData(false, -25, 0)]
    [InlineData(false, -24, 1)]
    [InlineData(true, -25, 1)]
    public async Task AShare_IsListedThePeriodsThatReachIntoItsWindow(bool fullHistory, int endedHoursAgo, int expected)
    {
        await SeedAsync(Now.AddHours(-40), Now.AddHours(endedHoursAgo));
        ReadAsShare(fullHistory);

        (await RunAsync(Read.List, Now.AddHours(-48), Now)).Should().HaveCount(expected);
    }

    /// <summary>Its start clipped to the window, an exercise past its longest run would look as if it still ran.</summary>
    [Theory]
    [InlineData(StateSpanCategory.Exercise, -23, false, 1)]
    [InlineData(StateSpanCategory.Exercise, -25, false, 0)]
    [InlineData(StateSpanCategory.Exercise, -25, true, 1)]
    [InlineData(StateSpanCategory.Illness, -25, false, 1)]
    public async Task AClampedShare_IsNotServedAnExerciseWithNoEndPastItsLongestRun(
        StateSpanCategory category, int startedHoursAgo, bool fullHistory, int expected)
    {
        await SeedAsync(Now.AddHours(startedHoursAgo), null, category.ToString());
        ReadAsShare(fullHistory);

        (await _spans.GetByCategories([category], WindowStart, Now))[category].Should().HaveCount(expected);
        (await _spans.GetStateSpansAsync(category)).Should().HaveCount(expected);
    }

    [Fact]
    public async Task AShare_CannotFindTheSourceByAskingForIt()
    {
        await SeedAsync(Now.AddHours(-3), null);
        Task<IEnumerable<StateSpan>> BySource() => _spans.GetStateSpansInCategoriesAsync(
            [StateSpanCategory.DataExclusion], null, null, null, Source, null, 100, 0, true);
        (await BySource()).Should().ContainSingle("the owner may filter by source");

        ReadAsShare(fullHistory: true);

        (await BySource()).Should().BeEmpty();
        (await _spans.CountStateSpansInCategoriesAsync([StateSpanCategory.DataExclusion], null, null, null, Source, null))
            .Should().Be(0);
        (await _spans.CountStateSpansAsync(source: Source)).Should().Be(0);
        (await _spans.CountStateSpansAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(OriginalId)]
    [InlineData("0195a000-0000-7000-8000-00000000beef")]
    public async Task AShare_FindsNoSpanById(string id)
    {
        await SeedAsync(Now.AddHours(-3), null, nameof(StateSpanCategory.Illness));
        (await _spans.GetStateSpanByIdAsync(id)).Should().NotBeNull("the owner finds it");
        (await _spans.GetActivityStateSpanByIdAsync(id)).Should().NotBeNull("the owner finds it");

        ReadAsShare(fullHistory: true);

        (await _spans.GetStateSpanByIdAsync(id)).Should().BeNull();
        (await _spans.GetActivityStateSpanByIdAsync(id)).Should().BeNull();
    }

    [Fact]
    public async Task AShare_IsServedNoActivity()
    {
        await SeedAsync(Now.AddHours(-3), null, nameof(StateSpanCategory.Illness));
        (await _spans.GetActivityStateSpansAsync()).Should().ContainSingle("the owner reads it");

        ReadAsShare(fullHistory: true);

        (await _spans.GetActivityStateSpansAsync()).Should().BeEmpty();
    }

    /// <summary>
    /// The data overview counts spans by day and lists their sources, and v3's lastModified says when one last
    /// changed. Neither is a bound or a kind.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOverviewAndTheLastChange_TellAShareNothingOfASpan(bool share)
    {
        await SeedAsync(Now.AddHours(-3), null);
        if (share)
            ReadAsShare(fullHistory: true);

        var overview = DataOverviewTables.All.Single(t => t.CountsKey == SourceDataTypes.StateSpans);
        var lastModified = new CollectionLastModifiedReader(_context.AsFactory());

        overview.Timestamps(_context).Count().Should().Be(share ? 0 : 1);
        overview.Sources(_context)!.Count().Should().Be(share ? 0 : 1);
        overview.TimestampsInRange(_context, Now.AddDays(-1), Now, null)!.Count().Should().Be(share ? 0 : 1);
        (await lastModified.LastModifiedAsync(ApplicationConstants.ApiRoutes.Native.Treatments, default))
            .HasValue.Should().Be(!share);
    }

    /// <summary>A table a scope governs is described to a share in full, source and change times included.</summary>
    [Fact]
    public async Task TheOverview_StillTellsAShareOfTheReadingsItMaySee()
    {
        _context.SensorGlucose.Add(new SensorGlucoseEntity { Id = Guid.NewGuid(), Timestamp = Now, DataSource = "sensor" });
        await _context.SaveChangesAsync();
        ReadAsShare(fullHistory: true);

        DataOverviewTables.All.Single(t => t.CountsKey == SourceDataTypes.Glucose).Sources(_context)!
            .Should().Equal("sensor");
    }
}
