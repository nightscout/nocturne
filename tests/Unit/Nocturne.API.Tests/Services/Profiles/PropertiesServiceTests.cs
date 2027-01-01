using Nocturne.API.Tests.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.BolusWizard;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Profiles;

/// <summary>
/// Unit tests for PropertiesService
/// Tests the 1:1 compatibility with legacy JavaScript implementation
/// </summary>
public class PropertiesServiceTests
{
    private readonly Mock<IDeviceStatusExtrasRepository> _statusExtras = new();
    private readonly Mock<ITenantGlucoseUnits> _glucoseUnits = new();
    private readonly Mock<IDDataService> _mockDDataService;
    private readonly Mock<ILogger<PropertiesService>> _mockLogger;
    private readonly Mock<IDeviceAgeService> _mockDeviceAgeService;
    private readonly Mock<ITherapySettingsResolver> _therapySettings = new();
    private readonly Mock<ISensitivityResolver> _sensitivity = new();
    private readonly Mock<ICobCalculator> _cobCalculator = new();
    private readonly Mock<ITargetRangeResolver> _targetRange = new();
    private readonly Mock<IBasalRateResolver> _basalRates = new();
    private readonly Mock<ICarbRatioResolver> _carbRatio = new();
    private readonly PropertiesService _service;

    public PropertiesServiceTests()
    {
        _mockDDataService = new Mock<IDDataService>();
        _mockLogger = new Mock<ILogger<PropertiesService>>();
        var mockAr2Service = new Mock<IAr2Service>();

        _mockDeviceAgeService = new Mock<IDeviceAgeService>();
        _mockDeviceAgeService
            .Setup(x => x.GetCannulaAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceAgeInfo { Found = true, Age = 10, Days = 0, Hours = 10 });
        _mockDeviceAgeService
            .Setup(x => x.GetSensorAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorAgeInfo());
        _mockDeviceAgeService
            .Setup(x => x.GetInsulinAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceAgeInfo { Found = true, Age = 30, Days = 1, Hours = 6 });
        _mockDeviceAgeService
            .Setup(x => x.GetBatteryAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceAgeInfo());

        _basalRates
            .Setup(r => r.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1.0);
        _carbRatio
            .Setup(r => r.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(10.0);
        _sensitivity
            .Setup(r => r.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(50.0);

        _service = new PropertiesService(
            _mockDDataService.Object,
            _mockLogger.Object,
            TestIobCobReader.Empty(),
            mockAr2Service.Object,
            _mockDeviceAgeService.Object,
            _therapySettings.Object,
            _carbRatio.Object,
            _sensitivity.Object,
            _cobCalculator.Object,
            _basalRates.Object,
            new BolusWizardPreviewReader(_therapySettings.Object, _sensitivity.Object, _targetRange.Object, new BolusWizardService()),
            new OpenApsService(),
            _statusExtras.Object,
            _glucoseUnits.Object,
            TimeProvider.System,
            Options.Create(new DbSizeOptions())
        );
    }

    [Fact]
    public async Task GetAllPropertiesAsync_ReturnsFilteredProperties()
    {
        // Arrange
        var testDData = CreateTestDData();
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        // Act
        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.True(result.Count > 0);

        // Should contain expected properties
        Assert.True(result.ContainsKey("bgnow"));
        Assert.True(result.ContainsKey("delta"));
        Assert.True(result.ContainsKey("direction"));
    }

    [Theory]
    [InlineData(59, "current")]
    [InlineData(60, "warn")]
    [InlineData(74, "warn")]
    [InlineData(75, "urgent")]
    public async Task DbSize_StatusFollowsTheConfiguredBudget(int percent, string status)
    {
        const long mib = 1024 * 1024;
        var service = ServiceWithBudget(maxMiB: 100);
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { DbStats = new DbStats { DataSize = percent * mib / 2, IndexSize = percent * mib / 2 } });

        var result = await service.GetPropertiesAsync(new[] { "dbsize" }, CancellationToken.None);

        var dbsize = (Dictionary<string, object>)result["dbsize"];
        dbsize["size"].Should().Be(percent * mib, "the size is the data and the indexes together");
        dbsize["percentage"].Should().Be(percent);
        dbsize["status"].Should().Be(status);
    }

    [Theory]
    [InlineData(59, 0)]
    [InlineData(60, 1)]
    [InlineData(75, 2)]
    public async Task DbSize_CarriesNightscoutsFieldsInMiB(int percent, int level)
    {
        const long mib = 1024 * 1024;
        var service = ServiceWithBudget(maxMiB: 100);
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { DbStats = new DbStats { DataSize = percent * mib / 2, IndexSize = percent * mib / 2 } });

        var result = await service.GetPropertiesAsync(new[] { "dbsize" }, CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(result["dbsize"]);
        json.GetProperty("dataPercentage").GetInt32().Should().Be(percent);
        json.GetProperty("totalDataSize").GetDouble().Should().Be(percent);
        json.GetProperty("notificationLevel").GetInt32().Should().Be(level);
        json.GetProperty("details").GetProperty("dataSize").GetDouble().Should().Be(percent);
        json.GetProperty("details").GetProperty("maxSize").GetDouble().Should().Be(100);
        json.GetProperty("display").GetString().Should().Be($"{percent}%");
    }

    [Theory]
    [InlineData(2048, 1228.5, 1, "warn")]
    [InlineData(2048, 1227.5, 0, "current")]
    [InlineData(2047, 1534.5, 1, "warn")]
    [InlineData(2047, 1535.0, 2, "urgent")]
    public async Task DbSize_ComparesMiBAgainstTheFlooredThreshold(int maxMiB, double usedMiB, int level, string status)
    {
        var service = ServiceWithBudget(maxMiB);
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { DbStats = new DbStats { DataSize = (long)(usedMiB * 1024 * 1024) } });

        var result = await service.GetPropertiesAsync(new[] { "dbsize" }, CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(result["dbsize"]);
        json.GetProperty("notificationLevel").GetInt32().Should().Be(level);
        json.GetProperty("status").GetString().Should().Be(status);
    }

    [Fact]
    public async Task DbSize_RoundsDetailsDataSizeTiesUpLikeToFixed()
    {
        var service = ServiceWithBudget(maxMiB: 100);
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { DbStats = new DbStats { DataSize = 131_072 } });

        var result = await service.GetPropertiesAsync(new[] { "dbsize" }, CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(result["dbsize"]);
        json.GetProperty("details").GetProperty("dataSize").GetDouble().Should().Be(0.13);
    }

    [Fact]
    public async Task DbSize_RoundsDetailsToTwoDecimalsAndLeavesTotalDataSizeExact()
    {
        var service = ServiceWithBudget(maxMiB: 100);
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { DbStats = new DbStats { DataSize = 1_000_000 } });

        var result = await service.GetPropertiesAsync(new[] { "dbsize" }, CancellationToken.None);

        var json = JsonSerializer.SerializeToElement(result["dbsize"]);
        json.GetProperty("totalDataSize").GetDouble().Should().BeApproximately(1_000_000 / 1048576.0, 1e-12);
        json.GetProperty("details").GetProperty("dataSize").GetDouble().Should().Be(0.95);
    }

    [Fact]
    public async Task DbSize_DefaultsToABudgetOf2048MiB()
    {
        var service = ServiceWithBudget(new DbSizeOptions());
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { DbStats = new DbStats { DataSize = 1024L * 1024 * 1024 } });

        var result = await service.GetPropertiesAsync(new[] { "dbsize" }, CancellationToken.None);

        ((Dictionary<string, object>)result["dbsize"])["percentage"].Should().Be(50);
    }

    private PropertiesService ServiceWithBudget(int maxMiB) =>
        ServiceWithBudget(new DbSizeOptions { MaxMiB = maxMiB });

    private PropertiesService ServiceWithBudget(DbSizeOptions budget, TimeProvider? time = null) =>
        new(
            _mockDDataService.Object,
            _mockLogger.Object,
            TestIobCobReader.Empty(),
            Mock.Of<IAr2Service>(),
            _mockDeviceAgeService.Object,
            _therapySettings.Object,
            _carbRatio.Object,
            _sensitivity.Object,
            _cobCalculator.Object,
            _basalRates.Object,
            new BolusWizardPreviewReader(_therapySettings.Object, _sensitivity.Object, _targetRange.Object, new BolusWizardService()),
            new OpenApsService(),
            _statusExtras.Object,
            _glucoseUnits.Object,
            time ?? TimeProvider.System,
            Options.Create(budget)
        );

    [Theory]
    [InlineData(15 * 60_000, true)]
    [InlineData(15 * 60_000 + 1, false)]
    [InlineData(16 * 60_000, false)]
    public async Task Direction_IsLeftOutOnceTheNewestReadingIsMoreThan15MinutesOld(long ageMills, bool served)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 11, 12, 0, 0, TimeSpan.Zero));
        var newest = time.GetUtcNow().ToUnixTimeMilliseconds() - ageMills;
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData
            {
                Sgvs =
                [
                    new Entry { Type = "sgv", Mills = newest, Mgdl = 120, Direction = "SingleUp" },
                    new Entry { Type = "sgv", Mills = newest + ageMills + DeviceClockSkew.ToleranceMs + 60_000, Mgdl = 130, Direction = "Flat" },
                ],
            });

        var result = await ServiceWithBudget(new DbSizeOptions(), time)
            .GetPropertiesAsync(["bgnow", "direction"], CancellationToken.None);

        result.ContainsKey("direction").Should().Be(served, "a reading dated further ahead than a clock may run is not the one now");
        if (served)
            ((Dictionary<string, object?>)result["direction"])["value"].Should().Be("SingleUp");
        result.Should().ContainKey("bgnow", "the reading itself is served whatever its age");
    }

    [Fact]
    public async Task GetPropertiesAsync_WithSpecificNames_ReturnsOnlyRequestedProperties()
    {
        // Arrange
        var testDData = CreateTestDData();
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        var requestedProperties = new[] { "bgnow", "delta" };

        // Act
        var result = await _service.GetPropertiesAsync(requestedProperties, CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.True(result.ContainsKey("bgnow"));
        Assert.True(result.ContainsKey("delta"));
        Assert.False(result.ContainsKey("direction"));
    }

    [Fact]
    public async Task GetPropertiesAsync_BgNow_IsTheNewestFiveMinuteBucket()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = new DData
        {
            Sgvs = new List<Entry>
            {
                new() { Type = "sgv", Mills = now - 5 * 60 * 1000, Mgdl = 90 },
                new() { Type = "sgv", Mills = now - 2 * 60 * 1000, Mgdl = 100 },
                new() { Type = "sgv", Mills = now - 60 * 1000, Mgdl = 110 },
                new() { Type = "sgv", Mills = now, Mgdl = 120 },
            },
        };
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetPropertiesAsync(new[] { "bgnow" }, CancellationToken.None);

        var json = JsonSerializer.Serialize(result, NightscoutJsonOptions.Create());
        using var doc = JsonDocument.Parse(json);
        var bgnow = doc.RootElement.GetProperty("bgnow");

        Assert.Equal(110, bgnow.GetProperty("mean").GetDouble());
        Assert.Equal(120, bgnow.GetProperty("last").GetDouble());
        Assert.Equal(now, bgnow.GetProperty("mills").GetInt64());
        Assert.Equal(
            new[] { 100.0, 110.0, 120.0 },
            bgnow.GetProperty("sgvs").EnumerateArray().Select(s => s.GetProperty("mgdl").GetDouble())
        );
        Assert.False(bgnow.TryGetProperty("errors", out _));
    }

    [Fact]
    public async Task GetPropertiesAsync_BgNow_LeavesSensorErrorCodesOutOfTheMean()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = new DData
        {
            Sgvs = new List<Entry>
            {
                new() { Type = "sgv", Mills = now - 60 * 1000, Mgdl = 100 },
                new() { Type = "sgv", Mills = now, Mgdl = 5 },
            },
        };
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetPropertiesAsync(new[] { "bgnow" }, CancellationToken.None);

        var json = JsonSerializer.Serialize(result, NightscoutJsonOptions.Create());
        using var doc = JsonDocument.Parse(json);
        var bgnow = doc.RootElement.GetProperty("bgnow");

        Assert.Equal(100, bgnow.GetProperty("mean").GetDouble());
        Assert.Equal(100, bgnow.GetProperty("last").GetDouble());
        Assert.Equal(now - 60 * 1000, bgnow.GetProperty("mills").GetInt64());
        Assert.Equal(5, bgnow.GetProperty("errors")[0].GetProperty("mgdl").GetDouble());
    }

    [Fact]
    public async Task GetPropertiesAsync_Delta_FromOneMinuteReadings_IsTheChangeBetweenBucketMeans()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = Enumerable
            .Range(0, 20)
            .Select(m => new Entry { Type = "sgv", Mills = now - m * 60 * 1000, Mgdl = 200 - 2 * m })
            .ToList();

        var delta = await GetDeltaAsync(readings);

        // Buckets {200,198,196} and {194,192,190,188,186}: means 198 and 190, newest valid 3 minutes apart.
        Assert.Equal(8, delta.GetProperty("mgdl").GetDouble());
        Assert.Equal(190, delta.GetProperty("mean5MinsAgo").GetDouble());
        Assert.Equal(8, delta.GetProperty("absolute").GetDouble());
        Assert.Equal(3, delta.GetProperty("elapsedMins").GetDouble());
        Assert.False(delta.GetProperty("interpolated").GetBoolean());
        Assert.Equal("+8", delta.GetProperty("display").GetString());
    }

    [Fact]
    public async Task GetPropertiesAsync_Delta_FromFiveMinuteReadings_IsTheChangeBetweenReadings()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = new List<Entry>
        {
            new() { Type = "sgv", Mills = now - 10 * 60 * 1000, Mgdl = 90 },
            new() { Type = "sgv", Mills = now - 5 * 60 * 1000, Mgdl = 100 },
            new() { Type = "sgv", Mills = now, Mgdl = 105 },
        };

        var delta = await GetDeltaAsync(readings);

        Assert.Equal(5, delta.GetProperty("mgdl").GetDouble());
        Assert.Equal(100, delta.GetProperty("mean5MinsAgo").GetDouble());
        Assert.Equal(5, delta.GetProperty("elapsedMins").GetDouble());
    }

    [Fact]
    public async Task GetPropertiesAsync_Delta_SkipsAnEmptyBucketAndInterpolatesOverTheGap()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = new List<Entry>
        {
            new() { Type = "sgv", Mills = now, Mgdl = 120 },
            new() { Type = "sgv", Mills = now - 10 * 60 * 1000, Mgdl = 100 },
            new() { Type = "sgv", Mills = now - 11 * 60 * 1000, Mgdl = 96 },
        };

        var delta = await GetDeltaAsync(readings);

        // Previous bucket mean is 98, 10 minutes back: 120 - (120 - 98) / 10 * 5 = 109.
        Assert.Equal(10, delta.GetProperty("elapsedMins").GetDouble());
        Assert.True(delta.GetProperty("interpolated").GetBoolean());
        Assert.Equal(109, delta.GetProperty("mean5MinsAgo").GetDouble());
        Assert.Equal(11, delta.GetProperty("mgdl").GetDouble());
        Assert.Equal(22, delta.GetProperty("absolute").GetDouble());
    }

    [Fact]
    public async Task GetPropertiesAsync_Delta_LeavesSensorErrorCodesOutOfTheBucketMeans()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = new List<Entry>
        {
            new() { Type = "sgv", Mills = now, Mgdl = 120 },
            new() { Type = "sgv", Mills = now - 60 * 1000, Mgdl = 39 },
            new() { Type = "sgv", Mills = now - 4 * 60 * 1000, Mgdl = 20 },
            new() { Type = "sgv", Mills = now - 5 * 60 * 1000, Mgdl = 100 },
        };

        var delta = await GetDeltaAsync(readings);

        Assert.Equal(20, delta.GetProperty("absolute").GetDouble());
        Assert.Equal(5, delta.GetProperty("elapsedMins").GetDouble());
    }

    [Fact]
    public async Task GetPropertiesAsync_Delta_IsAbsentWithoutASecondPopulatedBucket()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = new List<Entry>
        {
            new() { Type = "sgv", Mills = now, Mgdl = 120 },
            new() { Type = "sgv", Mills = now - 60 * 1000, Mgdl = 118 },
            new() { Type = "sgv", Mills = now - 5 * 60 * 1000, Mgdl = 5 },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { Sgvs = readings });

        var result = await _service.GetPropertiesAsync(new[] { "delta" }, CancellationToken.None);

        Assert.False(result.ContainsKey("delta"));
    }

    [Theory]
    [InlineData(111, 110, 11, "+11")]
    [InlineData(89, 90, -10, "-10")]
    [InlineData(88, 89, -11, "-11")]
    public async Task GetPropertiesAsync_Delta_RoundsHalvesTowardsPositiveInfinityLikeJavaScript(
        double newest,
        double second,
        int expectedMgdl,
        string expectedDisplay
    )
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = new List<Entry>
        {
            new() { Type = "sgv", Mills = now, Mgdl = newest },
            new() { Type = "sgv", Mills = now - 2 * 60 * 1000, Mgdl = second },
            new() { Type = "sgv", Mills = now - 4 * 60 * 1000, Mgdl = 100 },
            new() { Type = "sgv", Mills = now - 6 * 60 * 1000, Mgdl = 100 },
        };

        var delta = await GetDeltaAsync(readings);

        Assert.Equal(expectedMgdl, delta.GetProperty("mgdl").GetDouble());
        Assert.Equal(expectedDisplay, delta.GetProperty("display").GetString());
    }

    [Fact]
    public async Task GetPropertiesAsync_Delta_PublishesThePreviousBucket()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = new List<Entry>
        {
            new() { Type = "sgv", Mills = now, Mgdl = 120 },
            new() { Type = "sgv", Mills = now - 4 * 60 * 1000, Mgdl = 100 },
            new() { Type = "sgv", Mills = now - 5 * 60 * 1000, Mgdl = 20 },
            new() { Type = "sgv", Mills = now - 6 * 60 * 1000, Mgdl = 90 },
        };

        var delta = await GetDeltaAsync(readings);

        var previous = delta.GetProperty("previous");
        Assert.Equal(95, previous.GetProperty("mean").GetDouble());
        Assert.Equal(100, previous.GetProperty("last").GetDouble());
        Assert.Equal(now - 4 * 60 * 1000, previous.GetProperty("mills").GetInt64());
        Assert.Equal(3, previous.GetProperty("sgvs").GetArrayLength());
        Assert.Equal(20, previous.GetProperty("errors")[0].GetProperty("mgdl").GetDouble());
        Assert.False(delta.TryGetProperty("current", out _));
    }

    [Theory]
    [InlineData(39)]
    [InlineData(10)]
    public async Task GetPropertiesAsync_NewestBucketOfOnlyErrorCodes_HasNoMeanDeltaOrForecast(double code)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = new List<Entry>
        {
            new() { Type = "sgv", Mills = now, Mgdl = code },
            new() { Type = "sgv", Mills = now - 5 * 60 * 1000, Mgdl = 60 },
            new() { Type = "sgv", Mills = now - 10 * 60 * 1000, Mgdl = 80 },
        };
        var service = new PropertiesService(
            _mockDDataService.Object,
            _mockLogger.Object,
            TestIobCobReader.Empty(),
            new Ar2Service(NullLogger<Ar2Service>.Instance),
            _mockDeviceAgeService.Object,
            _therapySettings.Object,
            _carbRatio.Object,
            _sensitivity.Object,
            _cobCalculator.Object,
            _basalRates.Object,
            new BolusWizardPreviewReader(_therapySettings.Object, _sensitivity.Object, _targetRange.Object, new BolusWizardService()),
            new OpenApsService(),
            _statusExtras.Object,
            _glucoseUnits.Object,
            TimeProvider.System,
            Options.Create(new DbSizeOptions())
        );
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { Sgvs = readings });

        var result = await service.GetPropertiesAsync(new[] { "bgnow", "delta", "ar2" }, CancellationToken.None);

        var json = JsonSerializer.Serialize(result, NightscoutJsonOptions.Create());
        using var doc = JsonDocument.Parse(json);
        var bgnow = doc.RootElement.GetProperty("bgnow");
        Assert.Equal(code, bgnow.GetProperty("mgdl").GetDouble());
        Assert.False(bgnow.TryGetProperty("mean", out _));
        Assert.False(bgnow.TryGetProperty("mills", out _));
        Assert.False(doc.RootElement.TryGetProperty("delta", out _));
        var forecast = doc.RootElement.GetProperty("ar2").GetProperty("forecast");
        Assert.Equal(0, forecast.GetProperty("predicted").GetArrayLength());
        Assert.Equal(0, forecast.GetProperty("avgLoss").GetDouble());
    }

    [Fact]
    public async Task GetPropertiesAsync_BgNow_ListsOnlyReadingsBelowThirtyNineAsErrors()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = new List<Entry>
        {
            new() { Type = "sgv", Mills = now, Mgdl = 100 },
            new() { Type = "sgv", Mills = now - 60 * 1000, Mgdl = 39 },
            new() { Type = "sgv", Mills = now - 2 * 60 * 1000, Mgdl = 38 },
        };
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { Sgvs = readings });

        var result = await _service.GetPropertiesAsync(new[] { "bgnow" }, CancellationToken.None);

        var json = JsonSerializer.Serialize(result, NightscoutJsonOptions.Create());
        using var doc = JsonDocument.Parse(json);
        var bgnow = doc.RootElement.GetProperty("bgnow");
        Assert.Equal(100, bgnow.GetProperty("mean").GetDouble());
        Assert.Equal(38, Assert.Single(bgnow.GetProperty("errors").EnumerateArray()).GetProperty("mgdl").GetDouble());
        Assert.Equal(3, bgnow.GetProperty("sgvs").GetArrayLength());
    }

    private async Task<JsonElement> GetDeltaAsync(List<Entry> sgvs)
    {
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DData { Sgvs = sgvs });

        var result = await _service.GetPropertiesAsync(new[] { "delta" }, CancellationToken.None);

        var json = JsonSerializer.Serialize(result, NightscoutJsonOptions.Create());
        return JsonDocument.Parse(json).RootElement.GetProperty("delta").Clone();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_EmitsIobAndCobAtZero_WithDisplayFields()
    {
        // Legacy clients (LoopFollow, Trio) treat a missing `iob`/`cob` as "unsupported"
        // rather than "zero", so both must be present even with no insulin/carbs on board.
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var iob = Assert.IsType<Dictionary<string, object?>>(result["iob"]);
        Assert.Equal(0d, iob["iob"]);
        Assert.Equal("0", iob["display"]);
        Assert.Equal("IOB: 0U", iob["displayLine"]);

        var cob = Assert.IsType<Dictionary<string, object?>>(result["cob"]);
        Assert.Equal(0d, cob["cob"]);
        Assert.Equal(0d, cob["display"]);
        Assert.Equal("COB: 0g", cob["displayLine"]);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_LastBolus_IsTheLegacyTreatmentChartedOnTheReadingsAroundIt()
    {
        var bolus = new Nocturne.Core.Models.V4.Bolus { Id = Guid.NewGuid(), Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000).UtcDateTime, Insulin = 2 };
        var ddata = new DData
        {
            Treatments = [new Treatment { Id = "other", EventType = "Correction Bolus", Mills = 2_000_000, Insulin = 1, Notes = "other" },
                new Treatment { Id = bolus.Id.ToString(), EventType = "Correction Bolus", Mills = bolus.Mills, Insulin = 2, Notes = "bolus" }],
            Sgvs = [new Entry { Mills = 700_000, Mgdl = 100 }, new Entry { Mills = 1_300_000, Mgdl = 111 }],
        };

        var iob = await PropertyReadingAsync("iob", new IobResult { Iob = 1, LastBolus = bolus }, new CobResult(), ddata);

        var lastBolus = iob.GetProperty("lastBolus");
        lastBolus.GetProperty("notes").GetString().Should().Be("bolus");
        lastBolus.GetProperty("mgdl").GetDouble().Should().Be(106);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_LastBolus_WithNoReadings_IsChartedAt180()
    {
        var bolus = new Nocturne.Core.Models.V4.Bolus { Id = Guid.NewGuid(), Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000).UtcDateTime, Insulin = 2 };
        var ddata = new DData
        {
            Treatments = [new Treatment { Id = "legacy", EventType = "Correction Bolus", Mills = bolus.Mills, Insulin = 2, Notes = "bolus" }],
        };

        var iob = await PropertyReadingAsync("iob", new IobResult { Iob = 1, LastBolus = bolus }, new CobResult(), ddata);

        iob.GetProperty("lastBolus").GetProperty("notes").GetString().Should().Be("bolus");
        iob.GetProperty("lastBolus").GetProperty("mgdl").GetDouble().Should().Be(180);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_Cob_CarriesTheDecayFields_AndNoTreatmentCob()
    {
        var cobResult = new CobResult { Cob = 12.34, DecayedBy = 0, IsDecaying = 0, CarbsHr = 20, RawCarbImpact = 0 };

        var cob = await PropertyReadingAsync("cob", new IobResult { Iob = 0 }, cobResult, WithATreatment());

        cob.GetProperty("display").GetDouble().Should().Be(12.3);
        cob.GetProperty("displayLine").GetString().Should().Be("COB: 12.3g");
        cob.GetProperty("carbs_hr").GetDouble().Should().Be(20);
        cob.GetProperty("decayedBy").GetInt64().Should().Be(0);
        cob.GetProperty("isDecaying").GetDouble().Should().Be(0);
        cob.GetProperty("rawCarbImpact").GetDouble().Should().Be(0);
        cob.GetProperty("lastCarbs").ValueKind.Should().Be(JsonValueKind.Null);
        cob.TryGetProperty("treatmentCOB", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_IobActivity_IsNullWhenUnknownAndTheValueOtherwise()
    {
        var unknown = await PropertyReadingAsync("iob", new IobResult { Iob = 1, Activity = null }, new CobResult(), new DData());
        var known = await PropertyReadingAsync("iob", new IobResult { Iob = 1, Activity = 0.25 }, new CobResult(), new DData());

        unknown.GetProperty("activity").ValueKind.Should().Be(JsonValueKind.Null);
        known.GetProperty("activity").GetDouble().Should().Be(0.25);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_CobActivity_IsNull()
    {
        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { Cob = 5, DecayedBy = 0, IsDecaying = 0 }, WithATreatment());

        cob.GetProperty("activity").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_CobWithNoCarbs_ShowsTheProfileAbsorptionRate()
    {
        _therapySettings
            .Setup(x => x.GetCarbAbsorptionRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(25);
        var noCarbs = new CobResult { DecayedBy = 0, IsDecaying = 0, RawCarbImpact = 0 };

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, noCarbs, WithATreatment());

        cob.GetProperty("carbs_hr").GetDouble().Should().Be(25);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceCob_HasNoDecayFields()
    {
        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { Cob = 5, ReportedByDevice = true }, new DData());

        cob.TryGetProperty("carbs_hr", out _).Should().BeFalse();
        cob.TryGetProperty("treatmentCOB", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceCob_SendsTheDeviceAndMillsItCameFrom()
    {
        var reported = new CobResult
        {
            Cob = 5,
            ReportedByDevice = true,
            Device = "loop://phone",
            Mills = 1_700_000_000_000,
        };

        var cob = await PropertyReadingAsync("cob", new IobResult { Iob = 0 }, reported, new DData());

        cob.GetProperty("device").GetString().Should().Be("loop://phone");
        cob.GetProperty("mills").GetInt64().Should().Be(1_700_000_000_000);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_CalculatedCob_HasNoDeviceOrMills()
    {
        var calculated = new CobResult
        {
            Cob = 5,
            DecayedBy = 0,
            IsDecaying = 0,
            RawCarbImpact = 0,
            Device = "loop://phone",
            Mills = 1_700_000_000_000,
        };

        var cob = await PropertyReadingAsync("cob", new IobResult { Iob = 0 }, calculated, WithATreatment());

        cob.GetProperty("cob").GetDouble().Should().Be(5);
        cob.TryGetProperty("device", out _).Should().BeFalse();
        cob.TryGetProperty("mills", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceCobWithNoDevice_LeavesTheDeviceKeyOut()
    {
        var reported = new CobResult { Cob = 5, ReportedByDevice = true, Mills = 1_700_000_000_000 };

        var cob = await PropertyReadingAsync("cob", new IobResult { Iob = 0 }, reported, new DData());

        cob.TryGetProperty("device", out _).Should().BeFalse();
        cob.GetProperty("mills").GetInt64().Should().Be(1_700_000_000_000);
    }

    [Theory]
    [InlineData("Pump", "connect", "MM Connect")]
    [InlineData("Pump", "cgm", "Pump")]
    [InlineData("Loop", "connect", "Loop")]
    public async Task ADeviceIob_NamesItsSource_AndAPumpStatusWithConnectIsMmConnect(string source, string extra, string expected)
    {
        var status = Guid.NewGuid();
        _statusExtras
            .Setup(r => r.GetByCorrelationIdsAsync(It.Is<IEnumerable<Guid>>(ids => ids.SequenceEqual(new[] { status })), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DeviceStatusExtras { CorrelationId = status, Extras = new() { [extra] = "{}" } }]);
        var reported = new IobResult { Iob = 1.5, ReportedByDevice = true, Source = source, DeviceCorrelationId = status };

        var iob = await PropertyReadingAsync("iob", reported, new CobResult(), new DData());

        iob.GetProperty("source").GetString().Should().Be(expected);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceIob_SendsTheDeviceAndMillsItCameFrom()
    {
        var reported = new IobResult
        {
            Iob = 1.5,
            ReportedByDevice = true,
            Device = "loop://phone",
            Mills = 1_700_000_000_000,
        };

        var iob = await PropertyReadingAsync("iob", reported, new CobResult(), new DData());

        iob.GetProperty("device").GetString().Should().Be("loop://phone");
        iob.GetProperty("mills").GetInt64().Should().Be(1_700_000_000_000);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceIobWithNoDevice_LeavesTheDeviceKeyOut()
    {
        var reported = new IobResult { Iob = 1.5, ReportedByDevice = true, Mills = 1_700_000_000_000 };

        var iob = await PropertyReadingAsync("iob", reported, new CobResult(), new DData());

        iob.TryGetProperty("device", out _).Should().BeFalse();
        iob.GetProperty("mills").GetInt64().Should().Be(1_700_000_000_000);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_OpenApsDeviceIob_SendsTheBasalIobAndActivityAsTheDeviceReportedThem()
    {
        var reported = new IobResult
        {
            Iob = 1.5,
            BasalIob = 0.31,
            DeviceBasaliob = 0.31,
            DeviceActivity = 0.0123,
            Source = "OpenAPS",
            ReportedByDevice = true,
            Mills = 1_700_000_000_000,
        };

        var iob = await PropertyReadingAsync("iob", reported, new CobResult(), new DData());

        iob.GetProperty("basaliob").GetDouble().Should().Be(0.31);
        iob.TryGetProperty("basalIob", out _).Should().BeFalse();
        iob.GetProperty("activity").GetDouble().Should().Be(0.0123);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_LoopDeviceIob_HasNoBasaliob()
    {
        var reported = new IobResult
        {
            Iob = 1.5,
            BasalIob = 0.31,
            Source = "Loop",
            ReportedByDevice = true,
            Mills = 1_700_000_000_000,
        };

        var iob = await PropertyReadingAsync("iob", reported, new CobResult(), new DData());

        iob.TryGetProperty("basaliob", out _).Should().BeFalse();
        iob.TryGetProperty("basalIob", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_CalculatedIob_HasNoBasaliob()
    {
        var calculated = new IobResult { Iob = 1.5, BasalIob = 0.31, Source = "OpenAPS" };

        var iob = await PropertyReadingAsync("iob", calculated, new CobResult(), new DData());

        iob.TryGetProperty("basaliob", out _).Should().BeFalse();
        iob.GetProperty("basalIob").GetDouble().Should().Be(0.31);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_CalculatedIob_HasNoDeviceOrMills()
    {
        var calculated = new IobResult
        {
            Iob = 1.5,
            Device = "loop://phone",
            Mills = 1_700_000_000_000,
        };

        var iob = await PropertyReadingAsync("iob", calculated, new CobResult(), new DData());

        iob.GetProperty("iob").GetDouble().Should().Be(1.5);
        iob.TryGetProperty("device", out _).Should().BeFalse();
        iob.TryGetProperty("mills", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceCob_SendsTheCobFromTheTreatmentsAsANumber()
    {
        SetTreatmentCob(12.5);

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { Cob = 5, ReportedByDevice = true }, WithATreatment());

        cob.GetProperty("cob").GetDouble().Should().Be(5);
        cob.GetProperty("treatmentCOB").GetDouble().Should().Be(12.5);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(double.NaN)]
    public async Task GetAllPropertiesAsync_DeviceCob_LeavesOutATreatmentCobThatIsZeroOrUnknown(double calculated)
    {
        SetTreatmentCob(calculated);

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { Cob = 5, ReportedByDevice = true }, WithATreatment());

        cob.TryGetProperty("treatmentCOB", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAllPropertiesAsync_DeviceIob_LeavesOutATreatmentIobThatHiddenInsulinCouldRaise(bool lacksHiddenInsulin)
    {
        var iob = SerializeProperty(await PropertiesReadingAsync(
            "iob", new IobResult { Iob = 2, ReportedByDevice = true }, new CobResult(), WithATreatment(), lacksHiddenInsulin: lacksHiddenInsulin), "iob");

        iob.GetProperty("iob").GetDouble().Should().Be(2);
        iob.TryGetProperty("treatmentIob", out _).Should().Be(!lacksHiddenInsulin);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceCob_LeavesOutATreatmentCobThatHiddenCarbsCouldRaise()
    {
        SetTreatmentCob(12.5);

        var cob = SerializeProperty(await PropertiesReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { Cob = 5, ReportedByDevice = true }, WithATreatment(), lacksHiddenCarbs: true), "cob");

        cob.GetProperty("cob").GetDouble().Should().Be(5);
        cob.TryGetProperty("treatmentCOB", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceCobWithNoTreatments_LeavesOutTheTreatmentCob()
    {
        SetTreatmentCob(12.5);

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { Cob = 5, ReportedByDevice = true }, new DData());

        cob.GetProperty("cob").GetDouble().Should().Be(5);
        cob.TryGetProperty("treatmentCOB", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceCobWithNoSensitivity_LeavesOutTheTreatmentCob()
    {
        SetTreatmentCob(12.5);
        _sensitivity
            .Setup(r => r.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((double?)null);

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { Cob = 5, ReportedByDevice = true }, WithATreatment());

        cob.GetProperty("cob").GetDouble().Should().Be(5);
        cob.TryGetProperty("treatmentCOB", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceCobWithNoCarbRatio_LeavesOutTheTreatmentCob()
    {
        SetTreatmentCob(12.5);
        _carbRatio
            .Setup(r => r.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((double?)null);

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { Cob = 5, ReportedByDevice = true }, WithATreatment());

        cob.TryGetProperty("treatmentCOB", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_NoTreatmentsAtAll_CobIsAnEmptyObject()
    {
        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { DecayedBy = 0, IsDecaying = 0, RawCarbImpact = 0 }, new DData());

        cob.ValueKind.Should().Be(JsonValueKind.Object);
        cob.EnumerateObject().Should().BeEmpty();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_NoSensitivity_CobIsAnEmptyObject()
    {
        _sensitivity
            .Setup(r => r.FindSensitivityAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((double?)null);

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { DecayedBy = 0, IsDecaying = 0, RawCarbImpact = 0 }, WithATreatment());

        cob.EnumerateObject().Should().BeEmpty();
    }

    private void SetTreatmentCob(double cob) =>
        _cobCalculator
            .Setup(c => c.CalculateFromTreatmentsAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(), It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(), It.IsAny<long>(),
                It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult { Cob = cob });

    private static DData WithATreatment() =>
        new() { Treatments = [new Treatment { EventType = "Carb Correction", Mills = 1_000, Carbs = 10 }] };

    /// <summary>
    /// Nightscout 15.0.9 <c>lib/plugins/cob.js</c> <c>cobTotal</c> returns <c>{}</c> when no carb ratio is
    /// set at the time and no device COB is current, and <c>sbx.offerProperty</c> keeps that object.
    /// </summary>
    [Fact]
    public async Task GetAllPropertiesAsync_NoCarbRatio_CobIsAnEmptyObject()
    {
        _carbRatio
            .Setup(r => r.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((double?)null);

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { DecayedBy = 0, IsDecaying = 0, RawCarbImpact = 0 }, new DData());

        cob.ValueKind.Should().Be(JsonValueKind.Object);
        cob.EnumerateObject().Should().BeEmpty();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_NoCarbRatio_StillShowsADeviceCob()
    {
        _carbRatio
            .Setup(r => r.GetCarbRatioAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((double?)null);

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, new CobResult { Cob = 5, ReportedByDevice = true }, new DData());

        cob.GetProperty("cob").GetDouble().Should().Be(5);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_AnUnknownCob_IsLeftOut()
    {
        var properties = await PropertiesReadingAsync("cob", new IobResult { Iob = 0 }, null, WithATreatment());

        properties.Should().NotContainKey("cob");
    }

    /// <summary>
    /// Nightscout 15.0.9 <c>lib/plugins/cob.js</c> <c>fromTreatments</c> sends <c>carbs_hr</c> as the
    /// profile's value, undefined with none set, which JSON leaves out, and its carb impact multiplies by
    /// it, giving NaN, which JSON sends as null.
    /// </summary>
    [Fact]
    public async Task GetAllPropertiesAsync_NoAbsorptionRate_LeavesCarbsHrOut_AndSendsANullCarbImpact()
    {
        var noCarbs = new CobResult { DecayedBy = 0, IsDecaying = 0, RawCarbImpact = 0 };

        var cob = await PropertyReadingAsync(
            "cob", new IobResult { Iob = 0 }, noCarbs, WithATreatment());

        cob.GetProperty("cob").GetDouble().Should().Be(0);
        cob.TryGetProperty("carbs_hr", out _).Should().BeFalse();
        cob.GetProperty("rawCarbImpact").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DecayingCarbs_SendTheCarbImpact()
    {
        var decaying = new CobResult { Cob = 20, DecayedBy = 0, IsDecaying = 1, CarbsHr = 30, RawCarbImpact = 1.5 };

        var cob = await PropertyReadingAsync("cob", new IobResult { Iob = 0 }, decaying, WithATreatment());

        cob.GetProperty("rawCarbImpact").GetDouble().Should().Be(1.5);
    }

    private async Task<JsonElement> PropertyReadingAsync(string name, IobResult iob, CobResult cob, DData ddata) =>
        SerializeProperty(await PropertiesReadingAsync(name, iob, cob, ddata), name);

    private async Task<Dictionary<string, object>> PropertiesReadingAsync(
        string name, IobResult iob, CobResult? cob, DData ddata, bool lacksHiddenCarbs = false, bool lacksHiddenInsulin = false)
    {
        var reader = new Mock<IIobCobReader>();
        reader
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(iob, cob, new IobCobInputs([], [], [], PumpSuspensions.None)
            {
                LacksHiddenCarbs = lacksHiddenCarbs,
                LacksHiddenInsulin = lacksHiddenInsulin,
            }));
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);
        var service = new PropertiesService(
            _mockDDataService.Object,
            _mockLogger.Object,
            reader.Object,
            Mock.Of<IAr2Service>(),
            _mockDeviceAgeService.Object,
            _therapySettings.Object,
            _carbRatio.Object,
            _sensitivity.Object,
            _cobCalculator.Object,
            _basalRates.Object,
            new BolusWizardPreviewReader(_therapySettings.Object, _sensitivity.Object, _targetRange.Object, new BolusWizardService()),
            new OpenApsService(),
            _statusExtras.Object,
            _glucoseUnits.Object,
            TimeProvider.System,
            Options.Create(new DbSizeOptions())
        );

        return await service.GetPropertiesAsync([name], CancellationToken.None);
    }

    [Fact]
    public async Task AnUnknownIob_LeavesTheIobPropertyOut_AsNightscoutDoesWithItsIobPluginOff()
    {
        var properties = await PropertiesReadingAsync("iob", new IobResult(), new CobResult(), new DData());

        properties.Should().NotContainKey("iob");
    }

    [Fact]
    public async Task GetAllPropertiesAsync_EmitsDeviceAgeProperties()
    {
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        Assert.True(result.ContainsKey("cage"));
        Assert.True(result.ContainsKey("sage"));
        Assert.True(result.ContainsKey("iage"));
        Assert.True(result.ContainsKey("bage"));

        var cage = Assert.IsType<Dictionary<string, object?>>(result["cage"]);
        Assert.Equal(true, cage["found"]);
        Assert.Equal(10, cage["age"]);

        var sage = Assert.IsType<Dictionary<string, object?>>(result["sage"]);
        Assert.True(sage.ContainsKey("Sensor Start"));
        Assert.True(sage.ContainsKey("Sensor Change"));
        Assert.Equal("Sensor Start", sage["min"]);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_RequestsInsulinAgeInDaysDisplay()
    {
        DeviceAgePreferences? insulinPreferences = null;
        _mockDeviceAgeService
            .Setup(x => x.GetInsulinAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<DeviceAgePreferences, Guid?, CancellationToken>((prefs, _, _) => insulinPreferences = prefs)
            .ReturnsAsync(new DeviceAgeInfo { Found = true, Age = 50, Days = 2, Hours = 2, Display = "2d2h" });
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        Assert.NotNull(insulinPreferences);
        Assert.Equal("days", insulinPreferences.Display);
        var iage = Assert.IsType<Dictionary<string, object?>>(result["iage"]);
        Assert.Equal("2d2h", iage["display"]);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_DeviceAgeFields_SurviveNightscoutSerialization()
    {
        // The Nightscout response filter serializes with WhenWritingDefault, which strips
        // zero/false members from typed objects. Age fields are legitimately zero right
        // after a site change, so they must be projected as dictionaries to reach clients.
        _mockDeviceAgeService
            .Setup(x => x.GetCannulaAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceAgeInfo { Found = true, Age = 0, Days = 0, Hours = 0, TreatmentDate = 1000 });
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var cage = SerializeProperty(result, "cage");

        Assert.True(cage.GetProperty("found").GetBoolean());
        Assert.Equal(0, cage.GetProperty("age").GetInt32());
        Assert.Equal(0, cage.GetProperty("days").GetInt32());
        Assert.Equal(DeviceAgeLevel.None, cage.GetProperty("level").GetInt32());
    }

    [Fact]
    public async Task GetAllPropertiesAsync_CageWithNoSiteChange_HasNightscoutShape()
    {
        _mockDeviceAgeService
            .Setup(x => x.GetCannulaAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeviceAgeInfo());
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var cage = SerializeProperty(result, "cage");

        Assert.False(cage.GetProperty("found").GetBoolean());
        Assert.Equal(-3, cage.GetProperty("level").GetInt32());
        Assert.Equal("n/a ", cage.GetProperty("display").GetString());
        Assert.Equal(JsonValueKind.Null, cage.GetProperty("treatmentDate").ValueKind);
        Assert.False(cage.TryGetProperty("days", out _));
    }

    [Fact]
    public async Task GetAllPropertiesAsync_SageWithNoSensorEvents_HasNightscoutShape()
    {
        _mockDeviceAgeService
            .Setup(x => x.GetSensorAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorAgeInfo());
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var sage = SerializeProperty(result, "sage");
        var start = sage.GetProperty("Sensor Start");
        var change = sage.GetProperty("Sensor Change");

        Assert.Equal("Sensor Start", sage.GetProperty("min").GetString());
        Assert.False(start.GetProperty("found").GetBoolean());
        Assert.Equal(-3, start.GetProperty("level").GetInt32());
        Assert.Equal("n/a ", start.GetProperty("display").GetString());
        Assert.False(change.GetProperty("found").GetBoolean());
        Assert.False(change.TryGetProperty("level", out _));
        Assert.False(change.TryGetProperty("display", out _));
    }

    [Fact]
    public async Task ASensorStartALaterChangeReplaced_KeepsItsAgeBesideNotFound()
    {
        _mockDeviceAgeService
            .Setup(x => x.GetSensorAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorAgeInfo
            {
                SensorStart = new DeviceAgeInfo { Found = false, Age = 120, Days = 5, Hours = 0, MinFractions = 7, TreatmentDate = 1000, Notes = "left arm", Display = "5d0h" },
                SensorChange = new DeviceAgeInfo { Found = true, Age = 20, Hours = 20, TreatmentDate = 2000, Display = "20h" },
                Min = "Sensor Change",
            });

        var start = (await GetAllAsJsonAsync(CreateTestDData())).GetProperty("sage").GetProperty("Sensor Start");

        start.GetProperty("found").GetBoolean().Should().BeFalse();
        start.GetProperty("treatmentDate").GetInt64().Should().Be(1000);
        start.GetProperty("age").GetInt32().Should().Be(120);
        start.GetProperty("days").GetInt32().Should().Be(5);
        start.GetProperty("hours").GetInt32().Should().Be(0);
        start.GetProperty("minFractions").GetInt32().Should().Be(7);
        start.GetProperty("notes").GetString().Should().Be("left arm");
        start.GetProperty("display").GetString().Should().Be("5d0h");
        start.GetProperty("displayLong").GetString().Should().Be("5 days 0 hours");
        start.TryGetProperty("level", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(null, "-", "&#45;")]
    [InlineData("CGM ERROR", "-", "&#45;")]
    [InlineData("NONE", "⇼", "&#8700;")]
    public async Task ADirection_IsSentAsUploaded_AndOneNightscoutDoesNotKnowIsADash(string? sent, string label, string entity)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var direction = (await GetAllAsJsonAsync(new DData { Sgvs = [new() { Type = "sgv", Mills = now, Mgdl = 120, Direction = sent }] }))
            .GetProperty("direction");

        direction.GetProperty("label").GetString().Should().Be(label);
        direction.GetProperty("entity").GetString().Should().Be(entity);
        (direction.TryGetProperty("value", out var value) ? value.GetString() : null).Should().Be(sent);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_SageWithSensorStart_SetsLevelOnlyOnMin()
    {
        _mockDeviceAgeService
            .Setup(x => x.GetSensorAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SensorAgeInfo
            {
                SensorStart = new DeviceAgeInfo { Found = true, Age = 120, Days = 5, Hours = 0, TreatmentDate = 1000, Display = "5d0h" },
            });
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var sage = SerializeProperty(result, "sage");
        var start = sage.GetProperty("Sensor Start");

        Assert.True(start.GetProperty("found").GetBoolean());
        Assert.Equal(-3, start.GetProperty("level").GetInt32());
        Assert.Equal("5 days 0 hours", start.GetProperty("displayLong").GetString());
        Assert.False(sage.GetProperty("Sensor Change").TryGetProperty("level", out _));
    }

    [Fact]
    public async Task GetAllPropertiesAsync_AsksForSageWithDaysDisplay()
    {
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        await _service.GetAllPropertiesAsync(CancellationToken.None);

        _mockDeviceAgeService.Verify(
            x => x.GetSensorAgeAsync(
                It.Is<DeviceAgePreferences>(p => p.Display == "days"),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Bwp_WithAStaleReading_ReportsDataIsNotCurrentAndNoDisplay()
    {
        var bwp = await BwpAsync(readingAgeMinutes: 16, iob: 0, hasProfile: true);

        bwp.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("Data isn't current");
        bwp.GetProperty("scaledSGV").GetDouble().Should().Be(120);
        bwp.GetProperty("bolusEstimate").GetDouble().Should().Be(0);
        bwp.TryGetProperty("displayLine", out _).Should().BeFalse(
            "Nightscout's calc returns before the display fields when there is an error");
        bwp.TryGetProperty("iob", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Bwp_WithAnUnknownIob_ReportsTheMissingIob()
    {
        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: null, hasProfile: true);

        bwp.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("Missing IOB property");
        bwp.TryGetProperty("iob", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Bwp_WithAReadingFifteenMinutesOld_IsStillCurrent()
    {
        var bwp = await BwpAsync(readingAgeMinutes: 15, iob: 0, hasProfile: true);

        bwp.TryGetProperty("errors", out _).Should().BeFalse();
        bwp.GetProperty("displayLine").GetString().Should().Be("BWP: 0U");
    }

    [Fact]
    public async Task Bwp_WithSensitivityAndTargetSchedulesButNoTherapySettings_EstimatesFromThem()
    {
        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 0, hasProfile: false, sensitivity: 100, hasTargets: true);

        bwp.TryGetProperty("errors", out _).Should().BeFalse();
        bwp.GetProperty("outcome").GetDouble().Should().Be(120);
    }

    [Theory]
    [InlineData(100.0, false)]
    [InlineData(null, true)]
    public async Task Bwp_WithOnlyOneKindOfScheduleAndNoTherapySettings_StillHasAProfile(double? sensitivity, bool hasTargets)
    {
        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 0, hasProfile: false, sensitivity: sensitivity, hasTargets: hasTargets);

        bwp.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().NotContain("Missing need a treatment profile");
    }

    [Fact]
    public async Task Bwp_WithoutAProfile_ReportsTheMissingProfile()
    {
        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 0, hasProfile: false, sensitivity: null, hasTargets: false);

        bwp.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("Missing need a treatment profile");
    }

    [Fact]
    public async Task Bwp_WithNoReading_LeavesOutTheScaledReading()
    {
        var bwp = await BwpAsync(readingAgeMinutes: null, iob: 0, hasProfile: true);

        bwp.TryGetProperty("scaledSGV", out _).Should().BeFalse();
        bwp.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("Data isn't current");
    }

    [Fact]
    public async Task Bwp_InRange_MatchesNightscoutsShape()
    {
        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 0, hasProfile: true);

        bwp.GetProperty("effect").GetDouble().Should().Be(0);
        bwp.GetProperty("outcome").GetDouble().Should().Be(120);
        bwp.GetProperty("bolusEstimate").GetDouble().Should().Be(0);
        bwp.GetProperty("iob").GetDouble().Should().Be(0);
        bwp.GetProperty("belowLowTarget").GetBoolean().Should().BeFalse();
        bwp.GetProperty("bolusEstimateDisplay").GetString().Should().Be("0");
        bwp.GetProperty("outcomeDisplay").ValueKind.Should().Be(JsonValueKind.Number);
        bwp.GetProperty("outcomeDisplay").GetDouble().Should().Be(120);
        bwp.GetProperty("displayIOB").GetString().Should().Be("0");
        bwp.GetProperty("effectDisplay").GetDouble().Should().Be(0);
        bwp.TryGetProperty("aimTarget", out _).Should().BeFalse();
        bwp.TryGetProperty("tempBasalAdjustment", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Bwp_WithIobBelowTheLowTarget_SuggestsLessInsulinAgainstTheScheduledBasal()
    {
        // 120 - 3.9 * 100 = -270, which is 370 below the low target of 100.
        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 3.9, hasProfile: true);

        bwp.GetProperty("effect").GetDouble().Should().BeApproximately(390, 1e-9);
        bwp.GetProperty("outcome").GetDouble().Should().BeApproximately(-270, 1e-9);
        bwp.GetProperty("bolusEstimate").GetDouble().Should().BeApproximately(-3.7, 1e-9);
        bwp.GetProperty("aimTarget").GetDouble().Should().Be(100);
        bwp.GetProperty("aimTargetString").GetString().Should().Be("below low");
        bwp.GetProperty("bolusEstimateDisplay").GetString().Should().Be("-3.70");
        bwp.GetProperty("displayLine").GetString().Should().Be("BWP: -3.70U");
        bwp.GetProperty("displayIOB").GetString().Should().Be("3.90");
        bwp.GetProperty("outcomeDisplay").GetDouble().Should().Be(-270);
        var adjustment = bwp.GetProperty("tempBasalAdjustment");
        adjustment.GetProperty("thirtymin").GetInt32().Should().Be(-640, "the profile's scheduled basal is 1 U/h");
        adjustment.GetProperty("onehour").GetInt32().Should().Be(-270);
    }

    private void SiteInMmol() =>
        _glucoseUnits.Setup(u => u.UsesMmolAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

    [Fact]
    public async Task OnAMmolSite_EveryGlucoseWithoutAUnitInItsNameIsInMmol()
    {
        SiteInMmol();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var root = await GetAllAsJsonAsync(new DData
        {
            Sgvs =
            [
                new() { Type = "sgv", Mills = now, Mgdl = 150, Noise = 1, Scaled = 150 },
                new() { Type = "sgv", Mills = now - 5 * 60 * 1000, Mgdl = 147 },
            ],
        });

        var bgnow = root.GetProperty("bgnow");
        bgnow.GetProperty("sgvs")[0].GetProperty("scaled").GetString().Should().Be("8.3");
        bgnow.GetProperty("scaled").GetDouble().Should().Be(8.3);
        bgnow.GetProperty("displayLine").GetString().Should().Be("BG Now: 8.3 mmol/L");
        bgnow.GetProperty("mean").GetDouble().Should().Be(150);
        root.GetProperty("buckets")[1].GetProperty("sgvs")[0].GetProperty("scaled").GetString().Should().Be("8.2");
        var delta = root.GetProperty("delta");
        delta.GetProperty("display").GetString().Should().Be("+0.1");
        delta.GetProperty("scaled").GetDouble().Should().Be(0.1);
        delta.GetProperty("mgdl").GetDouble().Should().Be(3);
        delta.GetProperty("mean5MinsAgo").GetDouble().Should().Be(147);
        delta.GetProperty("previous").GetProperty("sgvs")[0].GetProperty("scaled").GetString().Should().Be("8.2");
        root.GetProperty("rawbg").GetProperty("displayLine").GetString().Should().Be("Raw BG: 8.3 mmol/L");
        root.GetProperty("rawbg").GetProperty("mgdl").GetDouble().Should().Be(150);
    }

    /// <summary>120 is 6.7 mmol/L, a sensitivity of 99 is 5.5 and a low target of 100 is 5.5. The insulin is that of a mg/dL site.</summary>
    [Fact]
    public async Task Bwp_OnAMmolSite_HasItsGlucoseInMmolAndTheSameInsulin()
    {
        SiteInMmol();

        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 3.9, hasProfile: true, sensitivity: 99);

        bwp.GetProperty("scaledSGV").GetDouble().Should().Be(6.7);
        bwp.GetProperty("effect").GetDouble().Should().BeApproximately(3.9 * 5.5, 1e-9);
        bwp.GetProperty("outcome").GetDouble().Should().BeApproximately(6.7 - 3.9 * 5.5, 1e-9);
        bwp.GetProperty("effectDisplay").GetDouble().Should().Be(21.5);
        bwp.GetProperty("outcomeDisplay").GetDouble().Should().Be(-14.7);
        bwp.GetProperty("aimTarget").GetDouble().Should().Be(5.5);
        bwp.GetProperty("bolusEstimateDisplay").GetString().Should().Be("-3.70");
    }

    /// <summary>1.5 mmol/L under a switch at 130% is 1.1538, which Nightscout does not round: 10 U take 11.5 off 15.0.</summary>
    [Fact]
    public async Task Bwp_OnAMmolSiteUnderAPercentageSwitch_DoesNotRoundTheSensitivity()
    {
        SiteInMmol();

        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 10, hasProfile: true, mgdl: 270, sensitivity: 27 * 100.0 / 130, lowTarget: 72);

        bwp.GetProperty("effectDisplay").GetDouble().Should().Be(11.5);
        bwp.GetProperty("outcomeDisplay").GetDouble().Should().Be(3.5);
    }

    [Fact]
    public async Task ThePropertiesWithoutAGlucose_DoNotReadTheUnits()
    {
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        await _service.GetPropertiesAsync(["iob", "cob"], CancellationToken.None);
        _glucoseUnits.VerifyNoOtherCalls();
        await _service.GetPropertiesAsync(["delta"], CancellationToken.None);
        _glucoseUnits.Verify(u => u.UsesMmolAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Bwp_OnAMmolSiteWithAnError_KeepsTheZeroOutcome()
    {
        SiteInMmol();

        var bwp = await BwpAsync(readingAgeMinutes: 16, iob: 0, hasProfile: true);

        bwp.GetProperty("scaledSGV").GetDouble().Should().Be(6.7);
        bwp.GetProperty("effect").GetDouble().Should().Be(0);
        bwp.GetProperty("outcome").GetDouble().Should().Be(0);
    }

    [Fact]
    public async Task Bwp_WithATempBasalRunning_AdjustsAPercentageOfTheScheduledBasalNotTheTempRate()
    {
        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 3.9, hasProfile: true, tempBasalRate: 0.2);

        var adjustment = bwp.GetProperty("tempBasalAdjustment");
        adjustment.GetProperty("thirtymin").GetInt32().Should().Be(-640);
        adjustment.GetProperty("onehour").GetInt32().Should().Be(-270);
    }

    [Fact]
    public async Task Bwp_FloorsTheInsulinDisplayToTheHundredth()
    {
        // 100 - 0.0611 * 100 = 93.89, which is 6.11 below the low target: an estimate of -0.0611.
        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 0.0611, hasProfile: true, mgdl: 100);

        bwp.GetProperty("bolusEstimateDisplay").GetString().Should().Be("-0.07");
        bwp.GetProperty("displayIOB").GetString().Should().Be("0.06");
    }

    [Fact]
    public async Task Bwp_IsNotBuiltForOtherProperties()
    {
        _therapySettings.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        await _service.GetPropertiesAsync(["iob"], CancellationToken.None);

        _therapySettings.Verify(t => t.HasDataAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PumpLoopAndOpenaps_AreNotBuiltForOtherProperties()
    {
        var ddata = CreateTestDData();
        ddata.DeviceStatus =
        [
            new DeviceStatus
            {
                Device = "openaps://rig",
                Mills = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds(),
                Pump = new PumpStatus { Reservoir = 100 },
            },
        ];
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);
        var openAps = new Mock<IOpenApsService>();
        var service = new PropertiesService(
            _mockDDataService.Object,
            _mockLogger.Object,
            TestIobCobReader.Empty(),
            Mock.Of<IAr2Service>(),
            _mockDeviceAgeService.Object,
            _therapySettings.Object,
            _carbRatio.Object,
            _sensitivity.Object,
            _cobCalculator.Object,
            _basalRates.Object,
            new BolusWizardPreviewReader(_therapySettings.Object, _sensitivity.Object, _targetRange.Object, new BolusWizardService()),
            openAps.Object,
            _statusExtras.Object,
            _glucoseUnits.Object,
            TimeProvider.System,
            Options.Create(new DbSizeOptions())
        );

        var others = await service.GetPropertiesAsync(["iob", "cob"], CancellationToken.None);
        var pump = await service.GetPropertiesAsync(["pump"], CancellationToken.None);

        others.Keys.Should().NotContain(["pump", "loop", "openaps"]);
        openAps.Verify(
            o => o.FindOfflineMarker(It.IsAny<IEnumerable<Treatment>>(), It.IsAny<DateTime>()),
            Times.Once);
        pump.Keys.Should().Equal("pump");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Bwp_WhenTheProfileDoesNotGiveSensitivityOrTargets_ReportsTheMissingFieldsAndNoEstimate(
        bool hasSensitivity, bool hasTargets)
    {
        var bwp = await BwpAsync(
            readingAgeMinutes: 0, iob: 3.9, hasProfile: true,
            sensitivity: hasSensitivity ? 100 : null,
            hasTargets: hasTargets);

        bwp.GetProperty("errors").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("Missing sens, target_high, or target_low treatment profile fields");
        bwp.GetProperty("bolusEstimate").GetDouble().Should().Be(0);
        bwp.TryGetProperty("displayLine", out _).Should().BeFalse();
        bwp.TryGetProperty("tempBasalAdjustment", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Bwp_WhenTheProfileGivesSensitivityAndTargets_EstimatesFromThem()
    {
        // 200 - 0.5 * 40 = 180, which is 30 above the high target of 150, so 30 / 40 = 0.75U.
        var bwp = await BwpAsync(
            readingAgeMinutes: 0, iob: 0.5, hasProfile: true, mgdl: 200,
            sensitivity: 40, lowTarget: 90, highTarget: 150);

        bwp.TryGetProperty("errors", out _).Should().BeFalse();
        bwp.GetProperty("bolusEstimate").GetDouble().Should().Be(0.75);
        bwp.GetProperty("aimTarget").GetDouble().Should().Be(150);
        bwp.GetProperty("displayLine").GetString().Should().Be("BWP: 0.75U");
    }

    private async Task<JsonElement> BwpAsync(
        int? readingAgeMinutes,
        double? iob,
        bool hasProfile,
        double mgdl = 120,
        double? sensitivity = 100,
        bool hasTargets = true,
        double lowTarget = 100,
        double highTarget = 180,
        double? tempBasalRate = null)
    {
        var now = DateTimeOffset.UtcNow;
        var ddata = CreateTestDData();
        if (tempBasalRate is { } rate)
            ddata.Treatments =
            [
                new Treatment
                {
                    EventType = "Temp Basal",
                    Mills = now.AddMinutes(-5).ToUnixTimeMilliseconds(),
                    Duration = 30,
                    Absolute = rate,
                },
            ];
        ddata.Sgvs = readingAgeMinutes is { } age
            ? [new Entry { Type = "sgv", Mgdl = mgdl, Mills = now.AddMinutes(-age).ToUnixTimeMilliseconds() }]
            : [];
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);
        _therapySettings.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hasProfile);
        _sensitivity
            .Setup(r => r.FindSensitivityAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sensitivity);
        _targetRange
            .Setup(r => r.FindBGTargetRangeAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasTargets ? (lowTarget, highTarget) : null);
        var reader = new Mock<IIobCobReader>();
        reader
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(new IobResult { Iob = iob }, new CobResult(), new IobCobInputs([], [], [], PumpSuspensions.None)));
        var service = new PropertiesService(
            _mockDDataService.Object,
            _mockLogger.Object,
            reader.Object,
            Mock.Of<IAr2Service>(),
            _mockDeviceAgeService.Object,
            _therapySettings.Object,
            _carbRatio.Object,
            _sensitivity.Object,
            _cobCalculator.Object,
            _basalRates.Object,
            new BolusWizardPreviewReader(_therapySettings.Object, _sensitivity.Object, _targetRange.Object, new BolusWizardService()),
            new OpenApsService(),
            _statusExtras.Object,
            _glucoseUnits.Object,
            new FakeTimeProvider(now),
            Options.Create(new DbSizeOptions())
        );

        return SerializeProperty(await service.GetPropertiesAsync(["bwp"], CancellationToken.None), "bwp");
    }

    private static JsonElement SerializeProperty(Dictionary<string, object> properties, string name)
    {
        var json = JsonSerializer.Serialize(properties, NightscoutJsonOptions.Create());
        return JsonDocument.Parse(json).RootElement.GetProperty(name).Clone();
    }

    [Fact]
    public async Task GetPropertiesAsync_WithoutAgeNames_SkipsDeviceAgeLookups()
    {
        // Clients poll single properties (e.g. /api/v2/properties/iob); those requests
        // shouldn't pay for the device-age queries.
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        await _service.GetPropertiesAsync(new[] { "iob" }, CancellationToken.None);

        _mockDeviceAgeService.Verify(
            x => x.GetCannulaAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        await _service.GetPropertiesAsync(new[] { "cage" }, CancellationToken.None);

        _mockDeviceAgeService.Verify(
            x => x.GetCannulaAgeAsync(It.IsAny<DeviceAgePreferences>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_EmitsPerDeviceUploaderBatteries()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            // Two reports from the same phone, listed newest first.
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                Uploader = new UploaderStatus { Battery = 90, IsCharging = false },
            },
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now,
                Uploader = new UploaderStatus { Battery = 85, IsCharging = true, BatteryVoltage = 4.1 },
            },
            new DeviceStatus
            {
                Device = "phone-b",
                Mills = now - 30_000,
                Uploader = new UploaderStatus { Battery = 40, IsCharging = false },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        var devices = JsonSerializer.SerializeToElement(upbat["devices"]);

        devices.EnumerateObject().Select(d => d.Name).Should().BeEquivalentTo("phone-a", "phone-b");
        var phone = devices.GetProperty("phone-a");
        phone.GetProperty("uri").GetString().Should().Be("phone-a");
        phone.GetProperty("statuses").EnumerateArray()
            .Select(s => s.GetProperty("mills").GetInt64()).Should().Equal(now, now - 60_000);
        var min = phone.GetProperty("min");
        min.GetProperty("value").GetDouble().Should().Be(85);
        min.GetProperty("voltage").GetDouble().Should().Be(4.1);
        min.GetProperty("voltageDisplay").GetString().Should().Be("4.100v");
    }

    [Fact]
    public async Task GetAllPropertiesAsync_EmitsUpbat_WhenNewestStatusHasNoUploaderBattery()
    {
        // AID systems interleave pump-only device statuses; the newest record often has
        // no uploader battery, which must not suppress the whole property.
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                Uploader = new UploaderStatus { Battery = 72 },
            },
            new DeviceStatus
            {
                Device = "pump",
                Mills = now,
                Pump = new PumpStatus { Reservoir = 120 },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        Assert.Equal(75, upbat["level"]);
        Assert.Equal("72%", upbat["display"]);

        Assert.IsType<Dictionary<string, object>>(upbat["devices"]).Keys.Should().Equal("phone-a");
    }

    [Theory]
    [InlineData(95, 100)]
    [InlineData(94, 75)]
    [InlineData(80, 75)]
    [InlineData(55, 75)]
    [InlineData(54, 50)]
    [InlineData(30, 50)]
    [InlineData(29, 25)]
    public async Task GetAllPropertiesAsync_UpbatLevel_IsBucketedLikeNightscout(int battery, int expectedLevel)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                Uploader = new UploaderStatus { Battery = battery },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        Assert.Equal(expectedLevel, upbat["level"]);
        Assert.Equal($"{battery}%", upbat["display"]);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_UpbatLevel_IsWeakestRecentUploaderNotNewest()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            new DeviceStatus
            {
                Device = "openaps://TestPump",
                Mills = now - 5 * 60_000,
                Uploader = new UploaderStatus { Battery = 80 },
            },
            new DeviceStatus
            {
                Device = "loop://TestLoop",
                Mills = now - 10 * 60_000,
                Uploader = new UploaderStatus { Battery = 40 },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        Assert.Equal(50, upbat["level"]);
        Assert.Equal("40%", upbat["display"]);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_UpbatLevel_IgnoresDeviceReadingsOlderThanTenMinutesBeforeItsNewest()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 25 * 60_000,
                Uploader = new UploaderStatus { Battery = 20 },
            },
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                Uploader = new UploaderStatus { Battery = 90 },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        Assert.Equal(75, upbat["level"]);
        Assert.Equal("90%", upbat["display"]);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_UpbatLevel_IsWeakestOfEachDevicesRecentLowest()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            // phone-a recovered: its 10% reading is stale relative to its own newest.
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 20 * 60_000,
                Uploader = new UploaderStatus { Battery = 10 },
            },
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                Uploader = new UploaderStatus { Battery = 85 },
            },
            new DeviceStatus
            {
                Device = "phone-b",
                Mills = now - 2 * 60_000,
                Uploader = new UploaderStatus { Battery = 60 },
            },
            new DeviceStatus
            {
                Device = "phone-b",
                Mills = now - 4 * 60_000,
                Uploader = new UploaderStatus { Battery = 45 },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        Assert.Equal(50, upbat["level"]);
        Assert.Equal("45%", upbat["display"]);
    }

    [Theory]
    [InlineData(31, "current", null)]
    [InlineData(30, "warn", 1)]
    [InlineData(21, "warn", 1)]
    [InlineData(20, "urgent", 2)]
    [InlineData(1, "urgent", 2)]
    [InlineData(0, "current", null)]
    public async Task GetAllPropertiesAsync_UpbatStatus_IsTheClassOfTheWeakestUploader(
        int battery, string status, int? notification)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus =
        [
            new() { Id = "0123456789abcdef01234567", Device = "openaps://rig", Mills = now - 60_000, Uploader = new() { Battery = battery } },
            new() { Id = "b", Device = "", Mills = now - 60_000, Uploader = new() { Battery = 90 } },
            new() { Id = "c", Device = "old", Mills = now - 31 * 60_000, Uploader = new() { Battery = 1 } },
        ];
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var upbat = JsonSerializer.SerializeToElement(
            (await _service.GetAllPropertiesAsync(CancellationToken.None))["upbat"]);

        upbat.GetProperty("status").GetString().Should().Be(status);
        var min = upbat.GetProperty("min");
        min.GetProperty("battery").GetInt32().Should().Be(battery);
        (min.TryGetProperty("notification", out var level) ? level.GetInt32() : (int?)null).Should().Be(notification);
        var devices = upbat.GetProperty("devices");
        devices.EnumerateObject().Select(d => d.Name).Should().BeEquivalentTo("openaps://rig", "uploader");
        devices.GetProperty("openaps://rig").GetProperty("name").GetString().Should().Be("rig");
        devices.GetProperty("openaps://rig").GetProperty("statuses")[0].GetProperty("_id").GetString().Should().Be("0123456789abcdef01234567");
    }

    [Fact]
    public async Task GetAllPropertiesAsync_UpbatOmitsLevel_ForZeroPercentWithNoVoltage()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                Uploader = new UploaderStatus { Battery = 0 },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        Assert.False(upbat.ContainsKey("level"));
        Assert.False(upbat.ContainsKey("display"));
        Assert.False(upbat.ContainsKey("displayLine"));
    }

    [Theory]
    [InlineData(3.7, 25)]
    [InlineData(3700.0, 25)]
    [InlineData(0.0, null)]
    public async Task GetAllPropertiesAsync_UpbatLevel_ForZeroPercentFollowsVoltage(double voltage, int? expectedLevel)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                Uploader = new UploaderStatus { Battery = 0, BatteryVoltage = voltage },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        if (expectedLevel is { } level)
            Assert.Equal(level, upbat["level"]);
        else
            Assert.False(upbat.ContainsKey("level"));
    }

    [Theory]
    [InlineData(3.7, "3.700v")]
    [InlineData(3700.0, "3.700v")]
    public async Task GetAllPropertiesAsync_UpbatDisplay_ForZeroPercentWithVoltageIsTheVoltage(double voltage, string expected)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                Uploader = new UploaderStatus { Battery = 0, BatteryVoltage = voltage },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        Assert.Equal(expected, upbat["display"]);
        Assert.Equal($"Battery: {expected}", upbat["displayLine"]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, null)]
    [InlineData(true, false)]
    public async Task GetAllPropertiesAsync_ACharger_IsShownOnUpbatAndOnThePumpsUploader(bool? topLevel, bool? ofUploader)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus =
        [
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                IsCharging = topLevel,
                Uploader = new UploaderStatus { Battery = 64, IsCharging = ofUploader },
                Pump = new PumpStatus { Reservoir = 50 },
            },
        ];
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        Assert.Equal("64%⚡", Assert.IsType<Dictionary<string, object>>(result["upbat"])["display"]);
        Assert.Equal("64%⚡", (string?)Assert.IsType<JsonObject>(result["pump"])["uploader"]!["display"]);
    }

    [Fact]
    public async Task GetPropertiesAsync_Bage_AsksForDaysAndHours()
    {
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDData());

        await _service.GetPropertiesAsync(["bage"], CancellationToken.None);

        _mockDeviceAgeService.Verify(x => x.GetBatteryAgeAsync(
            It.Is<DeviceAgePreferences>(p => p.Display == "days"), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task GetAllPropertiesAsync_UpbatDisplay_ForNonZeroPercentWithVoltageStaysPercent()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 60_000,
                Uploader = new UploaderStatus { Battery = 5, BatteryVoltage = 3.7 },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        Assert.Equal("5%", upbat["display"]);
        Assert.Equal("Battery: 5%", upbat["displayLine"]);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_UpbatIsUnknown_WhenNoUploaderStatusWithinThirtyMinutes()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ddata = CreateTestDData();
        ddata.DeviceStatus = new List<DeviceStatus>
        {
            new DeviceStatus
            {
                Device = "phone-a",
                Mills = now - 31 * 60_000,
                Uploader = new UploaderStatus { Battery = 80 },
            },
        };

        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var upbat = Assert.IsType<Dictionary<string, object>>(result["upbat"]);
        Assert.Equal("?%", upbat["display"]);
        Assert.Empty(Assert.IsType<Dictionary<string, object>>(upbat["devices"]));
        Assert.False(upbat.ContainsKey("level"));
    }

    [Fact]
    public void ApplySecurityFiltering_RemovesSecureProperties()
    {
        // Arrange
        var properties = new Dictionary<string, object>
        {
            ["userName"] = "testuser",
            ["password"] = "secret",
            ["bgnow"] = new { mgdl = 120 },
            ["apnsKey"] = "secretkey",
        };

        // Act
        var result = _service.ApplySecurityFiltering(properties);

        // Assert
        Assert.False(result.ContainsKey("userName"));
        Assert.False(result.ContainsKey("password"));
        Assert.False(result.ContainsKey("apnsKey"));
        Assert.True(result.ContainsKey("bgnow"));
    }

    [Fact]
    public async Task GetAllPropertiesAsync_WithEmptyDData_ReturnsEmptyResult()
    {
        // Arrange
        var emptyDData = new DData();
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyDData);

        // Act
        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        // Should still have runtime state even with empty data
        Assert.True(result.ContainsKey("runtimestate"));
    }

    private async Task<JsonElement> GetAllAsJsonAsync(DData ddata)
    {
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        return JsonDocument.Parse(JsonSerializer.Serialize(result, NightscoutJsonOptions.Create())).RootElement.Clone();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_WithNoReadings_SendsFourEmptyBucketsWithNoWindow()
    {
        var root = await GetAllAsJsonAsync(new DData());

        Assert.Empty(root.GetProperty("bgnow").EnumerateObject());
        var buckets = root.GetProperty("buckets").EnumerateArray().ToList();
        Assert.Equal([0, 1, 2, 3], buckets.Select(b => b.GetProperty("index").GetInt32()));
        Assert.All(buckets, bucket =>
        {
            Assert.Equal(JsonValueKind.Null, bucket.GetProperty("fromMills").ValueKind);
            Assert.Equal(JsonValueKind.Null, bucket.GetProperty("toMills").ValueKind);
            Assert.True(bucket.GetProperty("isEmpty").GetBoolean());
            Assert.Equal(0, bucket.GetProperty("sgvs").GetArrayLength());
        });
        Assert.Equal("loaded", root.GetProperty("runtimestate").GetProperty("state").GetString());
    }

    [Fact]
    public async Task GetAllPropertiesAsync_BucketsHoldEachFiveMinuteWindowNewestFirst()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var five = 5 * 60 * 1000;
        var root = await GetAllAsJsonAsync(new DData
        {
            Sgvs =
            [
                new() { Type = "sgv", Mills = now, Mgdl = 120, Direction = "Flat" },
                new() { Type = "sgv", Mills = now - five, Mgdl = 110 },
                new() { Type = "sgv", Mills = now - 2 * five, Mgdl = 100 },
            ],
        });

        var buckets = root.GetProperty("buckets").EnumerateArray().ToList();
        Assert.Equal(4, buckets.Count);
        Assert.Equal([120d, 110d, 100d], buckets.Take(3).Select(b => b.GetProperty("mean").GetDouble()));
        Assert.Equal(now - five / 2, buckets[0].GetProperty("fromMills").GetInt64());
        Assert.Equal(buckets[0].GetProperty("fromMills").GetInt64() + five, buckets[0].GetProperty("toMills").GetInt64());
        Assert.Equal(buckets[1].GetProperty("toMills").GetInt64(), buckets[0].GetProperty("fromMills").GetInt64());
        Assert.True(buckets[3].GetProperty("isEmpty").GetBoolean());
        Assert.False(buckets[0].TryGetProperty("isEmpty", out _));
        Assert.Equal(120, buckets[0].GetProperty("sgvs")[0].GetProperty("scaled").GetDouble());
        Assert.Equal(110, root.GetProperty("delta").GetProperty("previous").GetProperty("sgvs")[0].GetProperty("scaled").GetDouble());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("direction").GetProperty("display").ValueKind);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_WithBasalProfile_ReturnsBasalProperties()
    {
        // Arrange
        var testDData = CreateTestDDataWithBasalProfile();
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        // Act
        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("basal"));

        var basal = result["basal"] as Dictionary<string, object>;
        Assert.NotNull(basal);
        Assert.True(basal.ContainsKey("display"));
        Assert.True(basal.ContainsKey("current"));

        var display = basal["display"] as string;
        Assert.NotNull(display);
        Assert.EndsWith("U", display); // Should end with 'U' for units

        var current = basal["current"] as Dictionary<string, object>;
        Assert.NotNull(current);
        Assert.True(current.ContainsKey("basal"));
        Assert.True(current.ContainsKey("totalbasal"));
    }

    [Fact]
    public async Task GetPropertiesAsync_WithoutBasalRequested_DoesNotReadTheBasalRate()
    {
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDDataWithBasalProfile());

        await _service.GetPropertiesAsync(new[] { "iob" }, CancellationToken.None);

        _basalRates.Verify(
            x => x.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Basal_FollowsAProfileSwitchToAnotherStore()
    {
        var now = new DateTimeOffset(2026, 1, 15, 3, 0, 0, TimeSpan.Zero);
        var schedules = new Mock<IBasalScheduleRepository>();
        schedules
            .Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([StoreSchedule("Default", 1.0)]);
        schedules
            .Setup(r => r.GetByProfileNameAsync("Weekend", It.IsAny<CancellationToken>()))
            .ReturnsAsync([StoreSchedule("Weekend", 2.4)]);
        var active = ActiveProfileResolverMock.WithDefault();
        active.SetupActive("Weekend");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new PropertiesService(
            _mockDDataService.Object,
            _mockLogger.Object,
            TestIobCobReader.Empty(),
            Mock.Of<IAr2Service>(),
            _mockDeviceAgeService.Object,
            _therapySettings.Object,
            _carbRatio.Object,
            _sensitivity.Object,
            _cobCalculator.Object,
            new BasalRateResolver(
                schedules.Object,
                Mock.Of<ITherapySettingsRepository>(),
                Mock.Of<IPatientRecordRepository>(),
                active.Object,
                new ProfileVersionCache(TestTenantCache.Create(cache)),
                NullLogger<BasalRateResolver>.Instance),
            new BolusWizardPreviewReader(_therapySettings.Object, _sensitivity.Object, _targetRange.Object, new BolusWizardService()),
            new OpenApsService(),
            _statusExtras.Object,
            _glucoseUnits.Object,
            new FakeTimeProvider(now),
            Options.Create(new DbSizeOptions()));
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDDataWithBasalProfile([new() { Time = "00:00", Value = 1.0 }]));

        var result = await service.GetPropertiesAsync(["basal"], CancellationToken.None);

        var current = (Dictionary<string, object>)((Dictionary<string, object>)result["basal"])["current"];
        Convert.ToDouble(current["basal"]).Should().Be(2.4);
    }

    private static BasalSchedule StoreSchedule(string profileName, double rate) => new()
    {
        Id = Guid.NewGuid(),
        ProfileName = profileName,
        Entries = [new ScheduleEntry { TimeAsSeconds = 0, Value = rate }],
    };

    [Fact]
    public async Task Bwp_TempBasalAdjustmentIsAPercentageOfTheBasalTheActiveProfileReads()
    {
        _basalRates
            .Setup(r => r.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(2.0);

        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 3.9, hasProfile: true);

        var adjustment = bwp.GetProperty("tempBasalAdjustment");
        adjustment.GetProperty("thirtymin").GetInt32().Should().Be(-270);
        adjustment.GetProperty("onehour").GetInt32().Should().Be(-85);
    }

    [Fact]
    public async Task Basal_AScheduledBasalOfZero_IsNotOffered()
    {
        _basalRates
            .Setup(r => r.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.0);
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDDataWithBasalProfile([new() { Time = "00:00", Value = 1.0 }]));

        var result = await _service.GetPropertiesAsync(["basal"], CancellationToken.None);

        result.Should().NotContainKey("basal");
    }

    [Fact]
    public async Task Bwp_AScheduledBasalOfZero_OffersNoTempBasalAdjustment()
    {
        _basalRates
            .Setup(r => r.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0.0);

        var bwp = await BwpAsync(readingAgeMinutes: 0, iob: 3.9, hasProfile: true);

        bwp.TryGetProperty("tempBasalAdjustment", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAllPropertiesAsync_WithTempBasal_ReturnsBasalPropertiesWithTempMarker()
    {
        // Arrange
        var testDData = CreateTestDDataWithTempBasal();
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        // Act
        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(result);

        // Check if we have any properties at all
        Assert.True(result.Count > 0, "No properties returned at all");

        // Debug - let's see what we actually got
        foreach (var kvp in result)
        {
            System.Diagnostics.Debug.WriteLine($"Key: {kvp.Key}, Value: {kvp.Value}");
        }

        Assert.True(
            result.ContainsKey("basal"),
            $"Expected 'basal' key but got keys: {string.Join(", ", result.Keys)}"
        );

        var basal = result["basal"] as Dictionary<string, object>;
        Assert.NotNull(basal);

        var display = basal["display"] as string;
        Assert.NotNull(display);
        Assert.StartsWith("T: ", display); // Should start with 'T: ' for temp basal

        var current = basal["current"] as Dictionary<string, object>;
        Assert.NotNull(current);
        Assert.NotNull(current["treatment"]); // Should have treatment

        // Total basal should be different from base basal due to temp adjustment
        var totalBasal = Convert.ToDouble(current["totalbasal"]);
        var baseBasal = Convert.ToDouble(current["basal"]);
        Assert.NotEqual(baseBasal, totalBasal);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_WithComboBolus_ReturnsBasalPropertiesWithComboMarker()
    {
        // Arrange
        var testDData = CreateTestDDataWithComboBolus();
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        // Act
        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("basal"));

        var basal = result["basal"] as Dictionary<string, object>;
        Assert.NotNull(basal);

        var display = basal["display"] as string;
        Assert.NotNull(display);
        Assert.StartsWith("C: ", display); // Should start with 'C: ' for combo bolus

        var current = basal["current"] as Dictionary<string, object>;
        Assert.NotNull(current);
        Assert.NotNull(current["combobolustreatment"]); // Should have combo bolus treatment
    }

    [Fact]
    public async Task GetAllPropertiesAsync_WithTempBasalAndComboBolus_ReturnsBasalPropertiesWithBothMarkers()
    {
        // Arrange
        var testDData = CreateTestDDataWithTempBasalAndComboBolus();
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        // Act
        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("basal"));

        var basal = result["basal"] as Dictionary<string, object>;
        Assert.NotNull(basal);

        var display = basal["display"] as string;
        Assert.NotNull(display);
        Assert.StartsWith("TC: ", display); // Should start with 'TC: ' for both temp and combo

        var current = basal["current"] as Dictionary<string, object>;
        Assert.NotNull(current);
        Assert.NotNull(current["treatment"]); // Should have temp basal treatment
        Assert.NotNull(current["combobolustreatment"]); // Should have combo bolus treatment
    }

    /// <summary>Nightscout adds the <c>relative</c> a combo bolus was sent with, and works out none from its insulin.</summary>
    [Theory]
    [InlineData(null, 0)]
    [InlineData(0.8, 0.8)]
    public async Task GetAllPropertiesAsync_ComboBolus_AddsOnlyTheRelativeItWasSentWith(double? relative, double added)
    {
        var testDData = CreateTestDDataWithTempBasalAndComboBolus();
        testDData.Treatments.RemoveAll(t => t.EventType == "Temp Basal");
        var combo = testDData.Treatments.Single(t => t.EventType == "Combo Bolus");
        (combo.Insulin, combo.Duration, combo.Relative) = (4, 60, relative);
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var current = (Dictionary<string, object>)((Dictionary<string, object>)result["basal"])["current"];
        Convert.ToDouble(current["totalbasal"]).Should().BeApproximately(Convert.ToDouble(current["basal"]) + added, 1e-9);
    }

    [Theory]
    [InlineData(-50, 0.5)]
    [InlineData(50, 1.5)]
    [InlineData(150, 2.5)]
    public async Task GetAllPropertiesAsync_PercentTempBasal_ChangesScheduledBasalByPercent(
        double percent, double factor)
    {
        var testDData = CreateTestDDataWithActiveTempBasal(new Treatment { Percent = percent });
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var current = (Dictionary<string, object>)((Dictionary<string, object>)result["basal"])["current"];
        Convert.ToDouble(current["totalbasal"])
            .Should().BeApproximately(Convert.ToDouble(current["basal"]) * factor, 1e-9);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_AbsoluteBesidePercent_TakesAbsolute()
    {
        var testDData = CreateTestDDataWithActiveTempBasal(new Treatment { Percent = -50, Absolute = 2.0 });
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var current = (Dictionary<string, object>)((Dictionary<string, object>)result["basal"])["current"];
        Convert.ToDouble(current["totalbasal"]).Should().Be(2.0);
    }

    [Fact]
    public async Task GetAllPropertiesAsync_WithExpiredTempBasal_ReturnsBasalPropertiesWithoutTempMarker()
    {
        // Arrange
        var testDData = CreateTestDDataWithExpiredTempBasal();
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(testDData);

        // Act
        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        // Assert
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("basal"));

        var basal = result["basal"] as Dictionary<string, object>;
        Assert.NotNull(basal);

        var display = basal["display"] as string;
        Assert.NotNull(display);
        Assert.DoesNotContain("T: ", display); // Should not have temp marker for expired temp basal

        var current = basal["current"] as Dictionary<string, object>;
        Assert.NotNull(current);
        Assert.Null(current["treatment"]); // Should not have treatment for expired temp basal
    }

    [Fact]
    public async Task GetAllPropertiesAsync_WithNoTempBasal_TempBasalIsTheScheduledRate()
    {
        var rate = 9.0;
        _basalRates
            .Setup(r => r.GetBasalRateAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(rate);
        _mockDDataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateTestDDataWithBasalProfile([new() { Time = "00:00", Value = rate }]));

        var result = await _service.GetAllPropertiesAsync(CancellationToken.None);

        var current = (Dictionary<string, object>)((Dictionary<string, object>)result["basal"])["current"];
        Convert.ToDouble(current["tempbasal"]).Should().Be(rate);
        Convert.ToDouble(current["combobolusbasal"]).Should().Be(0);
    }

    private DData CreateTestDData()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        return new DData
        {
            LastUpdated = now,
            Sgvs = new List<Entry>
            {
                new Entry
                {
                    Type = "sgv",
                    Mgdl = 120,
                    Mills = now,
                    Direction = "Flat",
                    Scaled = 120,
                },
                new Entry
                {
                    Type = "sgv",
                    Mgdl = 118,
                    Mills = now - 5 * 60 * 1000, // 5 minutes ago
                    Direction = "Flat",
                    Scaled = 118,
                },
            },
            Treatments = new List<Treatment>
            {
                new Treatment
                {
                    EventType = "Meal Bolus",
                    Insulin = 2.5,
                    Carbs = 30,
                    Mills = now - 2 * 60 * 60 * 1000, // 2 hours ago
                },
            },
            DeviceStatus = new List<DeviceStatus>
            {
                new DeviceStatus
                {
                    Device = "uploader",
                    Mills = now,
                    Uploader = new UploaderStatus { Battery = 85 },
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                },
            },
            Profiles = new List<Profile>
            {
                new Profile
                {
                    DefaultProfile = "Default",
                    Mills = now,
                    Store = new Dictionary<string, ProfileData>
                    {
                        ["Default"] = new ProfileData
                        {
                            Basal = new List<TimeValue>
                            {
                                new TimeValue
                                {
                                    Time = "00:00",
                                    Value = 1.0,
                                    TimeAsSeconds = 0,
                                },
                            },
                        },
                    },
                },
            },
        };
    }

    private DData CreateTestDDataWithBasalProfile(List<TimeValue>? schedule = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var basalSchedule = schedule ?? new List<TimeValue>
        {
            new TimeValue
            {
                Time = "00:00",
                Value = 1.0,
                TimeAsSeconds = 0,
            },
            new TimeValue
            {
                Time = "06:00",
                Value = 1.2,
                TimeAsSeconds = 6 * 3600,
            },
            new TimeValue
            {
                Time = "12:00",
                Value = 0.8,
                TimeAsSeconds = 12 * 3600,
            },
            new TimeValue
            {
                Time = "18:00",
                Value = 1.1,
                TimeAsSeconds = 18 * 3600,
            },
        };

        return new DData
        {
            LastUpdated = now,
            Sgvs = new List<Entry>
            {
                new Entry
                {
                    Type = "sgv",
                    Mgdl = 120,
                    Mills = now,
                    Direction = "Flat",
                    Scaled = 120,
                },
            },
            Treatments = new List<Treatment>(),
            Profiles = new List<Profile>
            {
                new Profile
                {
                    DefaultProfile = "Default",
                    Mills = now,
                    Store = new Dictionary<string, ProfileData>
                    {
                        ["Default"] = new ProfileData
                        {
                            Basal = basalSchedule,
                            Dia = 4.0,
                            Units = "mg/dl",
                        },
                    },
                },
            },
        };
    }

    private DData CreateTestDDataWithTempBasal()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var basalData = CreateTestDDataWithBasalProfile();

        // Add active temp basal treatment (percentage-based)
        basalData.Treatments = new List<Treatment>
        {
            new Treatment
            {
                EventType = "Temp Basal",
                Percent = 150, // 150% of base rate
                Duration = 60, // 60 minutes
                Mills = now - 10 * 60 * 1000, // Started 10 minutes ago
                CreatedAt = DateTimeOffset
                    .FromUnixTimeMilliseconds(now - 10 * 60 * 1000)
                    .ToString("O"),
            },
        };

        return basalData;
    }

    private DData CreateTestDDataWithActiveTempBasal(Treatment tempBasal)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var basalData = CreateTestDDataWithBasalProfile();

        tempBasal.EventType = "Temp Basal";
        tempBasal.Duration = 60;
        tempBasal.Mills = now - 10 * 60 * 1000;
        basalData.Treatments = new List<Treatment> { tempBasal };

        return basalData;
    }

    private DData CreateTestDDataWithComboBolus()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var basalData = CreateTestDDataWithBasalProfile();

        // Add active combo bolus treatment
        basalData.Treatments = new List<Treatment>
        {
            new Treatment
            {
                EventType = "Combo Bolus",
                Relative = 0.5, // Additional 0.5 U/h basal
                Duration = 120, // 120 minutes
                Mills = now - 30 * 60 * 1000, // Started 30 minutes ago
                CreatedAt = DateTimeOffset
                    .FromUnixTimeMilliseconds(now - 30 * 60 * 1000)
                    .ToString("O"),
            },
        };

        return basalData;
    }

    private DData CreateTestDDataWithTempBasalAndComboBolus()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var basalData = CreateTestDDataWithBasalProfile();

        // Add both temp basal and combo bolus treatments
        basalData.Treatments = new List<Treatment>
        {
            new Treatment
            {
                EventType = "Temp Basal",
                Absolute = 1.5, // Absolute 1.5 U/h
                Duration = 90, // 90 minutes
                Mills = now - 15 * 60 * 1000, // Started 15 minutes ago
                CreatedAt = DateTimeOffset
                    .FromUnixTimeMilliseconds(now - 15 * 60 * 1000)
                    .ToString("O"),
            },
            new Treatment
            {
                EventType = "Combo Bolus",
                Relative = 0.3, // Additional 0.3 U/h basal
                Duration = 180, // 180 minutes
                Mills = now - 45 * 60 * 1000, // Started 45 minutes ago
                CreatedAt = DateTimeOffset
                    .FromUnixTimeMilliseconds(now - 45 * 60 * 1000)
                    .ToString("O"),
            },
        };

        return basalData;
    }

    private DData CreateTestDDataWithExpiredTempBasal()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var basalData = CreateTestDDataWithBasalProfile();

        // Add expired temp basal treatment
        basalData.Treatments = new List<Treatment>
        {
            new Treatment
            {
                EventType = "Temp Basal",
                Percent = 200, // 200% of base rate
                Duration = 30, // 30 minutes
                Mills = now - 60 * 60 * 1000, // Started 60 minutes ago (expired)
                CreatedAt = DateTimeOffset
                    .FromUnixTimeMilliseconds(now - 60 * 60 * 1000)
                    .ToString("O"),
            },
        };

        return basalData;
    }
}
