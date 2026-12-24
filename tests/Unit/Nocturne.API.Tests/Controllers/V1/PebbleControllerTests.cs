using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Controllers.V1;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.BolusWizard;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Microsoft.Extensions.Configuration;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Core.Contracts.Entries;

namespace Nocturne.API.Tests.Controllers.V1;

public class PebbleControllerTests
{
    private const long Now = 1_700_000_000_000;

    private readonly Mock<IEntryService> _entryService = new();
    private static readonly Guid TenantId = Guid.NewGuid();
    private readonly Mock<ITenantAppearanceReader> _appearance = new();
    private readonly Mock<ITenantService> _tenants = new();
    private readonly Mock<IIobCobReader> _iobCob = new();
    private readonly Mock<IUploaderSnapshotRepository> _uploaders = new();
    private readonly Mock<ITherapySettingsResolver> _therapySettings = new();
    private readonly Mock<ISensitivityResolver> _sensitivity = new();
    private readonly Mock<ITargetRangeResolver> _targetRange = new();
    private List<UploaderSnapshot> _uploaderSnapshotsNewestFirst = [];
    private int _requestedSgvCount;
    private long? _requestedSgvToMills;
    private int _requestedCalCount;
    private Entry[] _calsNewestFirst = [];
    private string? _enabledFeatures;

    private PebbleController NewController(string? tenantUnits, params Entry[] newestFirst)
    {
        _entryService
            .Setup(s => s.QueryEntriesAsync(It.Is<EntryQuery>(q => q.Type == "sgv"), It.IsAny<CancellationToken>()))
            .Callback<EntryQuery, CancellationToken>((q, _) =>
            {
                _requestedSgvCount = q.Count;
                _requestedSgvToMills = q.ToMills;
            })
            .ReturnsAsync((EntryQuery q, CancellationToken _) =>
                newestFirst.Where(e => e.Mills <= (q.ToMills ?? long.MaxValue)).Take(q.Count).ToArray());
        _entryService
            .Setup(s => s.QueryEntriesAsync(It.Is<EntryQuery>(q => q.Type == "cal"), It.IsAny<CancellationToken>()))
            .Callback<EntryQuery, CancellationToken>((q, _) => _requestedCalCount = q.Count)
            .ReturnsAsync((EntryQuery q, CancellationToken _) =>
                _calsNewestFirst.Where(e => e.Mills <= (q.ToMills ?? long.MaxValue)).Take(q.Count).ToArray());

        _appearance
            .Setup(a => a.GetTenantAppearanceAsync(TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserDisplayPreferences { GlucoseUnits = tenantUnits });
        var tenantAccessor = SettableTenantAccessor.Resolved(TenantId);

        _uploaders
            .Setup(u => u.GetLatestWithUploaderAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, CancellationToken _) =>
                _uploaderSnapshotsNewestFirst
                    .Where(u => (u.HasUploaderBlock || u.Battery != null) && u.Timestamp >= from)
                    .OrderByDescending(u => u.Timestamp)
                    .FirstOrDefault());

        return new PebbleController(
            _entryService.Object,
            _iobCob.Object,
            _uploaders.Object,
            new TenantGlucoseUnits(tenantAccessor, _appearance.Object, _tenants.Object),
            new BolusWizardPreviewReader(
                _therapySettings.Object, _sensitivity.Object, _targetRange.Object, new BolusWizardService()),
            new FakeTimeProvider(DateTimeOffset.FromUnixTimeMilliseconds(Now)),
            new ConfigurationBuilder()
                .AddInMemoryCollection([new(ServiceNames.ConfigKeys.FeaturesEnable, _enabledFeatures)])
                .Build(),
            Mock.Of<ILogger<PebbleController>>()
        )
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static Entry Sgv(double mgdl, int minutesAgo) =>
        new()
        {
            Type = "sgv",
            Mgdl = mgdl,
            Sgv = mgdl,
            Direction = "Flat",
            Mills = Now - minutesAgo * 60_000L,
        };

    private static Entry Cal(double slope, int minutesAgo) =>
        new() { Type = "cal", Slope = slope, Intercept = 30_000, Scale = 1, Mills = Now - minutesAgo * 60_000L };

    private static async Task<PebbleResponse> Get(
        PebbleController controller,
        string? units = null,
        string? count = null
    )
    {
        var result = await controller.GetPebbleData(units, count);
        return result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<PebbleResponse>().Subject;
    }

    private static JsonElement FirstBg(PebbleResponse response) =>
        JsonSerializer
            .SerializeToElement(response, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .GetProperty("bgs")[0];

    [Fact]
    public async Task Glucose_IsTheMgdlValueWhenItDiffersFromSgv()
    {
        var entry = Sgv(113, 0);
        entry.Sgv = 90;
        var controller = NewController("mg/dl", entry);

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("113");
    }

    [Fact]
    public async Task AReadingDatedHoursAhead_IsNotTheCurrentOne()
    {
        var controller = NewController("mg/dl", Sgv(300, -180), Sgv(113, 5));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("113");
        _requestedSgvToMills.Should().Be(Now + 5 * 60_000L);
    }

    [Fact]
    public async Task ACalibrationDatedHoursAhead_IsNotTheCurrentOne()
    {
        _enabledFeatures = "iob rawbg";
        _calsNewestFirst = [Cal(900, -180), Cal(800, 60)];
        var controller = NewController("mg/dl", Sgv(113, 5));

        var response = await Get(controller);

        response.Cals.Should().ContainSingle().Which.Slope.Should().Be(800);
    }

    [Fact]
    public async Task ACalibrationDatedFourMinutesAhead_IsStillTheCurrentOne()
    {
        _enabledFeatures = "iob rawbg";
        _calsNewestFirst = [Cal(900, -4), Cal(800, 60)];
        var controller = NewController("mg/dl", Sgv(113, 5));

        var response = await Get(controller);

        response.Cals.Should().ContainSingle().Which.Slope.Should().Be(900);
    }

    [Fact]
    public async Task AReadingDatedFourMinutesAhead_IsStillTheCurrentOne()
    {
        var controller = NewController("mg/dl", Sgv(300, -4), Sgv(113, 5));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("300");
    }

    [Fact]
    public async Task Bgdelta_IsOfTheReadingSentBesideIt_AlsoWhenThatIsDatedAhead()
    {
        var controller = NewController("mg/dl", Sgv(70, -3), Sgv(100, 2), Sgv(105, 7));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("70");
        bg.GetProperty("bgdelta").GetRawText().Should().Be("-30");
    }

    private static Entry RawSgv(int minutesAgo)
    {
        var entry = Sgv(113, minutesAgo);
        (entry.Filtered, entry.Unfiltered, entry.Noise) = (140_000, 150_000 + minutesAgo, 1);
        return entry;
    }

    private static readonly string[] RawFields = ["filtered", "unfiltered", "noise"];

    [Fact]
    public async Task WithRawbgEnabledAndACalibration_EveryReadingHasItsRawCounts()
    {
        _enabledFeatures = "iob rawbg";
        _calsNewestFirst = [Cal(800, 60)];
        var controller = NewController("mg/dl", RawSgv(0), RawSgv(5), Sgv(113, 10));

        var body = JsonSerializer.SerializeToElement(await Get(controller, count: "3"), JsonSerializerOptions.Web);

        var bgs = body.GetProperty("bgs");
        bgs[0].GetProperty("filtered").GetDouble().Should().Be(140_000);
        bgs[0].GetProperty("unfiltered").GetDouble().Should().Be(150_000);
        bgs[0].GetProperty("noise").GetInt32().Should().Be(1);
        bgs[1].GetProperty("unfiltered").GetDouble().Should().Be(150_005);
        bgs[2].EnumerateObject().Select(p => p.Name).Should().NotContain(RawFields);
        body.GetProperty("cals")[0].GetProperty("slope").GetDouble().Should().Be(800);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("iob cob", true)]
    [InlineData("rawbg", false)]
    public async Task WithRawbgOffOrNoCalibration_NothingRawIsSent(string? enabled, bool calibrated)
    {
        _enabledFeatures = enabled;
        _calsNewestFirst = calibrated ? [Cal(800, 60)] : [];
        var controller = NewController("mg/dl", RawSgv(0));

        var response = await Get(controller);

        FirstBg(response).EnumerateObject().Select(p => p.Name).Should().NotContain(RawFields);
        response.Cals.Should().BeEmpty();
    }

    [Theory]
    [InlineData("CGM ERROR", 8, 8)]
    [InlineData("TripleUp", 1, 8)]
    [InlineData("TripleDown", 7, 8)]
    [InlineData("sideways", null, 8)]
    [InlineData("NONE", 0, 0)]
    [InlineData("Flat", 4, 4)]
    public async Task Direction_IsSentAsUploaded(string direction, int? stored, int trend)
    {
        var entry = Sgv(113, 0);
        (entry.Direction, entry.Trend) = (direction, stored);

        var bg = FirstBg(await Get(NewController("mg/dl", entry)));

        bg.GetProperty("direction").GetString().Should().Be(direction);
        bg.GetProperty("trend").GetInt32().Should().Be(trend);
    }

    [Fact]
    public async Task AReadingWithoutADirection_IsSentWithoutOne()
    {
        var entry = Sgv(113, 0);
        entry.Direction = null;

        var bg = FirstBg(await Get(NewController("mg/dl", entry)));

        bg.TryGetProperty("direction", out _).Should().BeFalse();
        bg.GetProperty("trend").GetInt32().Should().Be(8);
    }

    [Fact]
    public async Task IobAndCob_ComeFromTheReader()
    {
        _iobCob
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(
                new IobResult { Iob = 1.254, Source = "OpenAPS" },
                new CobResult { Cob = 17.8333333, Source = "OpenAPS" },
                new IobCobInputs([], [], [], PumpSuspensions.None)));
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("iob").GetString().Should().Be("1.25");
        bg.GetProperty("cob").GetDouble().Should().Be(17.8);
    }

    [Fact]
    public async Task WhenTheReaderFails_TheGlucoseStillReturns()
    {
        _iobCob
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException());
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("113");
        bg.TryGetProperty("iob", out _).Should().BeFalse();
    }

    [Fact]
    public async Task AnUnknownIobAndCob_AreLeftOff_AsNightscoutLeavesThemOffWithItsPluginsOff()
    {
        _iobCob
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(new IobResult(), null, new IobCobInputs([], [], [], PumpSuspensions.None)));
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("113");
        bg.TryGetProperty("iob", out _).Should().BeFalse();
        bg.TryGetProperty("cob", out _).Should().BeFalse();
    }

    [Fact]
    public async Task CarbsOnBoardWithNoCarbSettings_LeaveCobOffWhereNightscoutSendsZero()
    {
        _iobCob
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(
                new IobResult { Iob = 1.5 }, null, new IobCobInputs([], [], [], PumpSuspensions.None)));
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.TryGetProperty("cob", out _).Should().BeFalse();
    }

    [Fact]
    public async Task NoCarbsOnBoardWithNoCarbSettings_SendsAKnownZeroCob()
    {
        _iobCob
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(
                new IobResult { Iob = 1.5 }, new CobResult { Cob = 0 }, new IobCobInputs([], [], [], PumpSuspensions.None)));
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("cob").GetDouble().Should().Be(0);
    }

    [Fact]
    public async Task Battery_IsTheNewestUploaderSnapshots()
    {
        _uploaderSnapshotsNewestFirst =
        [
            new UploaderSnapshot { Timestamp = DateTime.UtcNow, Battery = 64 },
            new UploaderSnapshot { Timestamp = DateTime.UtcNow.AddMinutes(-5), Battery = 90 },
        ];
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("battery").GetString().Should().Be("64");
    }

    [Fact]
    public async Task ABatteryOfZero_IsLeftOffAsUpstreamTreatsZeroAsFalsy()
    {
        _uploaderSnapshotsNewestFirst = [new UploaderSnapshot { Timestamp = DateTime.UtcNow, Battery = 0 }];
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.TryGetProperty("battery", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ABatteryOlderThanADayOfDeviceStatuses_IsLeftOff()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(Now).UtcDateTime;
        _uploaderSnapshotsNewestFirst = [new UploaderSnapshot { Timestamp = now.AddDays(-1).AddMinutes(-1), Battery = 64 }];
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.TryGetProperty("battery", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ABatteryWithinADayOfDeviceStatuses_IsServed()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(Now).UtcDateTime;
        _uploaderSnapshotsNewestFirst = [new UploaderSnapshot { Timestamp = now.AddDays(-1).AddMinutes(1), Battery = 64 }];
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("battery").GetString().Should().Be("64");
    }

    [Fact]
    public async Task WhenTheNewestSnapshotHasNoBattery_NoOlderOneIsUsed()
    {
        _uploaderSnapshotsNewestFirst =
        [
            new UploaderSnapshot { Timestamp = DateTime.UtcNow, Battery = null },
            new UploaderSnapshot { Timestamp = DateTime.UtcNow.AddMinutes(-5), Battery = 64 },
        ];
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.TryGetProperty("battery", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ABatteryFromAStatusWithoutAnUploaderKey_IsServed()
    {
        _uploaderSnapshotsNewestFirst =
        [
            new UploaderSnapshot { Timestamp = DateTime.UtcNow, Battery = 20, HasUploaderBlock = false },
            new UploaderSnapshot { Timestamp = DateTime.UtcNow.AddMinutes(-5), Battery = 64 },
        ];
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("battery").GetString().Should().Be("20");
    }

    [Fact]
    public async Task NoUploaderSnapshots_OmitsTheBattery()
    {
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.TryGetProperty("battery", out _).Should().BeFalse();
    }

    private void GivenATherapyProfile(double sensitivity, double low, double high)
    {
        _therapySettings.Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _sensitivity
            .Setup(r => r.FindSensitivityAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sensitivity);
        _targetRange
            .Setup(r => r.FindBGTargetRangeAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((low, high));
    }

    private void GivenIob(double iob) =>
        _iobCob
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobCobReading(
                new IobResult { Iob = iob }, null, new IobCobInputs([], [], [], PumpSuspensions.None)));

    [Fact]
    public async Task WhenTheTherapyProfileCannotBeRead_TheGlucoseStillReturnsWithoutBwp()
    {
        GivenIob(1.0);
        _therapySettings
            .Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StoreFault());
        var controller = NewController("mg/dl", Sgv(200, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("200");
        bg.TryGetProperty("bwp", out _).Should().BeFalse();
    }

    [Fact]
    public async Task WhenTheTherapyStoreRetriesAreExhausted_TheGlucoseStillReturnsWithoutBwp()
    {
        GivenIob(1.0);
        _therapySettings
            .Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException());
        var controller = NewController("mg/dl", Sgv(200, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("200");
        bg.TryGetProperty("bwp", out _).Should().BeFalse();
    }

    [Fact]
    public async Task WhenTheTherapyReadIsCancelled_TheResponseIsTheEmpty500()
    {
        GivenIob(1.0);
        _therapySettings
            .Setup(t => t.HasDataAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var controller = NewController("mg/dl", Sgv(200, 0));

        var result = await controller.GetPebbleData("mg/dl");

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(500);
        objectResult.Value.Should().BeOfType<PebbleResponse>().Which.Bgs.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenTheIobReadIsCancelled_TheResponseIsTheEmpty500()
    {
        _iobCob
            .Setup(r => r.ReadFreshTotalAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        var controller = NewController("mg/dl", Sgv(200, 0));

        var result = await controller.GetPebbleData("mg/dl");

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(500);
    }

    [Fact]
    public async Task WhenTheBatteryReadIsCancelled_TheResponseIsTheEmpty500()
    {
        var controller = NewController("mg/dl", Sgv(200, 0));
        _uploaders
            .Setup(u => u.GetLatestWithUploaderAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var result = await controller.GetPebbleData("mg/dl");

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(500);
    }

    [Fact]
    public async Task WithNoReadings_TheTherapyIsNotRead()
    {
        GivenIob(1.0);
        var controller = NewController("mg/dl");

        await Get(controller);

        _therapySettings.Verify(t => t.HasDataAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WithAnUnknownIob_TheTherapyIsNotRead()
    {
        var controller = NewController("mg/dl", Sgv(200, 0));

        await Get(controller);

        _therapySettings.Verify(t => t.HasDataAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class StoreFault : System.Data.Common.DbException;

    [Fact]
    public async Task WithNoReadings_TheResponseHasNoBgs()
    {
        var controller = NewController("mg/dl");

        var response = await Get(controller);

        response.Bgs.Should().BeEmpty();
    }

    [Fact]
    public async Task WithNoTherapyProfile_BwpAndBwpoAreLeftOffNotNull()
    {
        GivenIob(1.0);
        var controller = NewController("mg/dl", Sgv(200, 0));

        var bg = FirstBg(await Get(controller));

        bg.TryGetProperty("bwp", out _).Should().BeFalse();
        bg.TryGetProperty("bwpo", out _).Should().BeFalse();
    }

    [Fact]
    public async Task WithAnUnknownIob_BwpAndBwpoAreLeftOff()
    {
        GivenATherapyProfile(50, 100, 120);
        var controller = NewController("mg/dl", Sgv(200, 0));

        var bg = FirstBg(await Get(controller));

        bg.TryGetProperty("bwp", out _).Should().BeFalse();
        bg.TryGetProperty("bwpo", out _).Should().BeFalse();
    }

    [Fact]
    public async Task WithAStaleReading_BwpAndBwpoAreLeftOff()
    {
        GivenATherapyProfile(50, 100, 120);
        GivenIob(1.0);
        var controller = NewController("mg/dl", Sgv(200, 16));

        var bg = FirstBg(await Get(controller));

        bg.TryGetProperty("bwp", out _).Should().BeFalse();
    }

    [Fact]
    public async Task AboveTarget_BwpIsTheBolusToReachTheHighTarget_AndBwpoTheOutcomeInMgdl()
    {
        // 200 - 1.0 * 50 = 150, 30 above the high target of 120: 30 / 50 = 0.6 U.
        GivenATherapyProfile(50, 100, 120);
        GivenIob(1.0);
        var controller = NewController("mg/dl", Sgv(200, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bwp").GetString().Should().Be("0.60");
        bg.GetProperty("bwpo").GetDouble().Should().Be(150);
    }

    [Fact]
    public async Task BelowTarget_BwpIsNegative_AndBwpoFollowsTheRequestedMmolUnits()
    {
        // 120 - 2.0 * 50 = 20, 80 below the low target of 100: -80 / 50 = -1.6 U; 20 mg/dL is 1.1 mmol/L.
        GivenATherapyProfile(50, 100, 120);
        GivenIob(2.0);
        var controller = NewController("mg/dl", Sgv(120, 0));

        var bg = FirstBg(await Get(controller, units: "mmol"));

        bg.GetProperty("bwp").GetString().Should().Be("-1.60");
        bg.GetProperty("bwpo").GetDouble().Should().Be(1.1);
    }

    [Fact]
    public async Task BwpoInMmol_UsesNightscoutsFactor()
    {
        GivenATherapyProfile(50, 100, 120);
        GivenIob(0.4);
        var controller = NewController("mg/dl", Sgv(120, 0));

        var bg = FirstBg(await Get(controller, units: "mmol"));

        bg.GetProperty("bwpo").GetDouble().Should().Be(5.6);
    }

    [Fact]
    public async Task NoUnitsParameter_UsesTenantMmolUnits()
    {
        var controller = NewController("mmol", Sgv(113, 0), Sgv(108, 5));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("6.3");
        bg.GetProperty("bgdelta").GetString().Should().Be("0.3");
    }

    [Fact]
    public async Task NoUnitsParameter_AndOnlyTheSetupDefault_UsesTheSetupDefault()
    {
        _tenants
            .Setup(t => t.GetDefaultGlucoseUnitsAsync(TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync("mmol");
        var controller = NewController(null, Sgv(113, 0), Sgv(108, 5));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("6.3");
    }

    [Fact]
    public async Task NoUnitsParameter_UsesTenantMgdlUnits()
    {
        var controller = NewController("mg/dl", Sgv(113, 0), Sgv(108, 5));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("113");
    }

    [Fact]
    public async Task NoUnitsParameter_AndNoOwnerPreference_UsesMgdl()
    {
        var controller = NewController(null, Sgv(113, 0), Sgv(108, 5));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("113");
    }

    [Theory]
    [InlineData("mmol", "mg/dl", "113")]
    [InlineData("mmol", "mg/dL", "113")]
    [InlineData("mmol", "mgdl", "113")]
    [InlineData("mg/dl", "mmol", "6.3")]
    [InlineData("mg/dl", "mmol/L", "6.3")]
    [InlineData("mg/dl", " MMOL/L", "6.3")]
    public async Task UnitsParameter_OverridesTenantUnits(string tenantUnits, string units, string expectedSgv)
    {
        var controller = NewController(tenantUnits, Sgv(113, 0), Sgv(108, 5));

        var bg = FirstBg(await Get(controller, units));

        bg.GetProperty("sgv").GetString().Should().Be(expectedSgv);
    }

    [Theory]
    [InlineData(36, 36)]
    [InlineData(PebbleController.MaxCount, PebbleController.MaxCount)]
    [InlineData(PebbleController.MaxCount + 1, PebbleController.MaxCount)]
    [InlineData(0, 1)]
    public async Task Count_IsHonouredUpToTheCap(int requested, int expectedBgs)
    {
        _enabledFeatures = "rawbg";
        var entries = Enumerable
            .Range(0, PebbleController.MaxCount + 10)
            .Select(i => Sgv(100, i * 5))
            .ToArray();
        var controller = NewController("mg/dl", entries);

        var response = await Get(controller, count: requested.ToString(CultureInfo.InvariantCulture));

        response.Bgs.Should().HaveCount(expectedBgs);
        _requestedCalCount.Should().Be(expectedBgs);
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("abc", 1)]
    [InlineData("-3", 1)]
    [InlineData("2.9", 2)]
    [InlineData(" 2abc", 2)]
    [InlineData("+2", 2)]
    [InlineData("++2", 1)]
    [InlineData("1e3", 1)]
    [InlineData("99999999999", 5)]
    public async Task Count_IsTheWholeNumberTheTextStartsWith(string requested, int expectedBgs)
    {
        var controller = NewController("mg/dl", [.. Enumerable.Range(0, 5).Select(i => Sgv(100, i * 5))]);

        var response = await Get(controller, count: requested);

        response.Bgs.Should().HaveCount(expectedBgs);
    }

    [Fact]
    public async Task Bgdelta_IsOnTheNewestReadingAlone()
    {
        var controller = NewController("mg/dl", Sgv(113, 0), Sgv(108, 5));

        var response = await Get(controller, count: "2");

        var bgs = JsonSerializer.SerializeToElement(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("bgs");
        bgs[0].TryGetProperty("bgdelta", out _).Should().BeTrue();
        bgs[1].TryGetProperty("bgdelta", out _).Should().BeFalse();
    }

    [Fact]
    public async Task BgdeltaOfAReadingAMinute_IsTheChangeBetweenTheMeansOfTheBuckets()
    {
        var controller = NewController("mg/dl", [.. Enumerable.Range(0, 30).Select(i => Sgv(200 - 4 * i, i))]);

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bgdelta").GetRawText().Should().Be("16");
    }

    [Theory]
    [InlineData(39, 80, 5)]
    [InlineData(150, 100, 21)]
    public async Task Bgdelta_IsZeroWhenTheNewestIsNotAValidReadingAndAcrossALongGap(double newest, double previous, int minutesAgo)
    {
        var controller = NewController("mg/dl", Sgv(newest, 0), Sgv(previous, minutesAgo));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bgdelta").GetRawText().Should().Be("0");
    }

    [Fact]
    public async Task BgdeltaInMgdl_IsAJsonNumber()
    {
        var controller = NewController("mg/dl", Sgv(113, 0), Sgv(108, 5));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bgdelta").ValueKind.Should().Be(JsonValueKind.Number);
        bg.GetProperty("bgdelta").GetRawText().Should().Be("5");
    }

    [Fact]
    public async Task BgdeltaInMgdl_IsZeroNumberWhenThereIsNoDelta()
    {
        var controller = NewController("mg/dl", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bgdelta").GetRawText().Should().Be("0");
    }

    [Fact]
    public async Task BgdeltaInMmol_WithNoDelta_IsZeroToFixedOneAsUpstreamEmitsIt()
    {
        var controller = NewController("mmol", Sgv(113, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bgdelta").GetString().Should().Be("0.0");
    }

    [Fact]
    public async Task BgdeltaAcrossAGapOverNineMinutes_IsInterpolatedToFiveMinutes()
    {
        var controller = NewController("mg/dl", Sgv(130, 0), Sgv(100, 15));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bgdelta").GetRawText().Should().Be("10");
    }

    [Fact]
    public async Task BgdeltaOfAdjacentReadings_IsTheRawDifferenceOfTheNewestPair()
    {
        var controller = NewController("mg/dl", Sgv(120, 0), Sgv(110, 5), Sgv(60, 10));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bgdelta").GetRawText().Should().Be("10");
    }

    [Fact]
    public async Task BgdeltaInMmol_NeverSerialisesNegativeZero()
    {
        var controller = NewController("mmol", Sgv(100, 0), Sgv(101, 15));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bgdelta").GetString().Should().Be("0.0");
    }

    [Theory]
    [InlineData("mmol", "5.6")]
    [InlineData("mg/dl", "100")]
    public async Task Sgv_IsFormattedWithTheInvariantCulture(string units, string expected)
    {
        using var _ = new CultureScope("de-DE");
        var controller = NewController(units, Sgv(100, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be(expected);
    }

    [Fact]
    public async Task SgvInMmol_UsesNightscoutsFactor()
    {
        var controller = NewController("mmol", Sgv(100, 0));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("sgv").GetString().Should().Be("5.6");
    }

    [Fact]
    public async Task BgdeltaInMmol_ScalesEachReadingBeforeTakingTheDifference()
    {
        var controller = NewController("mmol", Sgv(60, 0), Sgv(64, 5));

        var bg = FirstBg(await Get(controller));

        bg.GetProperty("bgdelta").GetString().Should().Be("-0.3");
    }
}
