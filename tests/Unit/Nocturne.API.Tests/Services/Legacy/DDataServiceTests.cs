using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Services.Legacy;

/// <summary>
/// Tests for DDataService with 1:1 legacy compatibility
/// </summary>
[Parity("ddata.test.js")]
public class DDataServiceTests
{
    private readonly Mock<IEntryService> _mockEntryService;
    private readonly Mock<ITreatmentService> _mockTreatmentService;
    private readonly Mock<IProfileProjectionService> _mockProfileProjectionService;
    private readonly Mock<IDeviceStatusService> _mockDeviceStatusService;
    private readonly Mock<IFoodRepository> _mockFoodRepository;
    private readonly Mock<IActivityService> _mockActivityService;
    private readonly Mock<IStoreSizeReader> _mockStoreSize;
    private readonly Mock<ILogger<DDataService>> _mockLogger;
    private readonly DDataService _ddataService;

    public DDataServiceTests()
    {
        _mockEntryService = new Mock<IEntryService>();
        _mockTreatmentService = new Mock<ITreatmentService>();
        _mockProfileProjectionService = new Mock<IProfileProjectionService>();
        _mockFoodRepository = new Mock<IFoodRepository>();
        _mockActivityService = new Mock<IActivityService>();
        _mockStoreSize = new Mock<IStoreSizeReader>();
        _mockStoreSize.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new DbStats());
        _mockLogger = new Mock<ILogger<DDataService>>();

        _mockDeviceStatusService = new Mock<IDeviceStatusService>();
        _mockDeviceStatusService
            .Setup(x => x.GetDeviceStatusesAsync(
                It.IsAny<FindQuery>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(),
                It.IsAny<bool>(), It.IsAny<ReadSortField>()))
            .ReturnsAsync([]);

        _ddataService = new DDataService(
            _mockEntryService.Object,
            _mockTreatmentService.Object,
            _mockProfileProjectionService.Object,
            _mockDeviceStatusService.Object,
            _mockFoodRepository.Object,
            _mockActivityService.Object,
            _mockStoreSize.Object,
            TimeProvider.System, _mockLogger.Object
        );
    }

    [Fact]
    public async Task GetDDataAsync_ReportsTheStoreSizeReadersFigure()
    {
        var stats = new DbStats { DataSize = 7_000, IndexSize = 3_000, Collections = 4, Indexes = 9 };
        _mockStoreSize.Setup(x => x.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(stats);

        var result = await _ddataService.GetDDataAsync(
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None);

        Assert.Same(stats, result.DbStats);
    }

    [Fact]
    public async Task GetCurrentDDataAsync_ShouldReturnDDataStructure()
    { // Arrange
        _mockEntryService
            .Setup(x =>
                x.QueryEntriesAsync(
                    It.IsAny<EntryQuery>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(Array.Empty<Entry>());
        _mockTreatmentService
            .Setup(x =>
                x.GetTreatmentsAsync(
                    It.IsAny<int>(),
                    It.IsAny<int>(),
                    It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(Array.Empty<Treatment>());
        _mockProfileProjectionService
            .Setup(x =>
                x.GetProfilesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())
            )
            .ReturnsAsync(Array.Empty<Profile>());
        _mockFoodRepository
            .Setup(x => x.GetFoodAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<Food>());
        _mockActivityService
            .Setup(x =>
                x.GetActivitiesAsync(
                    It.IsAny<IReadOnlySet<string>>(),
                    It.IsAny<string?>(),
                    It.IsAny<int?>(),
                    It.IsAny<int?>(),
                    It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()
                )
            )
            .ReturnsAsync(Array.Empty<Activity>());

        // Act
        var result = await _ddataService.GetCurrentDDataAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.NotNull(result.Sgvs);
        Assert.NotNull(result.Treatments);
        Assert.NotNull(result.Mbgs);
        Assert.NotNull(result.Cals);
        Assert.NotNull(result.Profiles);
        Assert.NotNull(result.DeviceStatus);
        Assert.NotNull(result.Food);
        Assert.NotNull(result.Activity);
        Assert.NotNull(result.DbStats);
        Assert.True(result.LastUpdated > 0);
    }

    [Fact]
    public async Task GetDDataAsync_DeviceStatusIsReadFromTheDayEndingAtTheTimestamp()
    {
        var at = new DateTimeOffset(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

        await _ddataService.GetDDataAsync(at.ToUnixTimeMilliseconds(), CancellationToken.None);

        _mockDeviceStatusService.Verify(x => x.GetDeviceStatusesAsync(
            It.Is<FindQuery>(q => q.FromMills == at.AddDays(-1).ToUnixTimeMilliseconds() && q.ToMills == at.ToUnixTimeMilliseconds()),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), true, It.IsAny<ReadSortField>()));
    }

    [Fact]
    public async Task GetDDataFrameAsync_ServesSgvsOldestFirstWhereGetDDataAsyncKeepsTheStoreOrder()
    {
        _mockEntryService
            .Setup(x => x.QueryEntriesAsync(It.Is<EntryQuery>(q => q.Type == "sgv"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Entry>
            {
                new() { Type = "sgv", Mills = 3000 },
                new() { Type = "sgv", Mills = 1000 },
                new() { Type = "sgv", Mills = 2000 },
            });

        var frame = await _ddataService.GetDDataFrameAsync(5000, CancellationToken.None);
        var ddata = await _ddataService.GetDDataAsync(5000, CancellationToken.None);

        Assert.Equal([1000L, 2000L, 3000L], frame.Sgvs.Select(e => e.Mills));
        Assert.Equal([3000L, 1000L, 2000L], ddata.Sgvs.Select(e => e.Mills));
    }

    [Fact]
    public async Task GetDDataFrameAsync_ServesTreatmentsDeviceStatusesAndActivityOldestFirst()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Treatment Temp(long mills) => new() { Id = $"temp-{mills}", EventType = "Temp Basal", Mills = mills, Duration = 5, Absolute = 1 };
        _mockTreatmentService
            .Setup(x => x.GetTreatmentsAsync(It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Temp(now - 60_000), Temp(now - 900_000), Temp(now - 600_000)]);
        _mockDeviceStatusService
            .Setup(x => x.GetDeviceStatusesAsync(
                It.IsAny<FindQuery>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(),
                It.IsAny<bool>(), It.IsAny<ReadSortField>()))
            .ReturnsAsync([new DeviceStatus { Mills = now - 60_000 }, new DeviceStatus { Mills = now - 600_000 }]);
        _mockActivityService
            .Setup(x => x.GetActivitiesAsync(
                It.IsAny<IReadOnlySet<string>>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int?>(),
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Activity { Mills = now - 60_000 }, new Activity { Mills = now - 600_000 }]);

        var frame = await _ddataService.GetDDataFrameAsync(now, CancellationToken.None);

        Assert.Equal([now - 900_000, now - 600_000, now - 60_000], frame.Treatments.Select(t => t.Mills));
        Assert.Equal([now - 900_000, now - 600_000, now - 60_000], frame.TempBasalTreatments.Select(t => t.Mills));
        Assert.Equal([now - 600_000, now - 60_000], frame.DeviceStatus.Select(status => status.Mills));
        Assert.Equal([now - 600_000, now - 60_000], frame.Activity.Select(a => a.Mills));
    }

    private void Treatments(params Treatment[] treatments) =>
        _mockTreatmentService
            .Setup(x => x.GetTreatmentsAsync(It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(treatments);

    [Fact]
    public async Task GetDDataFrameAsync_ServesAnOverlappedTempBasalWholeInTreatmentsAndCutInTempBasalTreatments()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-5).ToUnixTimeMilliseconds();
        var first = new Treatment { Id = "first", EventType = "Temp Basal", Mills = at - 100 * Minute, Duration = 60, Absolute = 1 };
        Treatments(new Treatment { Id = "second", EventType = "Temp Basal", Mills = at - 90 * Minute, Duration = 30, Absolute = 2 }, first);

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        var sent = frame.Treatments.Single(t => t.Id == "first");
        var delivered = frame.TempBasalTreatments.Single(t => t.Id == "first");
        Assert.Equal(60, sent.Duration);
        Assert.Equal(10, delivered.Duration);
        Assert.Equal([at - 40 * Minute, at - 90 * Minute], [sent.EndMills, delivered.EndMills]);
        Assert.Equal(60, first.Duration);
        Assert.Null(first.EndMills);
    }

    [Fact]
    public async Task GetDDataFrameAsync_GivesEachTreatmentItsEndmills()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-5).ToUnixTimeMilliseconds();
        Treatments(
            new Treatment { Id = "minutes", EventType = "Exercise", Mills = at - 9 * Minute, Duration = 5 },
            new Treatment { Id = "exact", EventType = "Exercise", Mills = at - 8 * Minute, Duration = 1, DurationInMilliseconds = 90_000 },
            new Treatment { Id = "sent-zero", EventType = "Exercise", Mills = at - 7 * Minute, Duration = 0 },
            new Treatment { Id = "exact-zero", EventType = "Exercise", Mills = at - 6 * Minute, Duration = 1, DurationInMilliseconds = 0 },
            new Treatment { Id = "none", EventType = "Note", Mills = at - 5 * Minute });

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Equal(
            [at - 4 * Minute, at - 8 * Minute + 90_000, at - 7 * Minute, null, at - 5 * Minute],
            frame.Treatments.Select(t => t.EndMills));
    }

    [Fact]
    public async Task GetDDataFrameAsync_GivesATreatmentWithoutAGlucoseTheGlucoseAtItsTime()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-5).ToUnixTimeMilliseconds();
        (long Ago, double Mgdl)[] readings = [(30, 100), (28, 30), (20, 111), (10, 150)];
        _mockEntryService
            .Setup(x => x.QueryEntriesAsync(It.Is<EntryQuery>(q => q.Type == "sgv"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(readings.Select(r => new Entry { Type = "sgv", Mills = at - r.Ago * Minute, Mgdl = r.Mgdl }).Reverse().ToList());
        Treatment Bolus(long ago, double? glucose = null) => new()
        {
            Id = $"bolus-{ago}",
            EventType = "Correction Bolus",
            Mills = at - ago * Minute,
            Insulin = 1,
            Glucose = glucose,
        };
        Treatments(Bolus(5), Bolus(10), Bolus(15), Bolus(17, glucose: 90), Bolus(25), Bolus(40));

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Equal([100, 106, null, 131, 150, 150], frame.Treatments.Select(t => t.Mgdl));
    }

    [Fact]
    public async Task GetDDataFrameAsync_ReadsTheWholeWindowOfAOneMinuteSensor()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-5).ToUnixTimeMilliseconds();
        SeedStores("sgv", [.. Enumerable.Range(0, 2 * 24 * 60).Select(i => at - i * Minute)]);

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Equal(2 * 24 * 60, frame.Sgvs.Count);
    }

    [Fact]
    public async Task GetDDataFrameAsync_WithNoReadings_PlacesATreatmentAt180()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-5).ToUnixTimeMilliseconds();
        Treatments(new Treatment { Id = "bolus", EventType = "Correction Bolus", Mills = at - Minute, Insulin = 1 });

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Equal(180, Assert.Single(frame.Treatments).Mgdl);
    }

    [Fact]
    public async Task GetDDataAsync_AFlattenedBattery_IsTheUploaders()
    {
        var status = new DeviceStatus { Mills = 1000, UploaderBattery = 65 };
        _mockDeviceStatusService
            .Setup(x => x.GetDeviceStatusesAsync(
                It.IsAny<FindQuery>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(),
                It.IsAny<bool>(), It.IsAny<ReadSortField>()))
            .ReturnsAsync([status]);

        var ddata = await _ddataService.GetDDataAsync(2000, CancellationToken.None);

        var loaded = Assert.Single(ddata.DeviceStatus);
        Assert.Equal((65, null), (loaded.Uploader?.Battery, loaded.UploaderBattery));
    }

    [Fact]
    public async Task GetDDataFrameAsync_AnOlderTimestampPagesFromIt()
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeMilliseconds();

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.True(frame.Page!.Frame);
        Assert.Equal(at, frame.Page.After);
        Assert.Equal(at, frame.LastUpdated);
        Assert.Empty(frame.Entries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    [InlineData(4)]
    public async Task GetDDataFrameAsync_ATimestampWithinFiveMinutesOfNowCarriesNoPage(int minutesFromNow)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(minutesFromNow).ToUnixTimeMilliseconds();

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Null(frame.Page);
        Assert.DoesNotContain("\"page\"", JsonSerializer.Serialize(frame, NightscoutJsonOptions.Create()));
    }

    private const long Day = 24L * 60 * 60 * 1000;
    private const long Minute = 60_000;

    private void SeedStores(string type, IReadOnlyList<long> mills)
    {
        _mockEntryService
            .Setup(x => x.QueryEntriesAsync(It.Is<EntryQuery>(q => q.Type == type), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EntryQuery q, CancellationToken _) => mills
                .Where(m => m >= (q.FromMills ?? long.MinValue) && m <= (q.ToMills ?? long.MaxValue))
                .OrderByDescending(m => m)
                .Take(q.Count)
                .Select(m => new Entry { Type = type, Mills = m })
                .ToList());
    }

    private DDataService DDataAt(DateTimeOffset now) =>
        new(
            _mockEntryService.Object,
            _mockTreatmentService.Object,
            _mockProfileProjectionService.Object,
            _mockDeviceStatusService.Object,
            _mockFoodRepository.Object,
            _mockActivityService.Object,
            _mockStoreSize.Object,
            new FakeTimeProvider(now),
            _mockLogger.Object);

    private static readonly DateTimeOffset ClockNow = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    private static List<Entry> EntriesOf(DData ddata, string type) =>
        type switch
        {
            "sgv" => ddata.Sgvs,
            "mbg" => ddata.Mbgs,
            _ => ddata.Cals,
        };

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task GetDDataAsync_LeavesOutAnEntryDatedHoursAheadBesideACurrentOne(string type)
    {
        var now = ClockNow.ToUnixTimeMilliseconds();
        SeedStores(type, [now + 3 * 60 * Minute, now - 5 * Minute]);

        var ddata = await DDataAt(ClockNow).GetDDataAsync(now, CancellationToken.None);

        Assert.Equal([now - 5 * Minute], EntriesOf(ddata, type).Select(e => e.Mills));
    }

    [Theory]
    [InlineData("sgv", 4, true)]
    [InlineData("sgv", 5, true)]
    [InlineData("sgv", 6, false)]
    [InlineData("mbg", 4, true)]
    [InlineData("mbg", 6, false)]
    [InlineData("cal", 4, true)]
    [InlineData("cal", 6, false)]
    public async Task GetDDataAsync_KeepsAnEntryUpToTheClockSkewBound(string type, int minutesAhead, bool kept)
    {
        var now = ClockNow.ToUnixTimeMilliseconds();
        SeedStores(type, [now + minutesAhead * Minute]);

        var ddata = await DDataAt(ClockNow).GetDDataAsync(now, CancellationToken.None);

        Assert.Equal(kept, EntriesOf(ddata, type).Count == 1);
    }

    [Theory]
    [InlineData(3 * 60, -5)]
    [InlineData(4, 4)]
    public async Task GetDDataAsync_TheCalibrationIsTheNewestUpToTheClockSkewBound(int newerMinutesAhead, int expectedMinutesAhead)
    {
        var now = ClockNow.ToUnixTimeMilliseconds();
        SeedStores("cal", [now + newerMinutesAhead * Minute, now - 5 * Minute]);

        var ddata = await DDataAt(ClockNow).GetDDataAsync(now, CancellationToken.None);

        Assert.Equal(now + expectedMinutesAhead * Minute, ddata.Cal!.Mills);
    }

    [Fact]
    public async Task GetDDataAsync_BoundsTheSgvsAtTheClockNotTheRequestedTimestamp()
    {
        var now = ClockNow.ToUnixTimeMilliseconds();
        SeedStores("sgv", [now + 3 * 60 * Minute]);

        var ddata = await DDataAt(ClockNow).GetDDataAsync(now + 4 * 60 * Minute, CancellationToken.None);

        Assert.Empty(ddata.Sgvs);
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task GetDDataFrameAsync_ReturnsAnEntryDatedHoursAheadWhenTheFrameCoversIt(string type)
    {
        var now = ClockNow.ToUnixTimeMilliseconds();
        var ahead = now + 3 * 60 * Minute;
        SeedStores(type, [ahead, now - 5 * Minute]);

        var frame = await DDataAt(ClockNow).GetDDataFrameAsync(now + 4 * 60 * Minute, CancellationToken.None);

        Assert.Equal([now - 5 * Minute, ahead], EntriesOf(frame, type).Select(e => e.Mills).Order());
    }

    private void SeedTreatments(params Treatment[] stored)
    {
        _mockTreatmentService
            .Setup(x => x.GetTreatmentsAsync(It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? find, int? count, int? _, CancellationToken _) =>
            {
                var bounds = FindQuery.Parse(find);
                return stored
                    .Where(t => t.Mills >= (bounds.FromMills ?? long.MinValue) && t.Mills <= (bounds.ToMills ?? long.MaxValue))
                    .OrderByDescending(t => t.Mills)
                    .Take(count ?? 10)
                    .ToList();
            });
        _mockTreatmentService
            .Setup(x => x.GetTreatmentsAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((int count, int _, CancellationToken _) => stored
                .OrderByDescending(t => t.Mills)
                .Take(count)
                .ToList());
        _mockTreatmentService
            .Setup(x => x.GetLatestTreatmentOfTypeAsync(It.IsAny<string>(), It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string eventType, long from, long to, CancellationToken _) => stored
                .Where(t => t.EventType == eventType && t.Mills >= from && t.Mills <= to)
                .Where(t => eventType != "Profile Switch" || t.Duration == 0)
                .OrderByDescending(t => t.Mills)
                .FirstOrDefault());
    }

    private static Treatment Bolus(long mills) =>
        new() { Id = $"bolus-{mills}", EventType = "Correction Bolus", Mills = mills };

    [Fact]
    public async Task GetDDataFrameAsync_APastTimeServesTheReadingsOfItsTwoDayWindow()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var at = now - 5 * Day;
        long[] readings =
        [
            at - 2 * Day - Minute,
            at - 9 * Day / 4,
            at - 2 * Day + Minute,
            at - Day / 2,
            at + Minute,
            now - Day,
        ];
        SeedStores("sgv", readings);
        SeedStores("mbg", readings);
        SeedStores("cal", readings);

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        long[] served = [at - 2 * Day + Minute, at - Day / 2];
        Assert.Equal(served, frame.Sgvs.Select(e => e.Mills));
        Assert.Equal(served, frame.Mbgs.Select(e => e.Mills).OrderBy(m => m));
        Assert.Equal(served, frame.Cals.Select(e => e.Mills).OrderBy(m => m));
    }

    [Fact]
    public async Task GetDDataFrameAsync_APastTimeServesTheTreatmentsOfItsTwoAndAHalfDayWindow()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var at = now - 5 * Day;
        long[] inside = [at - 5 * Day / 2 + Minute, at - 9 * Day / 4, at - Minute];
        SeedTreatments(
            Bolus(at - 5 * Day / 2 - Minute),
            Bolus(inside[0]),
            Bolus(inside[1]),
            Bolus(inside[2]),
            Bolus(at + Minute),
            Bolus(now - Day));

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Equal(inside, frame.Treatments.Select(t => t.Mills));
    }

    [Fact]
    public async Task GetDDataFrameAsync_ALiveTimeServesTheNewestReadingsAndTreatments()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        SeedStores("sgv", [now - 2 * Day - Minute, now - 2 * Day + Minute, now - 60_000]);
        SeedTreatments(Bolus(now - 5 * Day / 2 - Minute), Bolus(now - 5 * Day / 2 + Minute));

        var frame = await _ddataService.GetDDataFrameAsync(now, CancellationToken.None);

        Assert.Equal([now - 2 * Day + Minute, now - 60_000], frame.Sgvs.Select(e => e.Mills));
        Assert.Equal([now - 5 * Day / 2 + Minute], frame.Treatments.Select(t => t.Mills));
    }

    [Fact]
    public async Task GetDDataFrameAsync_CarriesTheLatestProfileSwitchAndEventsOlderThanTheTreatmentWindow()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var at = now - 5 * Day;
        var profileSwitch = new Treatment
        {
            Id = "switch",
            EventType = "Profile Switch",
            Mills = at - 90 * Day,
            Duration = 0,
            Profile = "Weekday",
        };
        var olderSwitch = new Treatment
        {
            Id = "older-switch",
            EventType = "Profile Switch",
            Mills = at - 100 * Day,
            Duration = 0,
            Profile = "Old",
        };
        var siteChange = new Treatment { Id = "site", EventType = "Site Change", Mills = at - 20 * Day };
        var olderSiteChange = new Treatment { Id = "older-site", EventType = "Site Change", Mills = at - 25 * Day };
        var afterAt = new Treatment { Id = "after", EventType = "Site Change", Mills = at + Minute };
        SeedTreatments(profileSwitch, olderSwitch, siteChange, olderSiteChange, afterAt, Bolus(at - Day));

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Equal(["switch", "site", "bolus-" + (at - Day)], frame.Treatments.Select(t => t.Id));
        Assert.Equal([siteChange.Id], frame.SiteChangeTreatments.Select(t => t.Id));
        Assert.Equal("Weekday", frame.LastProfileFromSwitch);
    }

    [Theory]
    [InlineData("Sensor Start", -1, true)]
    [InlineData("Sensor Start", 1, false)]
    [InlineData("Sensor Change", -1, true)]
    [InlineData("Sensor Change", 1, false)]
    [InlineData("Sensor Stop", -1, true)]
    [InlineData("Sensor Stop", 1, false)]
    [InlineData("Site Change", -1, true)]
    [InlineData("Site Change", 1, false)]
    [InlineData("Insulin Change", -1, true)]
    [InlineData("Insulin Change", 1, false)]
    [InlineData("Pump Battery Change", -1, true)]
    [InlineData("Pump Battery Change", 1, false)]
    public async Task GetDDataFrameAsync_ALatestEventIsServedFromTheLastSixtyTwoDays(
        string eventType, int minutesPastTheBound, bool served)
    {
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 5 * Day;
        SeedTreatments(new Treatment { Id = "event", EventType = eventType, Mills = at - 62 * Day - minutesPastTheBound * Minute });

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Equal(served, frame.Treatments.Any(t => t.Id == "event"));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public async Task GetDDataFrameAsync_AProfileSwitchIsServedFromTheLastThreeHundredAndSeventyTwoDays(
        int minutesPastTheBound, bool served)
    {
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 5 * Day;
        SeedTreatments(new Treatment
        {
            Id = "switch",
            EventType = "Profile Switch",
            Mills = at - 372 * Day - minutesPastTheBound * Minute,
            Duration = 0,
            Profile = "Weekday",
        });

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Equal(served, frame.Treatments.Any(t => t.Id == "switch"));
        Assert.Equal(served ? "Weekday" : null, frame.LastProfileFromSwitch);
    }

    [Fact]
    public async Task GetDDataFrameAsync_ATimedProfileSwitchIsNotTheLatestSwitch()
    {
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 5 * Day;
        var timed = new Treatment { Id = "timed", EventType = "Profile Switch", Mills = at - 10 * Day, Duration = 30 };
        SeedTreatments(timed);

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Empty(frame.Treatments);
    }

    [Fact]
    public async Task GetDDataFrameAsync_AFailingLatestReadLeavesTheWindowedTreatments()
    {
        var at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 5 * Day;
        SeedTreatments(Bolus(at - Day), new Treatment { Id = "site", EventType = "Site Change", Mills = at - 20 * Day });
        _mockTreatmentService
            .Setup(x => x.GetLatestTreatmentOfTypeAsync("Sensor Start", It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException());

        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        Assert.Equal(["site", "bolus-" + (at - Day)], frame.Treatments.Select(t => t.Id));
    }

    [Fact]
    public async Task GetDDataAsync_ReadsTheNewestRowsWhateverTheTimestamp()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long[] readings = [now - 6 * Day, now - Day];
        SeedStores("sgv", readings);
        SeedTreatments(readings.Select(Bolus).ToArray());

        var ddata = await _ddataService.GetDDataAsync(now - 5 * Day, CancellationToken.None);

        Assert.Equal(readings.OrderByDescending(m => m), ddata.Sgvs.Select(e => e.Mills));
        Assert.Equal(readings.OrderByDescending(m => m), ddata.Treatments.Select(t => t.Mills));
    }

    [Fact]
    public async Task GetDDataFrameAsync_SerialisesTheFrameFieldsNightscoutSends()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
        var frame = await _ddataService.GetDDataFrameAsync(at, CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(frame, NightscoutJsonOptions.Create());

        Assert.Equal(JsonValueKind.Array, json.GetProperty("entries").ValueKind);
        Assert.Equal(0, json.GetProperty("entries").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("lastProfileFromSwitch").ValueKind);
        Assert.Equal(0, json.GetProperty("dbstats").GetProperty("dataSize").GetInt64());
        Assert.Equal(0, json.GetProperty("dbstats").GetProperty("indexSize").GetInt64());
        Assert.True(json.GetProperty("page").GetProperty("frame").GetBoolean());
        Assert.Equal(at, json.GetProperty("page").GetProperty("after").GetInt64());
    }

    [Fact]
    public void ProcessDurations_ShouldRemoveDuplicatesByMills()
    {
        // Arrange
        var treatments = new List<Treatment>
        {
            new() { Mills = 1000, Duration = 30 },
            new() { Mills = 1000, Duration = 45 }, // Duplicate mills
            new() { Mills = 2000, Duration = 60 },
        };

        // Act
        var result = _ddataService.ProcessDurations(treatments, true);

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Equal(1000, result[0].Mills);
        Assert.Equal(2000, result[1].Mills);
    }

    [Fact]
    public void ProcessDurations_ShouldCutOverlappingDurations()
    {
        // Arrange
        var treatments = new List<Treatment>
        {
            new() { Mills = 1000, Duration = 60 }, // 1000-61000 (60 minutes)
            new() { Mills = 30000, Duration = 0 }, // End event at 30000
        };

        // Act
        var result = _ddataService.ProcessDurations(treatments, false);

        // Assert
        var baseTreatment = result.FirstOrDefault(t => t.Mills == 1000);
        Assert.NotNull(baseTreatment);
        Assert.True(baseTreatment.Duration < 60); // Should be cut by end event
    }

    /// <summary>The temp basal uploaded is itself cut, and every reader of a length takes the milliseconds first.</summary>
    [Fact]
    public void ACancelledTempBasalOrTarget_EndsInTheExactLengthToo()
    {
        const long start = 1_780_000_000_000;
        Treatment Of(string type, int at, int minutes) => new()
        {
            EventType = type,
            Mills = start + at * 60_000L,
            Duration = minutes,
            DurationInMilliseconds = minutes * 60_000L,
        };
        var (temp, target) = (Of("Temp Basal", 0, 30), Of("Temporary Target", 1, 60));

        var ddata = _ddataService.ProcessTreatments([temp, Of("Temp Basal", 10, 0), target, Of("Temporary Target", 21, 0)], false);

        Assert.Equal(10 * 60_000, temp.LengthInMilliseconds);
        Assert.Equal(20 * 60_000, Assert.Single(ddata.TempTargetTreatments).LengthInMilliseconds);
    }

    [Fact]
    public void ATempBasalCancelledInItsLastPartOfAMinute_EndsThere()
    {
        var temp = new Treatment { EventType = "Temp Basal", Mills = 1_780_000_000_000, Duration = 4, DurationInMilliseconds = 271_500 };

        _ddataService.ProcessDurations([temp, new Treatment { Mills = temp.Mills + 250_000, Duration = 0 }], false);

        Assert.Equal(250_000, temp.LengthInMilliseconds);
    }

    [Fact]
    public void ProcessDurations_CutsTemporaryTargetsAsTheStoredSpansAreRead()
    {
        const long start = 1_780_000_000_000;
        const long minute = 60_000;
        (long Mills, double Duration)[] uploaded =
            [(start, 60), (start + 20 * minute, 0), (start + 40 * minute, 60), (start + 70 * minute, 45)];

        var served = _ddataService
            .ProcessDurations([.. uploaded.Select(t => new Treatment { Mills = t.Mills, Duration = t.Duration })], false)
            .Select(t => (t.Mills, End: t.Mills + t.Duration * minute))
            .ToList();
        var read = TemporaryTargetRuns.Of(uploaded.Select(t => new StateSpan
        {
            Category = StateSpanCategory.TemporaryTarget,
            State = t.Duration > 0 ? "Active" : "Cancelled",
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(t.Mills).UtcDateTime,
            EndTimestamp = t.Duration > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(t.Mills).UtcDateTime.AddMinutes(t.Duration)
                : null,
        })).Select(r => (Mills: r.Span.StartMills, End: (double?)r.EndMills)).ToList();

        Assert.Equal(read, served);
        Assert.Equal(new[] { 20d, 70d, 115d }, served.Select(t => (t.End!.Value - start) / minute));
    }

    [Fact]
    public void ProcessTreatments_ServesAnUploadedDurationAsTheTreatmentsReadServesIt()
    {
        var uploaded = new Treatment
        {
            Id = "5f0c00000000000000000010",
            EventType = "Temp Basal",
            Mills = 2000,
            Duration = 4.962561716636022,
            DurationIsUploaded = true,
            Absolute = 0.4,
        };

        var result = _ddataService.ProcessTreatments([uploaded], preserveOriginalTreatments: true);

        var copy = Assert.Single(result.TempBasalTreatments);
        Assert.NotSame(uploaded, copy);
        Assert.Equal(uploaded.DurationOnWire, copy.DurationOnWire);
        Assert.Equal(4.962561716636022, copy.DurationOnWire);
    }

    [Fact]
    public void ProcessDurations_ServesADurationItCutWhole()
    {
        var treatments = new List<Treatment>
        {
            new() { Mills = 1000, Duration = 60.5, DurationIsUploaded = true },
            new() { Mills = 1000 + 90_000, Duration = 0 },
        };

        var cut = _ddataService.ProcessDurations(treatments, false).Single(t => t.Mills == 1000);

        Assert.Equal(1.5, cut.Duration);
        Assert.False(cut.DurationIsUploaded);
        Assert.Equal(2, cut.DurationOnWire);
    }

    [Fact]
    public void ConvertTempTargetUnits_MultipliesByNightscoutsFactorWithoutRounding()
    {
        var treatments = new List<Treatment>
        {
            new() { TargetTop = 5.5, TargetBottom = 5.5, Units = "mmol" },
        };

        var result = _ddataService.ConvertTempTargetUnits(treatments);

        Assert.Equal(99.085745, result[0].TargetTop!.Value, 9);
        Assert.Equal(99.085745, result[0].TargetBottom!.Value, 9);
    }

    [Fact]
    public void ConvertTempTargetUnits_ShouldConvertMmolToMgdl()
    {
        // Arrange
        var treatments = new List<Treatment>
        {
            new()
            {
                TargetTop = 10.0,
                TargetBottom = 5.0,
                Units = "mmol",
            },
            new() { TargetTop = 15.0, TargetBottom = 8.0 }, // Below 20, should be converted
        };

        // Act
        var result = _ddataService.ConvertTempTargetUnits(treatments);

        // Assert
        Assert.All(
            result,
            t =>
            {
                Assert.True(t.TargetTop > 20); // Should be converted to mg/dl
                Assert.True(t.TargetBottom > 20);
                Assert.Equal("mg/dl", t.Units);
            }
        );
    }

    [Fact]
    public void GetRecentDeviceStatus_ShouldReturnRecentStatuses()
    {
        // Arrange
        var deviceStatuses = new List<DeviceStatus>
        {
            new()
            {
                Id = "1",
                Device = "test",
                Mills = 1000,
                Pump = new PumpStatus(),
            },
            new()
            {
                Id = "2",
                Device = "test",
                Mills = 2000,
                Pump = new PumpStatus(),
            },
            new()
            {
                Id = "3",
                Device = "test",
                Mills = 3000,
                Uploader = new UploaderStatus(),
            },
        };

        // Act
        var result = _ddataService.GetRecentDeviceStatus(deviceStatuses, 2500);

        // Assert
        Assert.NotEmpty(result);
        Assert.All(result, ds => Assert.True(ds.Mills <= 2500));
    }

    [Fact]
    public void ProcessTreatments_ShouldPopulateLastProfileFromSwitch()
    {
        // Arrange - lastProfileFromSwitch must be computed from profile treatments
        // cgm-remote-monitor finds the latest zero-duration Profile Switch before current time
        var treatments = new List<Treatment>
        {
            new()
            {
                EventType = "Profile Switch",
                Mills = 1000,
                Duration = 0,
                Profile = "OldProfile",
            },
            new()
            {
                EventType = "Profile Switch",
                Mills = 3000,
                Duration = 0,
                Profile = "CurrentProfile",
            },
            new()
            {
                EventType = "Profile Switch",
                Mills = 2000,
                Duration = 60,
                Profile = "TimedProfile",
            },
            new()
            {
                EventType = "Meal Bolus",
                Mills = 2500,
                Duration = 0,
            },
        };

        // Act
        var result = _ddataService.ProcessTreatments(treatments, false);

        // Assert - should pick the latest zero-duration Profile Switch
        Assert.Equal("CurrentProfile", result.LastProfileFromSwitch);
    }

    [Fact]
    public void ProcessTreatments_ShouldReturnNullLastProfileFromSwitch_WhenNoProfileSwitches()
    {
        // Arrange
        var treatments = new List<Treatment>
        {
            new()
            {
                EventType = "Meal Bolus",
                Mills = 1000,
            },
        };

        // Act
        var result = _ddataService.ProcessTreatments(treatments, false);

        // Assert
        Assert.Null(result.LastProfileFromSwitch);
    }

    /// <summary>
    /// The copies <c>preserveOriginalTreatments</c> works on are JSON clones, and the serialized
    /// form carries a uuid id only as its 24-hex wire prefix. The copies must keep the full stored
    /// id, or nothing downstream can match them back to their records.
    /// </summary>
    [Fact]
    public void ProcessTreatments_PreservingOriginals_CopiesKeepTheStoredIdAndLeaveOriginalsUntouched()
    {
        var profileId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e5f";
        var tempBasalId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e60";
        var tempTargetId = "0198c2a4-1f3b-7c2d-9e55-6a1b2c3d4e61";
        var tempTarget = new Treatment
        {
            Id = tempTargetId,
            EventType = "Temporary Target",
            Mills = 3000,
            Duration = 30,
            Units = "mmol",
            TargetTop = 8,
            TargetBottom = 6,
        };
        var treatments = new List<Treatment>
        {
            new() { Id = profileId, EventType = "Profile Switch", Mills = 1000, Duration = 0, Profile = "Day" },
            new() { Id = tempBasalId, EventType = "Temp Basal", Mills = 2000, Duration = 30, Absolute = 0.4 },
            tempTarget,
        };

        var result = _ddataService.ProcessTreatments(treatments, true);

        Assert.Equal(profileId, Assert.Single(result.ProfileTreatments).Id);
        Assert.Equal(tempBasalId, Assert.Single(result.TempBasalTreatments).Id);
        var convertedTarget = Assert.Single(result.TempTargetTreatments);
        Assert.Equal(tempTargetId, convertedTarget.Id);
        Assert.Equal("mg/dl", convertedTarget.Units);

        Assert.All(
            result.ProfileTreatments.Concat(result.TempBasalTreatments).Concat(result.TempTargetTreatments),
            copy => Assert.DoesNotContain(treatments, original => ReferenceEquals(original, copy)));
        Assert.Equal("mmol", tempTarget.Units);
        Assert.Equal(8, tempTarget.TargetTop);
    }

    [Fact]
    public void IdMergePreferNew_ShouldPreferNewDataWhenCollisionFound()
    {
        // Arrange
        var oldData = new List<TestDataWithId>
        {
            new() { Id = "1", Value = "old1" },
            new() { Id = "2", Value = "old2" },
        };

        var newData = new List<TestDataWithId>
        {
            new() { Id = "1", Value = "new1" }, // Collision
            new() { Id = "3", Value = "new3" },
        };

        // Act
        var result = _ddataService.IdMergePreferNew(oldData, newData);

        // Assert
        Assert.Equal(3, result.Count);
        Assert.Equal("new1", result.First(x => x.Id == "1").Value); // Should prefer new
        Assert.Equal("old2", result.First(x => x.Id == "2").Value); // Should keep old
        Assert.Equal("new3", result.First(x => x.Id == "3").Value); // Should include new
    }

    private class TestDataWithId
    {
        public string Id { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }
}
