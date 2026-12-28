using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Entries;

public class EntryReadServiceCountTests
{
    private readonly Mock<ISensorGlucoseRepository> _sgRepo = new();
    private readonly Mock<IMeterGlucoseRepository> _mgRepo = new();
    private readonly Mock<ICalibrationRepository> _calRepo = new();
    private readonly Mock<IDemoModeService> _demoMode = new();
    private readonly EntryReadService _sut;

    public EntryReadServiceCountTests()
    {
        _demoMode.Setup(d => d.IsEnabled).Returns(false);
        _sut = new EntryReadService(
            _sgRepo.Object,
            _mgRepo.Object,
            _calRepo.Object,
            new DemoReadScope(_demoMode.Object, new SettableTenantAccessor()),
            Mock.Of<ILogger<EntryReadService>>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountAsync_WithNoFilters_SumsAllRepos()
    {
        _sgRepo.Setup(r => r.CountForEntriesAsync(null, null, null, GlucoseStreams.CanonicalExcludingEphemeral, It.IsAny<CancellationToken>())).ReturnsAsync(10);
        _mgRepo.Setup(r => r.CountAsync(null, null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(5);
        _calRepo.Setup(r => r.CountAsync(null, null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(3);

        var result = await _sut.CountAsync();

        Assert.Equal(18, result);
        _sgRepo.Verify(r => r.CountForEntriesAsync(null, null, null, GlucoseStreams.CanonicalExcludingEphemeral, It.IsAny<CancellationToken>()), Times.Once);
        _mgRepo.Verify(r => r.CountAsync(null, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
        _calRepo.Verify(r => r.CountAsync(null, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountAsync_WithSgvType_OnlyCountsSensorGlucose()
    {
        _sgRepo.Setup(r => r.CountForEntriesAsync(null, null, null, GlucoseStreams.CanonicalExcludingEphemeral, It.IsAny<CancellationToken>())).ReturnsAsync(42);

        var result = await _sut.CountAsync(type: "sgv");

        Assert.Equal(42, result);
        _sgRepo.Verify(r => r.CountForEntriesAsync(null, null, null, GlucoseStreams.CanonicalExcludingEphemeral, It.IsAny<CancellationToken>()), Times.Once);
        _mgRepo.Verify(r => r.CountAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        _calRepo.Verify(r => r.CountAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountAsync_WithTimeRangeInFind_PassesTimeBoundsToRepos()
    {
        // MongoDB-style find query with date.$gte and date.$lte in epoch millis
        var fromMs = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var toMs = new DateTimeOffset(2025, 1, 16, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var find = $"{{\"date\":{{\"$gte\":{fromMs},\"$lte\":{toMs}}}}}";

        var expectedFrom = DateTimeOffset.FromUnixTimeMilliseconds(fromMs).UtcDateTime;
        var expectedTo = DateTimeOffset.FromUnixTimeMilliseconds(toMs).UtcDateTime;

        _sgRepo.Setup(r => r.CountForEntriesAsync(expectedFrom, expectedTo, null, GlucoseStreams.CanonicalExcludingEphemeral, It.IsAny<CancellationToken>())).ReturnsAsync(7);
        _mgRepo.Setup(r => r.CountAsync(expectedFrom, expectedTo, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(2);
        _calRepo.Setup(r => r.CountAsync(expectedFrom, expectedTo, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var result = await _sut.CountAsync(find: find);

        Assert.Equal(10, result);
        _sgRepo.Verify(r => r.CountForEntriesAsync(expectedFrom, expectedTo, null, GlucoseStreams.CanonicalExcludingEphemeral, It.IsAny<CancellationToken>()), Times.Once);
        _mgRepo.Verify(r => r.CountAsync(expectedFrom, expectedTo, null, null, It.IsAny<CancellationToken>()), Times.Once);
        _calRepo.Verify(r => r.CountAsync(expectedFrom, expectedTo, null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static readonly DateTime Newest = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>Thirty readings of each kind, the meter's every other one of the demo, served as the repositories page them.</summary>
    private void StoreThirtyOfEach()
    {
        SensorGlucose[] readings =
            [.. Enumerable.Range(0, 30).Select(i => new SensorGlucose { Id = Guid.NewGuid(), Timestamp = Newest.AddMinutes(-5 * i), Mgdl = 100 + i })];
        MeterGlucose[] checks =
        [
            .. Enumerable.Range(0, 30).Select(i => new MeterGlucose
            {
                Id = Guid.NewGuid(), Timestamp = Newest.AddMinutes(-7 * i), Mgdl = 100 + i, Device = "meter",
                DataSource = i % 2 == 0 ? DataSources.DemoService : null,
            }),
        ];
        Calibration[] calibrations =
            [.. Enumerable.Range(0, 30).Select(i => new Calibration { Id = Guid.NewGuid(), Timestamp = Newest.AddMinutes(-9 * i), Device = "meter" })];

        _sgRepo.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, true, null, null,
                It.IsAny<CancellationToken>(), null, It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, DateTime? _, Guid? _,
                CancellationToken _, Guid? _, GlucoseStreams _) => Page(readings, from, to, limit));
        _mgRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, CancellationToken _) =>
                Page(checks, from, to, limit));
        _calRepo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), 0, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, CancellationToken _) =>
                Page(calibrations, from, to, limit));

        static IEnumerable<T> Page<T>(T[] stored, DateTime? from, DateTime? to, int limit) where T : IV4Record =>
            stored.Where(r => !(r.Timestamp < from) && !(r.Timestamp > to)).OrderByDescending(r => r.Timestamp).Take(limit).ToArray();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("find[sgv][$gte]=110", null, 20)]
    [InlineData("find[sgv][$gte]=110", "sgv", 20)]
    [InlineData("find[device]=meter", null, 45)]
    [InlineData("find[device]=meter", "mbg", 15)]
    [InlineData("find[device]=meter&find[type]=cal", null, 30)]
    [InlineData("find[device]=meter", "other", 0)]
    [InlineData("find[device]=meter&find[date][$gt]=1780313400000", "cal", 4)]
    public async Task CountAsync_AFieldFilter_CountsEveryPageOfTheTypesItNames(string find, string? type, long expected)
    {
        StoreThirtyOfEach();
        _sut.CountPageSize = 4;

        Assert.Equal(expected, await _sut.CountAsync(find, type));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountAsync_WithMbgType_OnlyCountsMeterGlucose()
    {
        _mgRepo.Setup(r => r.CountAsync(null, null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(15);

        var result = await _sut.CountAsync(type: "mbg");

        Assert.Equal(15, result);
        _mgRepo.Verify(r => r.CountAsync(null, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
        _sgRepo.Verify(r => r.CountForEntriesAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>(), It.IsAny<CancellationToken>()), Times.Never);
        _calRepo.Verify(r => r.CountAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CountAsync_WithCalType_OnlyCountsCalibrations()
    {
        _calRepo.Setup(r => r.CountAsync(null, null, null, null, It.IsAny<CancellationToken>())).ReturnsAsync(8);

        var result = await _sut.CountAsync(type: "cal");

        Assert.Equal(8, result);
        _calRepo.Verify(r => r.CountAsync(null, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
        _sgRepo.Verify(r => r.CountForEntriesAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>(), It.IsAny<CancellationToken>()), Times.Never);
        _mgRepo.Verify(r => r.CountAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
