using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// The statistics reads leave out readings under a live <see cref="StateSpanCategory.DataExclusion"/> span, in SQL
/// before the limit, as missing data; the alert, legacy and canonical reads still return them.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "SensorGlucose")]
public class SensorGlucoseRepositoryDataExclusionTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly DateTime Start = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly SensorGlucoseRepository _repo;

    public SensorGlucoseRepositoryDataExclusionTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);
        _context = _db.CreateContext();
        _repo = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System,
            entrySink: new Mock<IDataEventSink<Entry>>().Object);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    public static TheoryData<string> States => [.. Enum.GetNames<DataExclusionState>()];

    /// <summary>A reading every five minutes from minute 0 to minute 60.</summary>
    private async Task SeedReadingsAsync()
    {
        for (var minute = 0; minute <= 60; minute += 5)
            await _repo.CreateAsync(Reading(minute, 100 + minute), WriteOrigin.Live);
    }

    private async Task SpanAsync(
        int fromMinute, int? toMinute, string state = nameof(DataExclusionState.SensorError),
        string category = nameof(StateSpanCategory.DataExclusion), bool deleted = false, bool duplicate = false)
    {
        var id = Guid.CreateVersion7();
        _context.StateSpans.Add(new StateSpanEntity
        {
            Id = id,
            TenantId = TestTenantId,
            Category = category,
            State = state,
            StartTimestamp = Start.AddMinutes(fromMinute),
            EndTimestamp = toMinute is { } to ? Start.AddMinutes(to) : null,
            DeletedAt = deleted ? Start : null,
        });
        await _context.SaveChangesAsync();
        if (duplicate)
            await _context.StateSpans.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsDuplicate, true));
    }

    private async Task<IReadOnlyList<int>> AnalyticsMinutesAsync(int limit = 100) =>
        [.. (await _repo.GetForAnalyticsAsync(null, null, null, null, limit: limit, descending: false))
            .Select(r => (int)(r.Timestamp - Start).TotalMinutes)];

    [Theory]
    [MemberData(nameof(States))]
    public async Task AnAnalyticsRead_LeavesOutTheReadingsUnderASpanOfEveryState(string state)
    {
        await SeedReadingsAsync();
        await SpanAsync(10, 25, state);

        (await AnalyticsMinutesAsync()).Should().Equal(0, 5, 25, 30, 35, 40, 45, 50, 55, 60);
    }

    [Fact]
    public async Task AnAnalyticsRead_LeavesOutTheSpanBeforeTheLimit()
    {
        await SeedReadingsAsync();
        await SpanAsync(0, 50);

        (await AnalyticsMinutesAsync(limit: 2)).Should().Equal(50, 55);
    }

    [Fact]
    public async Task AnOpenSpan_LeavesOutEveryReadingFromItsStart()
    {
        await SeedReadingsAsync();
        await SpanAsync(45, null);

        (await AnalyticsMinutesAsync()).Should().Equal(0, 5, 10, 15, 20, 25, 30, 35, 40);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("duplicate")]
    [InlineData("other category")]
    public async Task ASpanThatIsNotALiveDataExclusion_LeavesEveryReadingIn(string kind)
    {
        await SeedReadingsAsync();
        await SpanAsync(
            10, 25,
            state: kind == "other category" ? "Running" : nameof(DataExclusionState.CompressionLow),
            category: kind == "other category" ? nameof(StateSpanCategory.Exercise) : nameof(StateSpanCategory.DataExclusion),
            deleted: kind == "deleted",
            duplicate: kind == "duplicate");

        (await AnalyticsMinutesAsync()).Should().HaveCount(13);
    }

    [Fact]
    public async Task TheCountByDevice_LeavesOutTheReadingsUnderASpan()
    {
        await SeedReadingsAsync();
        await SpanAsync(10, 25);

        var counts = await _repo.CountByPatientDeviceAsync(Start, Start.AddHours(1));

        counts.Sum(c => c.Count).Should().Be(10);
    }

    [Fact]
    public async Task TheAlertLegacyAndCanonicalReads_StillReturnTheReadingsUnderASpan()
    {
        await SeedReadingsAsync();
        await SpanAsync(0, 61);
        var newest = (await _repo.GetAsync(null, null, null, null, limit: 1)).Single();

        (await _repo.GetAsync(null, null, null, null, limit: 100)).Should().HaveCount(13);
        (await _repo.GetForEntriesAsync(null, null, null, null, limit: 100)).Should().HaveCount(13);
        (await _repo.GetTrustedAsync(null, null, limit: 100, offset: 0, descending: true)).Should().HaveCount(13);
        (await _repo.CountForEntriesAsync(null, null, null, GlucoseStreams.Canonical)).Should().Be(13);
        (await _repo.GetStreamSeriesAsync(newest, Start.AddHours(-1))).Should().HaveCount(13);
        (await _repo.GetCanonicalModifiedSinceAsync(0, 100)).Should().OnlyContain(r => !r.Deleted).And.HaveCount(13);
    }

    private static SensorGlucose Reading(int minute, double mgdl) => new()
    {
        Timestamp = Start.AddMinutes(minute),
        Mgdl = mgdl,
        DataSource = "test-source",
    };
}
