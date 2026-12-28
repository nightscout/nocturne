using Nocturne.API.Tests.Infrastructure;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.BolusWizard;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.API.Tests.Services.Glucose;

/// <summary>
/// Tests for AR2 forecasting with 1:1 legacy JavaScript compatibility
/// Based on legacy ar2.test.js test cases
/// </summary>
[Parity("ar2.test.js")]
public class Ar2Tests
{
    private readonly Mock<ILogger<Ar2Service>> _mockLogger;
    private readonly Ar2Service _ar2Service;

    public Ar2Tests()
    {
        _mockLogger = new Mock<ILogger<Ar2Service>>();
        _ar2Service = new Ar2Service(_mockLogger.Object);
    }

    [Fact]
    public async Task CalculateForecastAsync_ShouldReturnEmptyForecast_WhenCannotForecast()
    {
        // Arrange
        var ddata = new DData();
        var bgNowProperties = new Dictionary<string, object>(); // Missing required properties
        var deltaProperties = new Dictionary<string, object>();
        var settings = new Dictionary<string, object>();

        // Act
        var result = await _ar2Service.CalculateForecastAsync(
            ddata,
            bgNowProperties,
            deltaProperties,
            settings,
            CancellationToken.None
        );

        // Assert
        Assert.NotNull(result);
        Assert.NotNull(result.Forecast);
        Assert.Empty(result.Forecast.Predicted);
        Assert.Equal(0, result.Forecast.AvgLoss);
    }

    [Theory]
    [InlineData(35.9, false)]
    [InlineData(36.0, true)]
    public void CanForecast_FromTheLowestReadingNightscoutForecasts(double mean, bool expected) =>
        Assert.Equal(expected, _ar2Service.CanForecast(
            new Dictionary<string, object> { ["mean"] = mean },
            new Dictionary<string, object> { ["mean5MinsAgo"] = 100d }));

    [Fact]
    public async Task CalculateForecastAsync_AvgLoss_MatchesNightscoutForAKnownSeries()
    {
        var result = await _ar2Service.CalculateForecastAsync(
            new DData(),
            new Dictionary<string, object> { ["mean"] = 120d, ["mills"] = 1_795_013_482_087L },
            new Dictionary<string, object> { ["mean5MinsAgo"] = 118d },
            new Dictionary<string, object>(),
            CancellationToken.None
        );

        Assert.Equal([122, 123, 124, 125, 126, 126], result.Forecast!.Predicted.Select(p => p.Mgdl));
        Assert.Equal(0.0003163210880908826, result.Forecast.AvgLoss, 1e-12);
    }

    [Theory]
    [InlineData("mg/dl", 172, 168, "BG 15m: 177 mg/dl")]
    [InlineData("mmol", 172, 168, "BG 15m: 9.8 mmol/L")]
    public async Task TheDisplayLine_IsInTheUnitsOfTheSite(string units, double mean, double before, string line)
    {
        var result = await _ar2Service.CalculateForecastAsync(
            new DData(),
            new Dictionary<string, object> { ["mean"] = mean, ["mills"] = 1_795_013_482_087L },
            new Dictionary<string, object> { ["mean5MinsAgo"] = before },
            new Dictionary<string, object> { ["units"] = units },
            CancellationToken.None);

        Assert.Equal(line, result.DisplayLine);
    }

    [Fact]
    public async Task PropertiesForecast_FromTwoReadingsInRange_PredictsWithoutAlarm()
    {
        var ar2 = await GetAr2PropertyAsync(100, 105);

        Assert.Equal(6, ar2.GetProperty("forecast").GetProperty("predicted").GetArrayLength());
        Assert.StartsWith("BG 15m: ", ar2.GetProperty("displayLine").GetString());
        Assert.False(ar2.TryGetProperty("level", out _));
    }

    [Fact]
    public async Task PropertiesForecast_RisingAboveTarget_WarnsHighWithFifteenMinuteLine()
    {
        var ar2 = await GetAr2PropertyAsync(150, 170);

        Assert.Equal("BG 15m: 206 mg/dl", ar2.GetProperty("displayLine").GetString());
        Assert.Equal(1, ar2.GetProperty("level").GetInt32());
        Assert.Equal("high", ar2.GetProperty("eventName").GetString());
    }

    [Fact]
    public async Task PropertiesForecast_AtTheCeiling_ClampsPredictionsToBounds()
    {
        var ar2 = await GetAr2PropertyAsync(400, 400);

        var predicted = ar2.GetProperty("forecast").GetProperty("predicted").EnumerateArray().ToList();
        Assert.Equal(6, predicted.Count);
        Assert.All(predicted, p => Assert.InRange(p.GetProperty("mgdl").GetInt32(), 36, 400));
    }

    [Fact]
    public async Task PropertiesForecast_FromOneMinuteReadings_FollowsTheFiveMinuteTrend()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var readings = Enumerable
            .Range(0, 20)
            .Select(m => new Entry { Type = "sgv", Mills = now - m * 60 * 1000, Mgdl = 200 - 2 * m })
            .ToList();

        var ar2 = await GetAr2PropertyAsync(readings);

        // Buckets {200,198,196} and {194..186} give Curr = ln(198/140) and Prev = ln(190/140).
        var predicted = ar2
            .GetProperty("forecast")
            .GetProperty("predicted")
            .EnumerateArray()
            .Select(p => p.GetProperty("mgdl").GetInt32());
        Assert.Equal(new[] { 203, 207, 209, 210, 210, 209 }, predicted);
        Assert.Equal("BG 15m: 209 mg/dl", ar2.GetProperty("displayLine").GetString());
    }

    private Task<JsonElement> GetAr2PropertyAsync(double mgdlFiveMinutesAgo, double mgdlNow)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return GetAr2PropertyAsync(
            new List<Entry>
            {
                new() { Type = "sgv", Mills = now - 5 * 60 * 1000, Mgdl = mgdlFiveMinutesAgo },
                new() { Type = "sgv", Mills = now, Mgdl = mgdlNow },
            }
        );
    }

    private async Task<JsonElement> GetAr2PropertyAsync(List<Entry> sgvs)
    {
        var ddata = new DData { Sgvs = sgvs };

        var ddataService = new Mock<IDDataService>();
        ddataService
            .Setup(x => x.GetDDataAsync(It.IsAny<long>(), It.IsAny<DDataCollections>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ddata);

        var service = new PropertiesService(
            ddataService.Object,
            Mock.Of<ILogger<PropertiesService>>(),
            TestIobCobReader.Empty(),
            _ar2Service,
            Mock.Of<IDeviceAgeService>(),
            Mock.Of<ITherapySettingsResolver>(),
            Mock.Of<ICarbRatioResolver>(),
            Mock.Of<ISensitivityResolver>(),
            Mock.Of<ICobCalculator>(),
            Mock.Of<IBasalRateResolver>(),
            new BolusWizardPreviewReader(Mock.Of<ITherapySettingsResolver>(), Mock.Of<ISensitivityResolver>(), Mock.Of<ITargetRangeResolver>(), new BolusWizardService()),
            new OpenApsService(),
            Mock.Of<IDeviceStatusExtrasRepository>(), Mock.Of<ITenantGlucoseUnits>(),
            TimeProvider.System,
            Options.Create(new DbSizeOptions())
        );

        var properties = await service.GetPropertiesAsync(new[] { "bgnow", "delta", "ar2" });
        var json = JsonSerializer.Serialize(properties, NightscoutJsonOptions.Create());
        return JsonDocument.Parse(json).RootElement.GetProperty("ar2").Clone();
    }

    [Fact]
    public void CanForecast_ShouldReturnFalse_WhenBgNowMissing()
    {
        // Arrange
        var bgNowProperties = new Dictionary<string, object>(); // Missing mean
        var deltaProperties = new Dictionary<string, object> { ["mean5MinsAgo"] = 100.0 };

        // Act
        var result = _ar2Service.CanForecast(bgNowProperties, deltaProperties);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void CanForecast_ShouldReturnFalse_WhenDeltaMissing()
    {
        // Arrange
        var bgNowProperties = new Dictionary<string, object> { ["mean"] = 105.0 };
        var deltaProperties = new Dictionary<string, object>(); // Missing mean5MinsAgo

        // Act
        var result = _ar2Service.CanForecast(bgNowProperties, deltaProperties);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void CanForecast_ShouldReturnFalse_WhenBgTooLow()
    {
        // Arrange
        var bgNowProperties = new Dictionary<string, object>
        {
            ["mean"] = 35.0, // Below BG_MIN (36)
        };
        var deltaProperties = new Dictionary<string, object> { ["mean5MinsAgo"] = 30.0 };

        // Act
        var result = _ar2Service.CanForecast(bgNowProperties, deltaProperties);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void CanForecast_ShouldReturnTrue_WithValidData()
    {
        // Arrange
        var bgNowProperties = new Dictionary<string, object> { ["mean"] = 105.0 };
        var deltaProperties = new Dictionary<string, object> { ["mean5MinsAgo"] = 100.0 };

        // Act
        var result = _ar2Service.CanForecast(bgNowProperties, deltaProperties);

        // Assert
        Assert.True(result);
    }

    /// <summary>An average loss over 0.05 warns and over 0.1 is urgent.</summary>
    [Theory]
    [InlineData(230, 210, 2, "high")]
    [InlineData(75, 85, 1, "low")]
    [InlineData(65, 72, 2, "low")]
    public async Task AForecastFarFromTarget_NamesItsLevelAndItsDirection(double now, double fiveMinutesAgo, int level, string eventName)
    {
        var forecast = await ForecastAsync(now, fiveMinutesAgo, new Dictionary<string, object>());

        Assert.Equal(level, forecast.Level);
        Assert.Equal(eventName, forecast.EventName);
    }

    [Theory]
    [InlineData(230, 210, "alarmHigh")]
    [InlineData(65, 72, "alarmLow")]
    public async Task AnAlarmTurnedOff_NamesNoDirection(double now, double fiveMinutesAgo, string setting)
    {
        var forecast = await ForecastAsync(now, fiveMinutesAgo, new Dictionary<string, object> { [setting] = false });

        Assert.Null(forecast.EventName);
    }

    [Theory]
    [InlineData(212, null)]
    [InlineData(211, "high")]
    public async Task TheDirection_IsReadOffTheValueInTwentyMinutes(int targetTop, string? eventName)
    {
        // 170 after 150 gives 186, 198, 206 and 212.
        var forecast = await ForecastAsync(170, 150, new Dictionary<string, object> { ["bgTargetTop"] = targetTop });

        Assert.Equal(eventName, forecast.EventName);
    }

    [Fact]
    public async Task ThePredictedPoints_AreFiveMinutesApart_AfterTheReading()
    {
        var forecast = await ForecastAsync(120, 118, new Dictionary<string, object>());

        Assert.Equal(Enumerable.Range(1, 6).Select(i => Reading + i * 300_000L + 2000), forecast.Forecast!.Predicted.Select(p => p.Mills));
    }

    private const long Reading = 1_795_013_482_087;

    private Task<Ar2Properties> ForecastAsync(double now, double fiveMinutesAgo, Dictionary<string, object> settings) =>
        _ar2Service.CalculateForecastAsync(
            new DData(),
            new Dictionary<string, object> { ["mean"] = now, ["mills"] = Reading },
            new Dictionary<string, object> { ["mean5MinsAgo"] = fiveMinutesAgo },
            settings,
            CancellationToken.None);
}
