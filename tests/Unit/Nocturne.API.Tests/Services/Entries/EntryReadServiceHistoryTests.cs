using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Entries;

/// <summary>
/// The v3 entries <c>history/{lastModified}</c> read pages on <c>srvModified</c> (the server write
/// stamp), as Nightscout's <c>lib/api3/generic/history</c> does, not on the reading's clinical time:
/// a reading edited or backfilled after the client's cursor must reach it however old it is.
/// </summary>
[Trait("Category", "Unit")]
public class EntryReadServiceHistoryTests
{
    private static readonly DateTime Cursor = new(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long CursorMills = Mills(Cursor);

    private readonly Mock<ISensorGlucoseRepository> _sgRepo = new();
    private readonly Mock<IMeterGlucoseRepository> _mgRepo = new();
    private readonly Mock<ICalibrationRepository> _calRepo = new();
    private readonly Mock<IDemoModeService> _demoMode = new();

    public EntryReadServiceHistoryTests()
    {
        _demoMode.Setup(d => d.IsEnabled).Returns(false);
        _sgRepo.Setup(r => r.GetCanonicalModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mgRepo.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _calRepo.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _sgRepo.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _sgRepo.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _mgRepo.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _mgRepo.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _calRepo.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _calRepo.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
    }

    [Fact]
    public async Task ReadingsOlderThanTheCursor_ButWrittenAfterIt_AreDelivered_OldestWriteFirst()
    {
        var backfilled = Sg(Cursor.AddDays(-2), written: Cursor.AddMinutes(1), source: "cgm");
        var edited = Mg(Cursor.AddHours(-6), written: Cursor.AddMinutes(2));
        _sgRepo.Setup(r => r.GetCanonicalModifiedSinceAsync(CursorMills, 1000, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Live(backfilled)]);
        _mgRepo.Setup(r => r.GetModifiedSinceAsync(CursorMills, 1000, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Live(edited)]);

        var page = await CreateSut()
            .GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Type, e.Mills)).Should().Equal(
            ("sgv", Mills(backfilled.Timestamp)),
            ("mbg", Mills(edited.Timestamp)));
        page.Records.Select(e => e.SrvModified).Should().Equal(Mills(backfilled.ModifiedAt), Mills(edited.ModifiedAt));
        page.CursorMills.Should().Be(Mills(edited.ModifiedAt));
        _sgRepo.Verify(
            r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SearchBySrvModified_PagesByWriteStamp_AndLeavesOutDeletedReadings()
    {
        var first = Sg(Cursor.AddDays(-2), written: Cursor.AddMinutes(1), source: "cgm");
        var second = Sg(Cursor.AddDays(-9), written: Cursor.AddMinutes(2), source: "cgm");
        var third = Sg(Cursor.AddDays(-1), written: Cursor.AddMinutes(3), source: "cgm");
        var deleted = Sg(Cursor.AddDays(-3), written: Cursor.AddMinutes(4), source: "cgm");
        ServeGlucoseHistory(new[] { first, second, third, deleted }, deleted: [deleted.Id]);

        var result = await CreateSut().QueryAsync(new EntryQuery
        {
            Find = $"find[srvModified][$gt]={CursorMills}",
            Count = 2,
            Skip = 1,
            ReverseResults = true,
            SortField = ReadSortField.SrvModified,
        });

        result.Select(e => e.Id).Should().Equal(second.Id.ToString(), third.Id.ToString());
    }

    [Fact]
    public async Task SearchBySrvModified_ServesALiveMeterReading_WhoseIdALaterDeletedSensorReadingShares()
    {
        var live = Mg(Cursor.AddHours(-2), written: Cursor.AddMinutes(1), legacyId: "shared-id");
        var deleted = Sg(Cursor.AddHours(-1), written: Cursor.AddMinutes(2), source: "cgm", legacyId: "shared-id");
        ServeHistory(_mgRepo, new[] { live });
        ServeGlucoseHistory(new[] { deleted }, deleted: [deleted.Id]);

        var result = await SearchBySrvModified();

        result.Select(e => (e.Type, e.Id)).Should().Equal(("mbg", "shared-id"));
    }

    [Fact]
    public async Task SearchBySrvModified_HidesALiveSensorReading_ThatALaterDeleteOfTheSameReadingSupersedes()
    {
        var live = Sg(Cursor.AddHours(-1), written: Cursor.AddMinutes(1), source: "cgm", legacyId: "shared-id");
        var deleted = Sg(Cursor.AddHours(-1), written: Cursor.AddMinutes(2), source: "cgm", legacyId: "shared-id");
        ServeGlucoseHistory(new[] { live, deleted }, deleted: [deleted.Id]);

        var result = await SearchBySrvModified();

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task NothingWrittenAfterTheCursor_ReturnsAnEmptyPageWithoutACursor()
    {
        var page = await CreateSut()
            .GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Should().BeEmpty();
        page.CursorMills.Should().BeNull();
    }

    [Fact]
    public async Task DeletedCanonicalReading_SendsItsBucketsNewCanonicalReadingAgain_StampedWithTheLastDelete()
    {
        // Three streams reported into one bucket; the user deleted "c-cgm", then "a-cgm". "b-cgm" wins the
        // bucket now, but its row is older than the cursor.
        var at = Cursor.AddHours(-3);
        var deletedAt = Cursor.AddMinutes(2);
        var earlier = Sg(at.AddSeconds(30), written: Cursor.AddMinutes(1), source: "c-cgm");
        var winner = Sg(at, written: deletedAt, source: "a-cgm");
        var successor = Sg(at.AddMinutes(1), written: Cursor.AddHours(-3), source: "b-cgm");
        ServeGlucoseHistory(new[] { earlier, winner }, deleted: [earlier.Id, winner.Id]);
        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _,
                DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                new[] { successor }.Where(r => r.Timestamp >= from && r.Timestamp <= to).ToList());

        var page = await CreateSut()
            .GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Id, e.IsValid, e.SrvModified)).Should().Equal(
            (earlier.Id.ToString(), (bool?)false, Mills(earlier.ModifiedAt)),
            (winner.Id.ToString(), (bool?)false, Mills(deletedAt)),
            (successor.Id.ToString(), (bool?)true, Mills(deletedAt)));
        page.CursorMills.Should().Be(Mills(deletedAt));
    }

    [Fact]
    public async Task DeletedReadings_AreDeliveredWithIsValidFalse()
    {
        var deletedSg = Sg(Cursor.AddHours(-3), written: Cursor.AddMinutes(1), source: "b-cgm");
        var deletedMg = Mg(Cursor.AddHours(-1), written: Cursor.AddMinutes(3));
        ServeGlucoseHistory(new[] { deletedSg }, deleted: [deletedSg.Id]);
        ServeHistory(_mgRepo, new[] { deletedMg }, deleted: [deletedMg.Id]);

        var page = await CreateSut().GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Id, e.IsValid, e.SrvModified)).Should().Equal(
            (deletedSg.Id.ToString(), (bool?)false, Mills(deletedSg.ModifiedAt)),
            (deletedMg.Id.ToString(), (bool?)false, Mills(deletedMg.ModifiedAt)));
        page.CursorMills.Should().Be(Mills(deletedMg.ModifiedAt));
    }

    [Fact]
    public async Task FullPageEntirelyWithheld_IsSkipped_ForTheNextPage_AndTheCursorAdvances()
    {
        var demo1 = Sg(Cursor.AddDays(-1), written: Cursor.AddMinutes(1), source: DataSources.DemoService);
        var demo2 = Sg(Cursor.AddDays(-1).AddMinutes(5), written: Cursor.AddMinutes(2), source: DataSources.DemoService);
        var real = Mg(Cursor.AddHours(-1), written: Cursor.AddMinutes(3));
        var cursors = new List<long>();
        ServeGlucoseHistory(new[] { demo1, demo2 }, cursors);
        ServeHistory(_mgRepo, new[] { real });

        var page = await CreateSut()
            .GetModifiedSinceAsync(CursorMills, 2);

        page.Records.Select(e => e.SrvModified).Should().Equal(Mills(real.ModifiedAt));
        page.CursorMills.Should().Be(Mills(real.ModifiedAt));
        cursors.Should().Equal(CursorMills, Mills(demo2.ModifiedAt));
    }

    [Fact]
    public async Task TwoTypesFillingTheirLimit_AcrossSharedMilliseconds_PageThroughEveryRowExactlyOnce()
    {
        DateTime At(int ms) => Cursor.AddMilliseconds(ms);
        var meter = new[] { 1, 2, 2, 4, 5, 5, 5, 7 }
            .Select((ms, i) => Mg(Cursor.AddHours(-i), written: At(ms))).ToList();
        var calibrations = new[] { 2, 2, 3, 3, 5, 6, 7, 7 }
            .Select((ms, i) => Cal(Cursor.AddHours(-i), written: At(ms))).ToList();
        ServeHistory(_mgRepo, meter);
        ServeHistory(_calRepo, calibrations);
        var sut = CreateSut();

        var delivered = new List<string>();
        var pageCursors = new List<long>();
        var cursor = CursorMills;
        for (var guard = 0; guard < 50; guard++)
        {
            var page = await sut.GetModifiedSinceAsync(cursor, 3);
            if (page.CursorMills is null)
                break;

            delivered.AddRange(page.Records.Select(e => e.Id!));
            pageCursors.Add(page.CursorMills.Value);
            cursor = page.CursorMills.Value;
        }

        var expected = meter.Select(r => r.Id.ToString()).Concat(calibrations.Select(r => r.Id.ToString()));
        delivered.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(expected);
        pageCursors.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
    }

    /// <summary>
    /// Serves <paramref name="rows"/> the way <c>HistoryPage</c> pages them: written after the
    /// cursor's millisecond, oldest first, <c>limit</c> rows extended to the end of the last row's
    /// millisecond.
    /// </summary>
    private static void ServeHistory<TRecord, TRepo>(
        Mock<TRepo> repo, IReadOnlyList<TRecord> rows, List<long>? cursors = null, HashSet<Guid>? deleted = null)
        where TRecord : class, IV4Record
        where TRepo : class, ILegacyKeyedRepository<TRecord> =>
        repo.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long cursor, int limit, CancellationToken _) => Page(rows, cursor, limit, cursors, deleted));

    /// <summary><see cref="ServeHistory{TRecord,TRepo}"/> for the canonical sgv history.</summary>
    private void ServeGlucoseHistory(
        IReadOnlyList<SensorGlucose> rows, List<long>? cursors = null, HashSet<Guid>? deleted = null) =>
        _sgRepo.Setup(r => r.GetCanonicalModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long cursor, int limit, CancellationToken _) => Page(rows, cursor, limit, cursors, deleted));

    private static IReadOnlyList<HistoryRecord<TRecord>> Page<TRecord>(
        IReadOnlyList<TRecord> rows, long cursor, int limit, List<long>? cursors, HashSet<Guid>? deleted)
        where TRecord : class, IV4Record
    {
        HistoryRecord<TRecord> Row(TRecord r) => new(r, deleted?.Contains(r.Id) == true);

        cursors?.Add(cursor);
        var after = rows.Where(r => Mills(r.ModifiedAt) > cursor)
            .OrderBy(r => r.ModifiedAt).ThenBy(r => r.Id).ToList();
        if (after.Count <= limit)
            return after.Select(Row).ToList();

        var lastMills = Mills(after[limit - 1].ModifiedAt);
        return after.Where((r, i) => i < limit || Mills(r.ModifiedAt) == lastMills).Select(Row).ToList();
    }

    private async Task<IReadOnlyList<Entry>> SearchBySrvModified() =>
        await CreateSut().QueryAsync(new EntryQuery
        {
            Find = $"find[srvModified][$gt]={CursorMills}",
            Count = 10,
            ReverseResults = true,
            SortField = ReadSortField.SrvModified,
        });

    private EntryReadService CreateSut() =>
        new(_sgRepo.Object, _mgRepo.Object, _calRepo.Object, new DemoReadScope(_demoMode.Object, new SettableTenantAccessor()), NullLogger<EntryReadService>.Instance);

    private static HistoryRecord<T> Live<T>(T record) => new(record, Deleted: false);

    private static long Mills(DateTime value) => new DateTimeOffset(value, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static SensorGlucose Sg(DateTime at, DateTime written, string source, string? legacyId = null) => new()
    {
        Id = Guid.CreateVersion7(),
        LegacyId = legacyId,
        Timestamp = at,
        Mgdl = 120,
        Device = "sensor",
        DataSource = source,
        CreatedAt = written,
        ModifiedAt = written,
    };

    private static Calibration Cal(DateTime at, DateTime written) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = at,
        Device = "sensor",
        CreatedAt = written,
        ModifiedAt = written,
    };

    private static MeterGlucose Mg(DateTime at, DateTime written, string? legacyId = null) => new()
    {
        Id = Guid.CreateVersion7(),
        LegacyId = legacyId,
        Timestamp = at,
        Mgdl = 140,
        Device = "meter",
        CreatedAt = written,
        ModifiedAt = written,
    };
}
