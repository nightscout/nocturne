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
/// The statistics, legacy and alert reads leave out readings the sensor marked invalid, in SQL before
/// the limit, so a long sensor-error episode cannot fill a page; the canonical and every-stream reads
/// still return them, marked.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "SensorGlucose")]
public class SensorGlucoseRepositoryQualityTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly DateTime Start = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly SensorGlucoseRepository _repo;

    private readonly Mock<IDataEventSink<Entry>> _entrySink = new();

    public SensorGlucoseRepositoryQualityTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);
        _context = _db.CreateContext();
        _repo = new SensorGlucoseRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System,
            entrySink: _entrySink.Object);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Two trusted readings, then an episode of invalid ones longer than the page.</summary>
    private async Task SeedEpisodeAsync()
    {
        await _repo.CreateAsync(Reading(0, 110, null), WriteOrigin.Live);
        await _repo.CreateAsync(Reading(5, 112, SensorGlucoseQuality.Uncertain), WriteOrigin.Live);
        for (var minute = 10; minute <= 60; minute += 5)
            await _repo.CreateAsync(Reading(minute, 50, SensorGlucoseQuality.Invalid), WriteOrigin.Live);
    }

    [Theory]
    [InlineData(GlucoseStreams.Canonical)]
    [InlineData(GlucoseStreams.All)]
    public async Task ACanonicalOrEveryStreamRead_ReturnsInvalidReadingsMarked(GlucoseStreams streams)
    {
        await SeedEpisodeAsync();

        var newest = (await _repo.GetAsync(null, null, null, null, limit: 1, streams: streams)).Single();

        newest.Quality.Should().Be(SensorGlucoseQuality.Invalid);
    }

    [Theory]
    [InlineData(GlucoseStreams.All)]
    [InlineData(GlucoseStreams.Canonical)]
    [InlineData(GlucoseStreams.CanonicalExcludingEphemeral)]
    public async Task AnAnalyticsRead_LeavesOutInvalidReadingsBeforeTheLimit(GlucoseStreams streams)
    {
        await SeedEpisodeAsync();

        var read = await _repo.GetForAnalyticsAsync(null, null, null, null, limit: 2, streams: streams);

        read.Select(r => r.Mgdl).Should().Equal(112, 110);
    }

    [Theory]
    [InlineData(GlucoseStreams.All)]
    [InlineData(GlucoseStreams.Canonical)]
    [InlineData(GlucoseStreams.CanonicalExcludingEphemeral)]
    public async Task AnEntriesRead_LeavesOutInvalidReadingsBeforeTheLimit(GlucoseStreams streams)
    {
        await SeedEpisodeAsync();

        var read = await _repo.GetForEntriesAsync(null, null, null, null, limit: 2, streams: streams);
        var byValue = await _repo.GetForEntriesByValueAsync(null, null, null, limit: 2, offset: 0, descending: false, streams: streams);

        read.Select(r => r.Mgdl).Should().Equal(112, 110);
        byValue.Select(r => r.Mgdl).Should().Equal(110, 112);
    }

    [Fact]
    public async Task AReadForStatistics_LeavesOutReadingsWithoutAValueBeforeTheLimit()
    {
        await _repo.CreateAsync(Reading(0, 110, null), WriteOrigin.Live);
        await _repo.CreateAsync(Reading(5, 0, null), WriteOrigin.Live);
        await _repo.CreateAsync(Reading(10, 0, SensorGlucoseQuality.Valid), WriteOrigin.Live);

        (await _repo.GetForAnalyticsAsync(null, null, null, null, limit: 1)).Single().Mgdl.Should().Be(110);
        (await _repo.CountByPatientDeviceAsync(Start, Start.AddHours(1))).Single().Count.Should().Be(1);
        (await _repo.GetUsableTimesAsync(Start, Start.AddHours(1))).Should().Equal(Start);
        (await _repo.CountTrustedAsync(null, null)).Should().Be(3, "the list of the readings keeps them");
    }

    [Fact]
    public async Task TheFirstUsableTime_IsThatOfTheOldestReadingWithAValue()
    {
        (await _repo.GetFirstUsableTimeAsync()).Should().BeNull();
        await _repo.CreateAsync(Reading(0, 0, null), WriteOrigin.Live);
        await _repo.CreateAsync(Reading(5, 50, SensorGlucoseQuality.Invalid), WriteOrigin.Live);
        await _repo.CreateAsync(Reading(15, 120, null), WriteOrigin.Live);
        await _repo.CreateAsync(Reading(10, 110, null), WriteOrigin.Live);

        (await _repo.GetFirstUsableTimeAsync()).Should().Be(Start.AddMinutes(10));
    }

    [Fact]
    public async Task ATrustedRead_LeavesOutInvalidReadingsBeforeTheLimit_AndKeepsTheWholeRecord()
    {
        await SeedEpisodeAsync();

        var read = (await _repo.GetTrustedAsync(null, null, limit: 2, offset: 0, descending: true)).ToList();

        read.Select(r => r.Mgdl).Should().Equal(112, 110);
        read[0].Quality.Should().Be(SensorGlucoseQuality.Uncertain);
        (await _repo.CountTrustedAsync(null, null)).Should().Be(2);
        (await _repo.GetTrustedAsync(null, null, limit: 1, offset: 0, descending: true))
            .Single().Mgdl.Should().Be(112, "eleven invalid readings after it do not hide the last trusted one");
    }

    [Fact]
    public async Task AnEntriesReadOfDeletedRows_ServesAnInvalidReadingAsDeleted()
    {
        await _repo.CreateAsync(Reading(0, 110, null), WriteOrigin.Live);
        await _repo.CreateAsync(Reading(5, 50, SensorGlucoseQuality.Invalid), WriteOrigin.Live);

        var read = await _repo.GetForEntriesIncludingDeletedAsync(
            null, null, null, limit: 10, offset: 0, descending: true, orderByValue: false, GlucoseStreams.Canonical);

        read.Select(r => (r.Record.Mgdl, r.Deleted)).Should().Equal((50d, true), (110d, false));
    }

    [Fact]
    public async Task TheEntriesCount_LeavesOutInvalidReadings()
    {
        await SeedEpisodeAsync();

        (await _repo.CountForEntriesAsync(null, null, null, GlucoseStreams.Canonical)).Should().Be(2);
        (await _repo.CountAsync(null, null, null, null, patientDeviceId: null)).Should().Be(13);
    }

    [Fact]
    public async Task History_DeliversAnInvalidReadingAsDeleted()
    {
        await _repo.CreateAsync(Reading(0, 110, null), WriteOrigin.Live);
        await _repo.CreateAsync(Reading(5, 50, SensorGlucoseQuality.Invalid), WriteOrigin.Live);

        var page = await _repo.GetCanonicalModifiedSinceAsync(0, 10);

        page.Select(r => (r.Record.Mgdl, r.Deleted)).Should().BeEquivalentTo([(110d, false), (50d, true)]);
    }

    [Fact]
    public async Task History_DeliversAReadingInvalidatedAfterItWonItsBucket_AsDeleted_BesideTheOtherStreamsReading()
    {
        var winner = await _repo.CreateAsync(Reading(0, 110, null, source: "a-cgm"), WriteOrigin.Live);
        var other = await _repo.CreateAsync(Reading(1, 112, null, source: "b-cgm"), WriteOrigin.Live);
        (await _repo.GetCanonicalModifiedSinceAsync(0, 10)).Select(r => r.Record.Id).Should().Equal(winner.Id);

        winner.Quality = SensorGlucoseQuality.Invalid;
        await _repo.UpdateAsync(winner.Id, winner, WriteOrigin.Live);

        var page = await _repo.GetCanonicalModifiedSinceAsync(0, 10);
        page.Select(r => (r.Record.Id, r.Deleted)).Should().BeEquivalentTo([(winner.Id, true), (other.Id, false)]);

        var entries = await _repo.GetForEntriesIncludingDeletedAsync(
            null, null, null, limit: 10, offset: 0, descending: true, orderByValue: false, GlucoseStreams.Canonical);
        entries.Select(r => (r.Record.Id, r.Deleted)).Should().BeEquivalentTo([(winner.Id, true), (other.Id, false)]);
    }

    [Fact]
    public async Task History_LeavesOutALiveDuplicate()
    {
        var kept = await _repo.CreateAsync(Reading(0, 110, null), WriteOrigin.Live);
        var copy = await _repo.CreateAsync(Reading(1, 111, null, source: "z-cgm"), WriteOrigin.Live);
        await _context.SensorGlucose.Where(e => e.Id == copy.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsDuplicate, true).SetProperty(e => e.IsSecondaryStream, false));

        var page = await _repo.GetCanonicalModifiedSinceAsync(0, 10);

        page.Select(r => r.Record.Id).Should().Equal(kept.Id);
    }

    [Fact]
    public async Task TheStreamReadsForAlerts_LeaveOutInvalidReadings()
    {
        await SeedEpisodeAsync();
        var newest = (await _repo.GetAsync(null, null, null, null, limit: 1)).Single();

        var predecessor = await _repo.GetStreamPredecessorAsync(newest, Start.AddHours(-1));
        var series = await _repo.GetStreamSeriesAsync(newest, Start.AddHours(-1));

        predecessor!.Mgdl.Should().Be(112);
        series.Select(r => r.Reading.Mgdl).Should().Equal(110, 112);
    }

    [Fact]
    public async Task ALiveInvalidReading_DoesNotReachTheLegacyFeed()
    {
        await _repo.CreateAsync(Reading(0, 110, null), WriteOrigin.Live);
        await _repo.CreateAsync(Reading(5, 50, SensorGlucoseQuality.Invalid), WriteOrigin.Live);

        _entrySink.Verify(s => s.OnCreatedAsync(
            It.Is<IReadOnlyList<Entry>>(e => e.Single().Mgdl == 110), It.IsAny<CancellationToken>()), Times.Once);
        _entrySink.Verify(s => s.OnCreatedAsync(
            It.Is<IReadOnlyList<Entry>>(e => e.Any(x => x.Mgdl == 50)), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static SensorGlucose Reading(int minute, double mgdl, SensorGlucoseQuality? quality, string source = "test-source") => new()
    {
        Timestamp = Start.AddMinutes(minute),
        Mgdl = mgdl,
        DataSource = source,
        Quality = quality,
    };

    [Fact]
    public async Task AnAnalyticsRead_SaysWhichReadingsWerePastTheSensorsRange()
    {
        var at = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        await _repo.CreateAsync(new SensorGlucose { Timestamp = at, Mgdl = 401, OutsideSensorRange = SensorRangeSide.Above }, WriteOrigin.Live);

        (await _repo.GetForAnalyticsAsync(null, null, null, null)).Single().OutsideSensorRange.Should().Be(SensorRangeSide.Above);
    }
}
