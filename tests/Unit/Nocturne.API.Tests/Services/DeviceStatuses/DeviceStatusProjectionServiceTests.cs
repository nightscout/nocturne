using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Configuration;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.DeviceStatuses;

public class DeviceStatusProjectionServiceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly Mock<IDeviceStatusGroupRepository> _groupRepo = new();
    private readonly Mock<IApsSnapshotRepository> _apsRepo = new();
    private readonly Mock<IPumpSnapshotRepository> _pumpRepo = new();
    private readonly Mock<IUploaderSnapshotRepository> _uploaderRepo = new();
    private readonly Mock<IStateSpanRepository> _stateSpanRepo = new();
    private readonly Mock<IDeviceStatusExtrasRepository> _extrasRepo = new();
    private readonly DeviceStatusProjectionService _service;

    private static readonly DateTime ReferenceTime = new(2024, 1, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long ReferenceMillis = new DateTimeOffset(ReferenceTime).ToUnixTimeMilliseconds();
    private const string First = "5f8d0c1e8a7b4c3d9e5f0001";
    private const string Second = "5f8d0c1e8a7b4c3d9e5f0002";

    public DeviceStatusProjectionServiceTests()
    {
        SetupDefaultEmptyReturns();

        _service = new DeviceStatusProjectionService(
            _groupRepo.Object,
            _apsRepo.Object,
            _pumpRepo.Object,
            _uploaderRepo.Object,
            _stateSpanRepo.Object,
            _extrasRepo.Object,
            TimeProvider.System,
            NullLogger<DeviceStatusProjectionService>.Instance);
    }

    private void SetupDefaultEmptyReturns()
    {
        _groupRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<DeviceStatusGroup>());

        _pumpRepo
            .Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<PumpSnapshot>());

        _uploaderRepo
            .Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<UploaderSnapshot>());

        _extrasRepo
            .Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<DeviceStatusExtras>());

        _stateSpanRepo
            .Setup(r => r.GetByCategory(
                It.IsAny<StateSpanCategory>(),
                It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<StateSpan>());
    }

    #region ProjectFromSnapshots — OpenAPS

    [Fact]
    public void ProjectAsync_WithOpenApsSnapshot_ReassemblesOpenApsDeviceStatus()
    {
        // Arrange
        var suggested = new OpenApsSuggested
        {
            Bg = 120, EventualBG = 95, TargetBG = 100,
            InsulinReq = 0.5, SensitivityRatio = 1.1,
            Timestamp = "2024-01-15T12:00:00Z",
        };
        var enacted = new OpenApsEnacted
        {
            Bg = 120, Rate = 1.5, Duration = 30,
            Received = true,
        };

        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.SuggestedJson = JsonSerializer.Serialize(suggested, JsonOptions);
        aps.EnactedJson = JsonSerializer.Serialize(enacted, JsonOptions);
        aps.Iob = 2.5;
        aps.BasalIob = 1.0;
        aps.BolusIob = 1.5;
        aps.Cob = 30.0;
        aps.AidVersion = "0.7.1";

        // Act
        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, null, null);

        // Assert
        result.OpenAps.Should().NotBeNull();
        result.OpenAps!.Suggested.Should().NotBeNull();
        result.OpenAps.Suggested!.Bg.Should().Be(120);
        result.OpenAps.Enacted.Should().NotBeNull();
        result.OpenAps.Enacted!.Received.Should().BeTrue();
        result.OpenAps.Iob.Should().NotBeNull();
        result.OpenAps.Iob!.Iob.Should().Be(2.5);
        result.OpenAps.Iob.BasalIob.Should().Be(1.0);
        result.OpenAps.Iob.BolusIob.Should().Be(1.5);
        result.OpenAps.Cob.Should().Be(30.0);
        result.OpenAps.Version.Should().Be("0.7.1");
        result.Loop.Should().BeNull();
    }

    [Fact]
    public void ProjectFromSnapshots_CurvesNormalizedOutOfTheCommands_ReadBackInThem()
    {
        var uploaded = new ApsSnapshot
        {
            Timestamp = new DateTime(2023, 11, 14, 12, 0, 0, DateTimeKind.Utc),
            PredictedIobJson = "[120,115,110]",
            PredictedZtJson = "[120,118]",
            SuggestedJson = """{"bg":120,"timestamp":"2023-11-14T12:00:00Z"}""",
            EnactedJson = """{"bg":120,"timestamp":"2023-11-14T12:00:00Z","rate":0.8,"received":true}""",
        };

        ApsSnapshotCurves.Normalize(uploaded);

        uploaded.SuggestedJson.Should().NotContain("predBGs");
        uploaded.EnactedJson.Should().NotContain("predBGs");
        var projected = DeviceStatusProjectionService.ProjectFromSnapshots(uploaded, null, null, null, null);
        projected.OpenAps!.Suggested!.PredBGs!.IOB.Should().Equal(120, 115, 110);
        projected.OpenAps.Enacted!.PredBGs!.ZT.Should().Equal(120, 118);
    }

    #endregion

    #region ProjectFromSnapshots — Loop

    [Fact]
    public void ProjectAsync_WithLoopSnapshot_ReassemblesLoopDeviceStatus()
    {
        // Arrange
        var loopStatus = new LoopStatus
        {
            Iob = new LoopIob { Iob = 1.2, BasalIob = 0.8 },
            Cob = new LoopCob { Cob = 15.0, Timestamp = "2024-01-15T12:00:00Z" },
            RecommendedBolus = 0.3,
            Version = "3.4.1",
            Name = "Loop",
            Predicted = new LoopPredicted
            {
                Values = new double[] { 120, 115, 110 },
                StartDate = "2024-01-15T12:00:00Z",
            },
        };

        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = JsonSerializer.Serialize(loopStatus, JsonOptions);
        aps.Iob = 1.2;
        aps.BasalIob = 0.8;
        aps.Cob = 15.0;

        // Act
        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, null, null);

        // Assert
        result.Loop.Should().NotBeNull();
        result.Loop!.Iob.Should().NotBeNull();
        result.Loop.Iob!.Iob.Should().Be(1.2);
        result.Loop.Cob.Should().NotBeNull();
        result.Loop.Cob!.Cob.Should().Be(15.0);
        result.Loop.Version.Should().Be("3.4.1");
        result.Loop.Predicted.Should().NotBeNull();
        result.Loop.Predicted!.Values.Should().HaveCount(3);
        result.OpenAps.Should().BeNull();
    }

    #endregion

    #region ProjectFromSnapshots — Pump

    [Fact]
    public void ProjectAsync_WithPumpSnapshot_ReassemblesPumpObject()
    {
        // Arrange
        var pump = CreatePumpSnapshot();
        pump.Manufacturer = "Insulet";
        pump.Model = "Omnipod DASH";
        pump.Reservoir = 85.5;
        pump.ReservoirDisplay = "85 U";
        pump.BatteryPercent = 72;
        pump.BatteryVoltage = 1.35;
        pump.Bolusing = false;
        pump.Suspended = false;
        pump.PumpStatus = "normal";
        pump.Clock = "2024-01-15T12:00:00Z";
        pump.Iob = 3.2;
        pump.BolusIob = 2.1;
        pump.AdditionalProperties = new Dictionary<string, object?>
        {
            ["pumpSerial"] = "12345",
            ["firmware"] = "v2.0",
        };

        // Act
        var result = DeviceStatusProjectionService.ProjectFromSnapshots(null, pump, null, null, null);

        // Assert
        result.Pump.Should().NotBeNull();
        result.Pump!.Manufacturer.Should().Be("Insulet");
        result.Pump.Model.Should().Be("Omnipod DASH");
        result.Pump.Reservoir.Should().Be(85.5);
        result.Pump.ReservoirDisplayOverride.Should().Be("85 U");
        result.Pump.Battery.Should().NotBeNull();
        result.Pump.Battery!.Percent.Should().Be(72);
        result.Pump.Battery.Voltage.Should().Be(1.35);
        result.Pump.Status.Should().NotBeNull();
        result.Pump.Status!.Bolusing.Should().BeFalse();
        result.Pump.Status.Suspended.Should().BeFalse();
        result.Pump.Status.Status.Should().Be("normal");
        result.Pump.Clock.Should().Be("2024-01-15T12:00:00Z");
        result.Pump.Iob.Should().NotBeNull();
        result.Pump.Iob!.Iob.Should().Be(3.2);
        result.Pump.Iob.BolusIob.Should().Be(2.1);
        result.Pump.Extended.Should().NotBeNull();
        result.Pump.Extended!["pumpSerial"].ToString().Should().Be("12345");
        result.Pump.Extended["firmware"].ToString().Should().Be("v2.0");
    }

    #endregion

    #region ProjectFromSnapshots — Uploader

    [Fact]
    public void ProjectFromSnapshots_ReturnsTheUntypedKeysAnUploaderSent()
    {
        var uploader = CreateUploaderSnapshot();
        uploader.Type = TransmitterStatus.UploaderType;
        uploader.AdditionalProperties = new()
        {
            ["voltagea"] = JsonSerializer.SerializeToElement(296),
            ["status"] = JsonSerializer.SerializeToElement("OK"),
        };

        var result = DeviceStatusProjectionService.ProjectFromSnapshots(null, null, uploader, null, null);

        var json = JsonSerializer.SerializeToElement(result.Uploader);
        json.GetProperty("type").GetString().Should().Be("DEXCOM_TRANSMITTER");
        json.GetProperty("voltagea").GetInt32().Should().Be(296);
        json.GetProperty("status").GetString().Should().Be("OK");
    }

    [Fact]
    public void ProjectFromSnapshots_ServesAnUploaderSentAsAStringAsThatString()
    {
        var uploader = CreateUploaderSnapshot();
        uploader.Name = "GG-Host";
        uploader.AdditionalProperties = new()
        {
            ["uploaded:uploader-string"] = JsonSerializer.SerializeToElement(true),
        };

        var served = NightscoutJsonBody.ToServed(
            DeviceStatusProjectionService.ProjectFromSnapshots(null, null, uploader, null, null));

        served["uploader"]!.GetValue<string>().Should().Be("GG-Host");
        served.ToJsonString().Should().NotContain("uploader-string");
    }

    [Fact]
    public void ProjectAsync_WithUploaderSnapshot_ReassemblesUploaderObject()
    {
        // Arrange
        var uploader = CreateUploaderSnapshot();
        uploader.Battery = 85;
        uploader.BatteryVoltage = 4.1;
        uploader.Temperature = 32.5;
        uploader.Name = "Pixel 7";
        uploader.Type = "phone";
        uploader.IsCharging = true;

        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.SuggestedJson = JsonSerializer.Serialize(new OpenApsSuggested { Bg = 120 }, JsonOptions);

        // Act
        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, uploader, null, null);

        // Assert
        result.Uploader.Should().NotBeNull();
        result.Uploader!.Battery.Should().Be(85);
        result.Uploader.BatteryVoltage.Should().Be(4.1);
        result.Uploader.Temperature.Should().Be(32.5);
        result.Uploader.Name.Should().Be("Pixel 7");
        result.Uploader.Type.Should().Be("phone");
        (result.IsCharging, result.Uploader.IsCharging).Should().Be((true, true), "the row does not say where the value was sent");
        result.UploaderBattery.Should().BeNull();
    }

    [Fact]
    public void ProjectFromSnapshots_AStringUploaderStoredWithoutTheChargingMarkers_KeepsTheTopLevelValue()
    {
        var uploader = CreateUploaderSnapshot();
        uploader.Name = "GG-Host";
        uploader.IsCharging = true;
        uploader.AdditionalProperties = UploadedExtras.OfUploader(
            new DeviceStatus { Uploader = new UploaderStatus { Name = "GG-Host", SentAsName = true } });

        var result = DeviceStatusProjectionService.ProjectFromSnapshots(null, null, uploader, null, null);

        result.IsCharging.Should().BeTrue();
        result.Uploader!.SentAsName.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, null)]
    [InlineData(true, false)]
    public void ProjectFromSnapshots_TheChargingMarkers_AreNotServedAsKeysOfTheUploader(bool? topLevel, bool? ofUploader)
    {
        var uploader = CreateUploaderSnapshot();
        uploader.IsCharging = true;
        uploader.AdditionalProperties = UploadedExtras.OfUploader(
            new DeviceStatus { IsCharging = topLevel, Uploader = new UploaderStatus { IsCharging = ofUploader } });

        var result = DeviceStatusProjectionService.ProjectFromSnapshots(null, null, uploader, null, null);

        (result.IsCharging, result.Uploader!.IsCharging).Should().Be((topLevel, ofUploader));
        result.Uploader.ExtensionData.Should().BeNull();
    }

    #endregion

    #region ProjectFromSnapshots — Override

    [Fact]
    public void ProjectAsync_WithOverrideStateSpan_ReassemblesOverrideObject()
    {
        // Arrange
        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = JsonSerializer.Serialize(new LoopStatus { Version = "3.0" }, JsonOptions);

        var overrideSpan = new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = "Custom",
            StartTimestamp = ReferenceTime,
            EndTimestamp = ReferenceTime.AddMinutes(60),
            Metadata = new Dictionary<string, object>
            {
                ["name"] = "Exercise",
                ["multiplier"] = 0.8,
                ["currentCorrectionRange.minValue"] = 140.0,
                ["currentCorrectionRange.maxValue"] = 160.0,
            },
        };

        // Act
        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, overrideSpan, null);

        // Assert
        result.Override.Should().NotBeNull();
        result.Override!.Name.Should().Be("Exercise");
        result.Override.Active.Should().BeTrue();
        result.Override.Multiplier.Should().Be(0.8);
        result.Override.Duration.Should().Be(3600);
        result.Override.CurrentCorrectionRange.Should().NotBeNull();
        result.Override.CurrentCorrectionRange!.MinValue.Should().Be(140.0);
        result.Override.CurrentCorrectionRange.MaxValue.Should().Be(160.0);
    }

    [Fact]
    public void ProjectFromSnapshots_WithAStoredInactiveOverride_ReturnsItAsUploaded()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = JsonSerializer.Serialize(new LoopStatus { Version = "3.0" }, JsonOptions);
        aps.OverrideJson = """{"active":false,"timestamp":"2026-11-16T19:49:17Z"}""";

        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, null, null);

        var served = JsonSerializer.SerializeToNode(result.Override, NightscoutJsonOptions.Create())!.AsObject();
        served.Select(p => p.Key).Should().BeEquivalentTo("active", "timestamp");
        result.Override!.Active.Should().BeFalse();
        result.Override.Timestamp.Should().Be("2026-11-16T19:49:17Z");
    }

    [Fact]
    public void ProjectFromSnapshots_WithAStoredActiveOverride_AddsNoDurationLoopDidNotSend()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = JsonSerializer.Serialize(new LoopStatus { Version = "3.0" }, JsonOptions);
        aps.OverrideJson =
            """{"active":true,"name":"Exercise","multiplier":0.8,"timestamp":"2026-11-16T12:37:00Z","currentCorrectionRange":{"minValue":140,"maxValue":160}}""";

        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, OverrideSpan(-30, 30), null);

        result.Override!.Duration.Should().BeNull();
        result.Override.Active.Should().BeTrue();
        result.Override.Name.Should().Be("Exercise");
        result.Override.Multiplier.Should().Be(0.8);
        result.Override.Timestamp.Should().Be("2026-11-16T12:37:00Z");
        result.Override.CurrentCorrectionRange!.MinValue.Should().Be(140);
        result.Override.CurrentCorrectionRange.MaxValue.Should().Be(160);
    }

    [Fact]
    public void ProjectFromSnapshots_WithAStoredOverrideBeyondTheTypedFields_KeepsThem()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = JsonSerializer.Serialize(new LoopStatus { Version = "3.0" }, JsonOptions);
        aps.OverrideJson = """{"active":false,"timestamp":"2026-11-16T19:49:17Z","symbol":"x"}""";

        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, null, null);

        result.Override!.ExtensionData.Should().ContainKey("symbol");
    }

    [Theory]
    [InlineData(-30, 30, true)]
    [InlineData(-30, 1, true)]
    [InlineData(-30, null, true)]
    [InlineData(0, 30, true)]
    [InlineData(-30, 0, null)]
    [InlineData(1, 30, null)]
    public async Task GetMatchingAsync_ProjectsTheOverrideActiveAtTheStatusTime(int startMinutes, int? endMinutes, bool? expectedActive)
    {
        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = "{}";
        ReturnGroups(new DeviceStatusGroup(aps, null, null, null, ReferenceTime));
        ReturnOverrides(OverrideSpan(startMinutes, endMinutes));

        var result = (await _service.GetMatchingAsync(Everything, 10, 0, CancellationToken.None)).Should().ContainSingle().Subject;

        result.Override?.Active.Should().Be(expectedActive);
        (result.Override is null).Should().Be(expectedActive is null);
    }

    [Theory]
    [InlineData(-30, 30, true)]
    [InlineData(-30, 1, true)]
    [InlineData(-30, null, true)]
    [InlineData(-30, 0, null)]
    public async Task GetByIdAsync_ProjectsTheOverrideActiveAtTheStatusTime(int startMinutes, int? endMinutes, bool? expectedActive)
    {
        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = "{}";
        _apsRepo
            .Setup(r => r.GetByIdAsync(aps.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(aps);
        ReturnOverrides(OverrideSpan(startMinutes, endMinutes));

        var result = await _service.GetByIdAsync(aps.Id.ToString(), CancellationToken.None);

        result!.Override?.Active.Should().Be(expectedActive);
        (result.Override is null).Should().Be(expectedActive is null);
    }

    public static TheoryData<string, string?, bool> OverrideOrigins => new()
    {
        { "devicestatus", "another-device", true },
        { "treatments", "test-device", false },
        { "none", "test-device", true },
        { "none", "a caregiver", false },
        { "none", null, false },
    };

    [Theory]
    [MemberData(nameof(OverrideOrigins))]
    public async Task ADeviceStatus_CarriesOnlyAnOverrideADeviceStatusReported(string collection, string? source, bool shown)
    {
        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = "{}";
        ReturnGroups(new DeviceStatusGroup(aps, null, null, null, ReferenceTime));
        _apsRepo.Setup(r => r.GetByIdAsync(aps.Id, It.IsAny<CancellationToken>())).ReturnsAsync(aps);
        var span = OverrideSpan(-30, 30);
        span.Source = source;
        span.Metadata = collection == "none" ? null : Collection(collection);
        ReturnOverrides(span);

        var listed = (await _service.GetMatchingAsync(Everything, 10, 0, CancellationToken.None)).Single();
        var single = await _service.GetByIdAsync(aps.Id.ToString(), CancellationToken.None);

        (listed.Override is not null).Should().Be(shown);
        (single!.Override is not null).Should().Be(shown);
    }

    [Fact]
    public async Task ADeviceStatus_CarriesTheReportedOverrideBesideOneEnteredAsATreatment()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = "{}";
        ReturnGroups(new DeviceStatusGroup(aps, null, null, null, ReferenceTime));
        var entered = OverrideSpan(-30, 30);
        entered.Metadata = Collection(StateSpanMetadataExtensions.TreatmentsCollection);
        entered.Metadata["name"] = "entered";
        var reported = OverrideSpan(-20, 30);
        reported.Metadata!["name"] = "reported";
        ReturnOverrides(entered, reported);

        var status = (await _service.GetMatchingAsync(Everything, 10, 0, CancellationToken.None)).Single();

        status.Override!.Name.Should().Be("reported");
    }

    #endregion

    #region ProjectFromSnapshots — Extras

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, 50, null)]
    [InlineData(false, 50, null)]
    public void ProjectAsync_WithChargingInExtras_ServesItOnlyWithoutAnUploader(bool? hasBlock, int? battery, bool? expected)
    {
        var correlationId = Guid.NewGuid();
        var uploader = hasBlock is null
            ? null
            : new UploaderSnapshot
            {
                CorrelationId = correlationId,
                Timestamp = ReferenceTime,
                HasUploaderBlock = hasBlock.Value,
                Battery = battery,
                IsCharging = battery is null ? false : null,
            };
        var extras = new DeviceStatusExtras
        {
            Id = Guid.NewGuid(),
            CorrelationId = correlationId,
            Timestamp = ReferenceTime,
            Extras = new Dictionary<string, object?> { ["isCharging"] = JsonSerializer.SerializeToElement(true) },
        };

        var result = DeviceStatusProjectionService.ProjectFromSnapshots(null, null, uploader, null, extras);

        result.IsCharging.Should().Be(expected);
    }

    [Fact]
    public void ProjectAsync_WithExtras_SplatsOntoDocument()
    {
        // Arrange
        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.SuggestedJson = JsonSerializer.Serialize(new OpenApsSuggested { Bg = 120 }, JsonOptions);

        var extras = new DeviceStatusExtras
        {
            Id = Guid.NewGuid(),
            CorrelationId = aps.CorrelationId!.Value,
            Timestamp = ReferenceTime,
            Extras = new Dictionary<string, object?>
            {
                ["xdripjs"] = JsonSerializer.SerializeToElement(new { state = 6, stateString = "OK" }, JsonOptions),
                ["configuration"] = JsonSerializer.SerializeToElement(new { units = "mg/dl" }, JsonOptions),
            },
        };

        // Act
        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, null, extras);

        // Assert
        result.XDripJs.Should().NotBeNull();
        result.XDripJs!.State.Should().Be(6);
        result.XDripJs.StateString.Should().Be("OK");
        result.ExtensionData.Should().NotBeNull();
        result.ExtensionData.Should().ContainKey("configuration");
    }

    [Fact]
    public void ProjectAsync_WithClientSrvTimestampsInExtras_ReportsServerClockAndDoesNotReEmit()
    {
        // The record reports the server clock, so client-supplied srvCreated/srvModified must not
        // override it. Re-emitting the extras would also serialize each key twice, which strict
        // client parsers reject.
        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.CreatedAt = ReferenceTime.AddMinutes(3);
        aps.ModifiedAt = ReferenceTime.AddMinutes(5);
        aps.SuggestedJson = JsonSerializer.Serialize(new OpenApsSuggested { Bg = 120 }, JsonOptions);

        var extras = new DeviceStatusExtras
        {
            Id = Guid.NewGuid(),
            CorrelationId = aps.CorrelationId!.Value,
            Timestamp = ReferenceTime,
            Extras = new Dictionary<string, object?>
            {
                ["srvModified"] = JsonSerializer.SerializeToElement(1_722_945_600_000L, JsonOptions),
                ["srvCreated"] = JsonSerializer.SerializeToElement(1_722_945_500_000L, JsonOptions),
            },
        };

        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, null, extras);

        result.SrvModified.Should().Be(Mills(aps.ModifiedAt));
        result.SrvCreated.Should().Be(Mills(aps.CreatedAt));
        result.ExtensionData.Should().NotContainKey("srvModified");
        result.ExtensionData.Should().NotContainKey("srvCreated");
    }

    [Fact]
    public void ProjectAsync_WrittenLongAfterTheEvent_ReportsCreatedAtAsTheEventTime()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.CreatedAt = ReferenceTime.AddDays(400);
        aps.ModifiedAt = ReferenceTime.AddDays(400);
        var pump = CreatePumpSnapshot();
        pump.CreatedAt = ReferenceTime.AddDays(30);

        var fromAps = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, null, null);
        fromAps.CreatedAt.Should().Be("2024-01-15T12:00:00.000Z");
        fromAps.Mills.Should().Be(ReferenceMillis);
        fromAps.SrvCreated.Should().Be(Mills(aps.CreatedAt));

        DeviceStatusProjectionService.ProjectFromSnapshots(null, pump, null, null, null)
            .CreatedAt.Should().Be("2024-01-15T12:00:00.000Z");
    }

    [Fact]
    public void ProjectAsync_WithoutApsSnapshot_ReportsAnchorServerClock()
    {
        // Orphan pump/uploader records (xDrip+) have no APS anchor; srvCreated comes from the
        // same anchor the timestamp uses, in the same precedence.
        var pump = CreatePumpSnapshot();
        pump.CreatedAt = ReferenceTime.AddMinutes(1);
        pump.ModifiedAt = ReferenceTime.AddMinutes(2);
        var uploader = CreateUploaderSnapshot();
        uploader.CreatedAt = ReferenceTime.AddMinutes(8);
        uploader.ModifiedAt = ReferenceTime.AddMinutes(9);

        var fromPump = DeviceStatusProjectionService.ProjectFromSnapshots(null, pump, uploader, null, null);
        fromPump.SrvCreated.Should().Be(Mills(pump.CreatedAt));
        fromPump.SrvModified.Should().Be(Mills(uploader.ModifiedAt), "its newest row stamps it");

        var fromUploader = DeviceStatusProjectionService.ProjectFromSnapshots(null, null, uploader, null, null);
        fromUploader.SrvCreated.Should().Be(Mills(uploader.CreatedAt));
        fromUploader.SrvModified.Should().Be(Mills(uploader.ModifiedAt));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task GetByIdAsync_IsStampedByItsNewestRow_WhicheverThatIs(int newest)
    {
        DateTime ChangedAt(int part) => ReferenceTime.AddMinutes(part == newest ? 9 : 1);
        var aps = CreateApsSnapshot(AidAlgorithm.AndroidAps);
        aps.ModifiedAt = ChangedAt(0);
        aps.CorrelationId ??= Guid.NewGuid();
        var correlation = aps.CorrelationId.Value;
        var pump = CreatePumpSnapshot();
        pump.ModifiedAt = ChangedAt(1);
        var uploader = CreateUploaderSnapshot();
        uploader.ModifiedAt = ChangedAt(2);
        var extras = new DeviceStatusExtras
        {
            Id = Guid.NewGuid(),
            CorrelationId = correlation,
            Timestamp = ReferenceTime,
            ModifiedAt = ChangedAt(3),
            Extras = [],
        };
        _apsRepo.Setup(r => r.GetByIdAsync(aps.Id, It.IsAny<CancellationToken>())).ReturnsAsync(aps);
        _pumpRepo.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync([pump]);
        _uploaderRepo.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync([uploader]);
        _extrasRepo.Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync([extras]);

        var status = await _service.GetByIdAsync(aps.Id.ToString(), CancellationToken.None);

        status!.SrvModified.Should().Be(Mills(ReferenceTime.AddMinutes(9)), "a search and the history stamp it so");
    }

    [Fact]
    public void ProjectAsync_WithOnlyExtras_IsIdentifiedByTheExtrasRow()
    {
        var extras = new DeviceStatusExtras
        {
            Id = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            Timestamp = ReferenceTime,
            CreatedAt = ReferenceTime.AddMinutes(1),
            ModifiedAt = ReferenceTime.AddMinutes(2),
            Extras = new Dictionary<string, object?> { ["xdripjs"] = new { state = 6 } },
        };

        var ds = DeviceStatusProjectionService.ProjectFromSnapshots(null, null, null, null, extras);

        ds.Id.Should().Be(extras.Id.ToString());
        ds.Mills.Should().Be(ReferenceMillis);
        ds.CreatedAt.Should().Be("2024-01-15T12:00:00.000Z");
        ds.SrvCreated.Should().Be(Mills(extras.CreatedAt));
        ds.SrvModified.Should().Be(Mills(extras.ModifiedAt));
        ds.Device.Should().BeEmpty();
        ds.XDripJs.Should().NotBeNull();
    }

    [Fact]
    public void ProjectAsync_WithNothing_Throws()
    {
        var project = () => DeviceStatusProjectionService.ProjectFromSnapshots(null, null, null, null, null);

        project.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ProjectAsync_WithClientIdentifierInExtras_DoesNotReEmitIt()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.SuggestedJson = JsonSerializer.Serialize(new OpenApsSuggested { Bg = 120 }, JsonOptions);

        var extras = new DeviceStatusExtras
        {
            Id = Guid.NewGuid(),
            CorrelationId = aps.CorrelationId!.Value,
            Timestamp = ReferenceTime,
            Extras = new Dictionary<string, object?>
            {
                ["identifier"] = JsonSerializer.SerializeToElement("CLIENT-SUPPLIED", JsonOptions),
            },
        };

        var result = DeviceStatusProjectionService.ProjectFromSnapshots(aps, null, null, null, extras);

        result.ExtensionData.Should().NotContainKey("identifier");
    }

    #endregion

    #region GetAsync

    [Fact]
    public async Task GetMatchingAsync_ProjectsEachGroupWithItsMembers()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.SuggestedJson = JsonSerializer.Serialize(new OpenApsSuggested { Bg = 120 }, JsonOptions);
        var pump = CreatePumpSnapshot();
        pump.Reservoir = 50.0;
        var uploader = CreateUploaderSnapshot();
        uploader.Battery = 80;
        ReturnGroups(new DeviceStatusGroup(aps, pump, uploader, null, ReferenceTime));

        var results = (await _service.GetMatchingAsync(Everything, 10, 0, CancellationToken.None)).ToList();

        var ds = results.Should().ContainSingle().Subject;
        ds.Id.Should().Be(aps.LegacyId);
        ds.OpenAps.Should().NotBeNull();
        ds.Pump!.Reservoir.Should().Be(50.0);
        ds.Uploader!.Battery.Should().Be(80);
    }

    [Fact]
    public async Task GetMatchingAsync_PumpOnlyGroup_ProjectsThePumpAlone()
    {
        var pump = CreatePumpSnapshot();
        pump.CorrelationId = null;
        pump.Reservoir = 42.0;
        pump.Manufacturer = "Medtronic";
        ReturnGroups(new DeviceStatusGroup(null, pump, null, null, ReferenceTime));

        var ds = (await _service.GetMatchingAsync(Everything, 10, 0, CancellationToken.None)).Should().ContainSingle().Subject;

        ds.OpenAps.Should().BeNull();
        ds.Loop.Should().BeNull();
        ds.Pump!.Reservoir.Should().Be(42.0);
        ds.Pump.Manufacturer.Should().Be("Medtronic");
    }

    [Fact]
    public async Task GetMatchingAsync_GivesTheOverrideOnlyToStatusesWithAps()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.Loop);
        aps.LoopJson = "{}";
        var uploader = CreateUploaderSnapshot();
        ReturnGroups(
            new DeviceStatusGroup(aps, null, null, null, ReferenceTime),
            new DeviceStatusGroup(null, null, uploader, null, ReferenceTime));
        _stateSpanRepo
            .Setup(r => r.GetByCategory(
                StateSpanCategory.Override, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([OverrideSpan(-5, null)]);

        var results = (await _service.GetMatchingAsync(Everything, 10, 0, CancellationToken.None)).ToList();

        results.Select(r => r.Override is not null).Should().Equal(true, false);
    }

    [Fact]
    public async Task GetMatchingAsync_PassesThePageToTheRepository()
    {
        await _service.GetMatchingAsync(Everything, 2, 1, CancellationToken.None);

        _groupRepo.Verify(r => r.GetAsync(null, null, null, 2, 1, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetMatchingAsync_Ascending_PagesFromTheOldestEndOfTheRepository()
    {
        await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus("""{"device":"openaps://rpi"}"""), 2, 1, CancellationToken.None, descending: false);

        _groupRepo.Verify(r => r.GetAsync(null, null, "openaps://rpi", 2, 1, false, It.IsAny<CancellationToken>()), Times.Once);
        _groupRepo.Verify(
            r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetMatchingAsync_SrvModifiedAfterACursor_PagesByStampAndNeverReadsTheTimeOrderedPage()
    {
        var stamps = Enumerable.Range(1, 3).Select(i => ReferenceTime.AddMinutes(i)).ToList();
        var groups = stamps
            .Select(stamp => new DeviceStatusGroup(
                CreateApsSnapshot(AidAlgorithm.AndroidAps), null, null, null, stamp))
            .ToList();
        _groupRepo
            .Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long cursor, int _, CancellationToken _) => groups
                .Where(g => new DateTimeOffset(g.ModifiedAt).ToUnixTimeMilliseconds() > cursor)
                .Select(g => new HistoryRecord<DeviceStatusGroup>(g, false))
                .ToList());

        var result = (await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus($"find[srvModified][$gt]={ReferenceMillis}"), 2, 1, CancellationToken.None,
            descending: false, sort: ReadSortField.SrvModified)).ToList();

        result.Select(r => r.SrvModified).Should().Equal(
            new DateTimeOffset(stamps[1]).ToUnixTimeMilliseconds(),
            new DateTimeOffset(stamps[2]).ToUnixTimeMilliseconds());
        _groupRepo.Verify(
            r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetMatchingAsync_WithDeviceFilter_PassesDeviceToRepository()
    {
        await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus("""{"device":"openaps://rpi"}"""), 10, 0, CancellationToken.None);

        _groupRepo.Verify(r => r.GetAsync(null, null, "openaps://rpi", 10, 0, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetMatchingAsync_WithDateRangeFilter_PassesDatesToRepository()
    {
        var expectedFrom = new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc);
        var expectedTo = new DateTime(2024, 1, 15, 23, 59, 59, 999, 999, DateTimeKind.Utc);

        await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus(
                """{"created_at":{"$gte":"2024-01-15T00:00:00Z","$lt":"2024-01-16T00:00:00Z"}}"""),
            10, 0, CancellationToken.None);

        _groupRepo.Verify(r => r.GetAsync(expectedFrom, expectedTo, null, 10, 0, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    #endregion

    #region GetMatchingAsync / CountMatchingAsync

    [Fact]
    public async Task GetMatchingAsync_TestsAFieldOfTheProjectedDocument_NotJustTheNewest()
    {
        var uploader = CreateUploaderSnapshot();
        uploader.Timestamp = ReferenceTime.AddMinutes(5);
        uploader.Device = "xDrip-DexcomG6";
        var loop = CreateApsSnapshot(AidAlgorithm.Loop);
        loop.LoopJson = "{}";
        loop.Device = "loop://iPhone";
        ReturnGroups(
            new DeviceStatusGroup(null, null, uploader, null, ReferenceTime),
            new DeviceStatusGroup(loop, null, null, null, ReferenceTime));

        var matches = await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus("find[loop][$exists]=true&count=1"), 1, 0, CancellationToken.None);

        matches.Should().ContainSingle().Which.Id.Should().Be(loop.LegacyId);
    }

    [Theory]
    [InlineData("find[_id][$in]=" + Second, Second)]
    [InlineData("find[device][$ne]=loop://iPhone", First)]
    [InlineData("find[openaps][$exists]=true", First)]
    [InlineData("""{"$or":[{"device":"loop://iPhone"},{"_id":"5f8d0c1e8a7b4c3d9e5f0001"}]}""", First + "," + Second)]
    public async Task GetMatchingAsync_KeepsOnlyTheStatusesEveryConditionMatches(string find, string expected)
    {
        var openAps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        openAps.LegacyId = First;
        openAps.Device = "openaps://rig";
        var loop = CreateApsSnapshot(AidAlgorithm.Loop);
        loop.LegacyId = Second;
        loop.LoopJson = "{}";
        loop.Device = "loop://iPhone";
        loop.CorrelationId = null;
        ReturnGroups(
            new DeviceStatusGroup(openAps, null, null, null, ReferenceTime),
            new DeviceStatusGroup(loop, null, null, null, ReferenceTime));
        _apsRepo.Setup(r => r.GetByLegacyIdAsync(Second, It.IsAny<CancellationToken>())).ReturnsAsync(loop);

        var matches = await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus(find), 10, 0, CancellationToken.None);

        matches.Select(m => m.Id).Should().Equal(expected.Split(','));
        (await _service.CountMatchingAsync(FindQuery.ParseDeviceStatus(find), CancellationToken.None))
            .Should().Be(expected.Split(',').Length);
    }

    [Theory]
    [InlineData("""{"device":"loop://iPhone","created_at":{}}""")]
    [InlineData("""{"device":"loop://iPhone","$or":[]}""")]
    [InlineData("""{"device":"loop://iPhone","created_at":{"$options":"i"}}""")]
    [InlineData("find[device]=loop://iPhone&find[created_at][$gt]=253402300799999")]
    public async Task GetMatchingAsync_AConditionThatCanMatchNothing_NeverWidensToTheDevice(string find)
    {
        var loop = CreateApsSnapshot(AidAlgorithm.Loop);
        loop.LoopJson = "{}";
        loop.Device = "loop://iPhone";
        ReturnGroups(new DeviceStatusGroup(loop, null, null, null, ReferenceTime));
        _groupRepo
            .Setup(r => r.CountAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);

        var parsed = FindQuery.ParseDeviceStatus(find);

        (await _service.GetMatchingAsync(parsed, 10, 0, CancellationToken.None)).Should().BeEmpty();
        (await _service.CountMatchingAsync(parsed, CancellationToken.None)).Should().Be(0);
    }

    [Theory]
    [InlineData("find[created_at][$gt]=2024-01-15T00:00:00Z&find[created_at][$lt]=2024-01-16T00:00:00Z")]
    [InlineData("find[created_at][$gt]=1705276800000&find[created_at][$lt]=1705363200000")]
    [InlineData("find[created_at][$gte]=2024-01-14T00:00:00Z&find[created_at][$gt]=2024-01-15T00:00:00Z"
        + "&find[created_at][$lte]=2024-01-17T00:00:00Z&find[created_at][$lt]=2024-01-16T00:00:00Z")]
    [InlineData("find[created_at][$gt]=2024-01-15T10:00:00 10:00&find[created_at][$lt]=2024-01-16T10:00:00 10:00")]
    [InlineData("find[created_at][$gt]=2024-01-15T10:00:00%2B10:00&find[created_at][$lt]=2024-01-16T10:00:00%2B10:00")]
    [InlineData("find[created_at][$gte]=2024-01-15T00:00:00.0005Z&find[created_at][$lt]=2024-01-15T23:59:59.9995Z")]
    public async Task GetMatchingAsync_PushesTheExactWholeMillisecondWindowDown(string find)
    {
        await _service.GetMatchingAsync(FindQuery.ParseDeviceStatus(find), 10, 0, CancellationToken.None);

        _groupRepo.Verify(r => r.GetAsync(
            new DateTime(2024, 1, 15, 0, 0, 0, 1, DateTimeKind.Utc),
            new DateTime(2024, 1, 15, 23, 59, 59, 999, 999, DateTimeKind.Utc),
            null, 10, 0, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetMatchingAsync_AStoredTimeInsideTheLastMillisecond_FallsInTheWindow()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.Timestamp = ReferenceTime.AddTicks(7_000);
        ReturnGroups(new DeviceStatusGroup(aps, null, null, null, ReferenceTime));

        var matches = await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus($"find[created_at][$lte]={ReferenceMillis}"), 10, 0, CancellationToken.None);

        matches.Should().ContainSingle();
        _groupRepo.Verify(r => r.GetAsync(
            null, ReferenceTime.AddTicks(TimeSpan.TicksPerMillisecond - TimeSpan.TicksPerMicrosecond),
            null, 10, 0, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetMatchingAsync_PushesTheDeviceAndPageDown_WhenNothingElseIsLeft()
    {
        await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus("find[device]=openaps://rpi"), 2, 1, CancellationToken.None);

        _groupRepo.Verify(r => r.GetAsync(null, null, "openaps://rpi", 2, 1, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("find[timestamp][$gte]=2024-01-15T00:00:00Z")]
    [InlineData("find[Created_At][$gte]=2024-01-15T00:00:00Z")]
    public async Task GetMatchingAsync_ABoundOnAFieldTheStatusDoesNotCarry_MatchesNothing(string find)
    {
        ReturnGroups(new DeviceStatusGroup(CreateApsSnapshot(AidAlgorithm.OpenAps), null, null, null, ReferenceTime));

        (await _service.GetMatchingAsync(FindQuery.ParseDeviceStatus(find), 10, 0, CancellationToken.None))
            .Should().BeEmpty();
        _groupRepo.Verify(r => r.GetAsync(null, null, null, It.IsAny<int>(), 0, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetMatchingAsync_ById_ResolvesTheStatusWithoutScanningTheStore()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.CorrelationId = null;
        aps.LegacyId = First;
        _apsRepo.Setup(r => r.GetByLegacyIdAsync(aps.LegacyId!, It.IsAny<CancellationToken>())).ReturnsAsync(aps);

        var matches = await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus($"find[_id]={aps.LegacyId}"), 10, 0, CancellationToken.None);

        matches.Should().ContainSingle().Which.Id.Should().Be(aps.LegacyId);
        (await _service.GetMatchingAsync(
                FindQuery.ParseDeviceStatus($"find[_id]={aps.LegacyId}&find[device]=other"), 10, 0,
                CancellationToken.None))
            .Should().BeEmpty();
        _groupRepo.Verify(r => r.GetAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("find[_id]=abc-123")]
    [InlineData("find[_id][$in]=abc-123&find[_id][$in]=5f8d0c1e8a7b4c3d9e5f0009")]
    public async Task GetMatchingAsync_ByAnIdThatIsNotAnObjectId_FindsTheStatusStoredUnderIt(string find)
    {
        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.CorrelationId = null;
        aps.LegacyId = "abc-123";
        _apsRepo.Setup(r => r.GetByLegacyIdAsync("abc-123", It.IsAny<CancellationToken>())).ReturnsAsync(aps);
        var parsed = FindQuery.ParseDeviceStatus(find);

        (await _service.GetMatchingAsync(parsed, 10, 0, CancellationToken.None))
            .Should().ContainSingle().Which.Id.Should().Be("abc-123");
        (await _service.CountMatchingAsync(parsed, CancellationToken.None)).Should().Be(1);
        (await _service.GetMatchingAsync(
                FindQuery.ParseDeviceStatus(find + "&find[device]=other"), 10, 0, CancellationToken.None))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("find[Device]=test-device")]
    [InlineData("find[DEVICE]=test-device&find[created_at][$gte]=2024-01-01T00:00:00Z")]
    public async Task GetMatchingAsync_ACaseVariantOfDevice_MatchesNothingOnListAndCount(string find)
    {
        ReturnGroups(new DeviceStatusGroup(CreateApsSnapshot(AidAlgorithm.OpenAps), null, null, null, ReferenceTime));
        _groupRepo
            .Setup(r => r.CountAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        var parsed = FindQuery.ParseDeviceStatus(find);

        (await _service.GetMatchingAsync(parsed, 10, 0, CancellationToken.None)).Should().BeEmpty();
        (await _service.CountMatchingAsync(parsed, CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task GetMatchingAsync_AResidualThatMatchesLittle_ReadsNoMoreThanTheBudget()
    {
        var stored = Enumerable.Range(0, 1_000).Select(i =>
        {
            var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
            aps.LegacyId = $"5f8d0c1e8a7b4c3d9e{i:x6}";
            return new DeviceStatusGroup(aps, null, null, null, ReferenceTime);
        }).ToArray();
        var read = 0;
        _groupRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? _, string? _, int limit, int offset, bool _, CancellationToken _) =>
            {
                var page = stored.Skip(offset).Take(limit).ToArray();
                read += page.Length;
                return page;
            });
        _service.MaxFilterFetch = 300;
        var parsed = FindQuery.ParseDeviceStatus("find[loop][$exists]=true");

        (await _service.GetMatchingAsync(parsed, 1, 0, CancellationToken.None)).Should().BeEmpty();
        read.Should().Be(300);
    }

    [Fact]
    public async Task CountMatchingAsync_AFieldCondition_CountsPastTheBudgetOfAList()
    {
        ReturnGroupsIncludingDeleted(
            [.. Enumerable.Range(0, 50).Select(i => StoredStatus($"5f8d0c1e8a7b4c3d9e{i:x6}", i, deleted: i % 5 == 0))]);
        _service.MaxFilterFetch = 8;
        _service.CountPageSize = 4;

        var count = await _service.CountMatchingAsync(
            FindQuery.ParseDeviceStatus("find[isValid]=false"), CancellationToken.None);

        count.Should().Be(10);
    }

    [Fact]
    public async Task GetMatchingAsync_WithAFieldCondition_PagesAfterFiltering()
    {
        var statuses = Enumerable.Range(0, 6).Select(i =>
        {
            var aps = CreateApsSnapshot(i % 2 == 0 ? AidAlgorithm.Loop : AidAlgorithm.OpenAps);
            aps.LegacyId = $"s{i}";
            aps.LoopJson = "{}";
            return new DeviceStatusGroup(aps, null, null, null, ReferenceTime);
        }).ToArray();
        ReturnGroups(statuses);

        var page = await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus("find[loop][$exists]=true"), 1, 1, CancellationToken.None);

        page.Select(s => s.Id).Should().Equal("s2");
    }

    [Fact]
    public async Task GetMatchingAsync_ADeviceEqualityBesideAnotherOperator_StillNarrowsTheStoreToTheDevice()
    {
        ReturnGroups(
            new DeviceStatusGroup(CreateApsSnapshot(AidAlgorithm.AndroidAps), null, null, null, ReferenceTime));

        await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus("""{"device":{"$eq":"openaps://rpi","$ne":"openaps://other"}}"""),
            10, 0, CancellationToken.None);

        _groupRepo.Verify(
            r => r.GetAsync(null, null, "openaps://rpi", It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
        _groupRepo.Verify(
            r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CountMatchingAsync_WithoutAFieldCondition_CountsInTheStore()
    {
        _groupRepo.Setup(r => r.CountAsync(
                new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc), null, "openaps://rpi", It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);

        (await _service.CountMatchingAsync(
                FindQuery.ParseDeviceStatus(
                    "find[device]=openaps://rpi&find[created_at][$gte]=2024-01-15T00:00:00Z"),
                CancellationToken.None))
            .Should().Be(4);
    }

    private void ReturnGroupsIncludingDeleted(params HistoryRecord<DeviceStatusGroup>[] rows) =>
        _groupRepo
            .Setup(r => r.GetIncludingDeletedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? to, string? _, int limit, int offset, bool _, CancellationToken _) =>
                rows.Where(row => StartsBy(row.Record, to)).Skip(offset).Take(limit).ToArray());

    private static HistoryRecord<DeviceStatusGroup> StoredStatus(string legacyId, int minutesAgo, bool deleted)
    {
        var uploader = CreateUploaderSnapshot();
        uploader.LegacyId = legacyId;
        uploader.CorrelationId = null;
        uploader.Timestamp = ReferenceTime.AddMinutes(-minutesAgo);
        return new HistoryRecord<DeviceStatusGroup>(
            new DeviceStatusGroup(null, null, uploader, null, uploader.Timestamp), deleted);
    }

    [Fact]
    public async Task GetMatchingAsync_IsValidFalse_ReturnsTheDeletedStatusesAndNoLiveOne()
    {
        ReturnGroupsIncludingDeleted(
            StoredStatus(First, 0, deleted: false),
            StoredStatus(Second, 5, deleted: true),
            StoredStatus("5f8d0c1e8a7b4c3d9e5f0003", 10, deleted: true));

        var result = await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus("find[isValid]=false"), 10, 0, CancellationToken.None);

        result.Select(s => s.Id).Should().Equal(Second, "5f8d0c1e8a7b4c3d9e5f0003");
        result.Should().OnlyContain(s => s.IsValid == false);
    }

    [Fact]
    public async Task CountMatchingAsync_IsValidFalse_CountsTheDeletedStatusesTheListReturns()
    {
        ReturnGroupsIncludingDeleted(
            StoredStatus(First, 0, deleted: false),
            StoredStatus(Second, 5, deleted: true));
        var find = FindQuery.ParseDeviceStatus("find[isValid]=false");

        var count = await _service.CountMatchingAsync(find, CancellationToken.None);
        var listed = await _service.GetMatchingAsync(find, 10, 0, CancellationToken.None);

        count.Should().Be(1);
        listed.Should().HaveCount((int)count);
    }

    [Fact]
    public async Task GetMatchingAsync_FindThatDoesNotNameIsValid_ReadsLiveStatusesOnly()
    {
        ReturnGroups(StoredStatus(First, 0, deleted: false).Record);
        ReturnGroupsIncludingDeleted(StoredStatus(Second, 5, deleted: true));

        var result = await _service.GetMatchingAsync(
            FindQuery.ParseDeviceStatus("find[device][$ne]=other"), 10, 0, CancellationToken.None);

        result.Select(s => s.Id).Should().Equal(First);
        _groupRepo.Verify(
            r => r.GetIncludingDeletedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    #endregion

    #region GetModifiedSinceAsync

    [Fact]
    public async Task GetModifiedSinceAsync_ProjectsEachGroupStampedByItsNewestRow()
    {
        var aps = CreateApsSnapshot(AidAlgorithm.AndroidAps);
        aps.ModifiedAt = ReferenceTime.AddMinutes(5);
        aps.SuggestedJson = JsonSerializer.Serialize(new OpenApsSuggested { Bg = 140 }, JsonOptions);
        var pump = CreatePumpSnapshot();
        pump.Reservoir = 60.0;
        var pumpChangedLater = ReferenceTime.AddMinutes(7);
        ReturnHistory(new HistoryRecord<DeviceStatusGroup>(new(aps, pump, null, null, pumpChangedLater), Deleted: false));

        var results = (await _service.GetModifiedSinceAsync(ReferenceMillis, 100, CancellationToken.None)).ToList();

        var ds = results.Should().ContainSingle().Subject;
        ds.OpenAps.Should().NotBeNull();
        ds.Pump!.Reservoir.Should().Be(60.0);
        ds.SrvModified.Should().Be(Mills(pumpChangedLater), "the history pages on the status's newest row");
        ds.IsValid.Should().BeNull();
    }

    [Fact]
    public async Task GetModifiedSinceAsync_DeletedStatus_ProjectsWithIsValidFalse()
    {
        var live = CreateUploaderSnapshot();
        live.ModifiedAt = ReferenceTime.AddMinutes(1);
        var deleted = CreateApsSnapshot(AidAlgorithm.AndroidAps);
        deleted.LegacyId = "65f000000000000000000def";
        deleted.ModifiedAt = ReferenceTime.AddMinutes(2);
        ReturnHistory(
            new HistoryRecord<DeviceStatusGroup>(new(null, null, live, null, live.ModifiedAt), Deleted: false),
            new HistoryRecord<DeviceStatusGroup>(new(deleted, null, null, null, deleted.ModifiedAt), Deleted: true));

        var results = (await _service.GetModifiedSinceAsync(ReferenceMillis, 100, CancellationToken.None)).ToList();

        results.Select(r => (r.Id, r.IsValid, r.SrvModified)).Should().Equal(
            (live.LegacyId, (bool?)null, Mills(live.ModifiedAt)),
            ("65f000000000000000000def", (bool?)false, Mills(deleted.ModifiedAt)));
    }

    #endregion

    #region GetByIdAsync — UUID

    [Fact]
    public async Task GetByIdAsync_WithUuid_QueriesByPrimaryKey()
    {
        // Arrange
        var id = Guid.NewGuid();
        var aps = CreateApsSnapshot(AidAlgorithm.OpenAps);
        aps.Id = id;
        aps.CorrelationId = null;
        aps.SuggestedJson = JsonSerializer.Serialize(new OpenApsSuggested { Bg = 110 }, JsonOptions);

        _apsRepo
            .Setup(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(aps);

        // Act
        var result = await _service.GetByIdAsync(id.ToString(), CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.OpenAps.Should().NotBeNull();
        _apsRepo.Verify(r => r.GetByIdAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetByIdAsync_WithTheIdAnExtrasOnlyStatusIsListedUnder_ProjectsIt()
    {
        var extras = new DeviceStatusExtras
        {
            Id = Guid.NewGuid(),
            CorrelationId = Guid.NewGuid(),
            Timestamp = ReferenceTime,
            Extras = new Dictionary<string, object?> { ["xdripjs"] = new { state = 6 } },
        };
        _extrasRepo.Setup(r => r.GetByIdAsync(extras.Id, It.IsAny<CancellationToken>())).ReturnsAsync(extras);
        _extrasRepo
            .Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([extras]);
        _apsRepo
            .Setup(r => r.GetByCorrelationIdsAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _stateSpanRepo
            .Setup(r => r.GetByCategory(
                It.IsAny<StateSpanCategory>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await _service.GetByIdAsync(extras.Id.ToString(), CancellationToken.None);

        result!.Id.Should().Be(extras.Id.ToString());
        result.XDripJs.Should().NotBeNull();
    }

    #endregion

    #region GetByIdAsync — LegacyId

    /// <summary>The id of an upload mostly names no status, and the hash lookup reads every stored id.</summary>
    [Fact]
    public async Task GetByUploadedIdAsync_NeverHashesTheStoredIds()
    {
        const string served = "5e00000000000000000000a1";
        var aps = CreateApsSnapshot(AidAlgorithm.AndroidAps);
        (aps.LegacyId, aps.CorrelationId) = ("status-1", null);
        _apsRepo.Setup(r => r.GetByLegacyIdHashAsync(served, It.IsAny<CancellationToken>())).ReturnsAsync(aps);

        (await _service.GetByUploadedIdAsync(served, CancellationToken.None)).Should().BeNull();
        _apsRepo.Verify(r => r.GetByLegacyIdHashAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        (await _service.GetByIdAsync(served, CancellationToken.None))!.Id.Should().Be("status-1");
    }

    [Fact]
    public async Task GetByIdAsync_WithLegacyId_QueriesByLegacyId()
    {
        // Arrange
        var legacyId = "5f1e2d3c4b5a6978";
        var aps = CreateApsSnapshot(AidAlgorithm.AndroidAps);
        aps.LegacyId = legacyId;
        aps.CorrelationId = null;
        aps.SuggestedJson = JsonSerializer.Serialize(new OpenApsSuggested { Bg = 115 }, JsonOptions);

        // UUID parse fails for this legacy ID, so fallback to legacy lookup
        _apsRepo
            .Setup(r => r.GetByLegacyIdAsync(legacyId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(aps);

        // Act
        var result = await _service.GetByIdAsync(legacyId, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.Id.Should().Be(legacyId);
        result.OpenAps.Should().NotBeNull();
        _apsRepo.Verify(r => r.GetByLegacyIdAsync(legacyId, It.IsAny<CancellationToken>()), Times.Once);
    }

    #endregion

    #region Helpers

    private static readonly FindQuery Everything = FindQuery.Empty;

    private void ReturnGroups(params DeviceStatusGroup[] groups) =>
        _groupRepo
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime? _, DateTime? to, string? _, int _, int _, bool _, CancellationToken _) =>
                [.. groups.Where(group => StartsBy(group, to))]);

    private static bool StartsBy(DeviceStatusGroup group, DateTime? to) =>
        to is null || ((IV4Record?)group.Aps ?? (IV4Record?)group.Pump ?? group.Uploader)!.Timestamp <= to;

    private void ReturnOverrides(params StateSpan[] spans) =>
        _stateSpanRepo
            .Setup(r => r.GetByCategory(
                StateSpanCategory.Override, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(spans);

    private static StateSpan OverrideSpan(int startMinutes, int? endMinutes) => new()
    {
        Category = StateSpanCategory.Override,
        StartTimestamp = ReferenceTime.AddMinutes(startMinutes),
        EndTimestamp = endMinutes is { } end ? ReferenceTime.AddMinutes(end) : null,
        Metadata = Collection(StateSpanMetadataExtensions.DeviceStatusCollection),
    };

    private static Dictionary<string, object> Collection(string name) =>
        new() { [StateSpanMetadataExtensions.CollectionKey] = name };

    private void ReturnHistory(params HistoryRecord<DeviceStatusGroup>[] page) =>
        _groupRepo
            .Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(page);

    private static long Mills(DateTime value) =>
        new DateTimeOffset(value, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static ApsSnapshot CreateApsSnapshot(AidAlgorithm algorithm)
    {
        return new ApsSnapshot
        {
            Id = Guid.NewGuid(),
            Timestamp = ReferenceTime,
            UtcOffset = 0,
            Device = "test-device",
            CorrelationId = Guid.NewGuid(),
            LegacyId = "legacy-" + Guid.NewGuid().ToString("N")[..8],
            CreatedAt = ReferenceTime,
            ModifiedAt = ReferenceTime,
            AidAlgorithm = algorithm,
        };
    }

    private static PumpSnapshot CreatePumpSnapshot()
    {
        return new PumpSnapshot
        {
            Id = Guid.NewGuid(),
            Timestamp = ReferenceTime,
            UtcOffset = 0,
            Device = "test-device",
            CorrelationId = Guid.NewGuid(),
            LegacyId = "legacy-" + Guid.NewGuid().ToString("N")[..8],
            CreatedAt = ReferenceTime,
            ModifiedAt = ReferenceTime,
        };
    }

    private static UploaderSnapshot CreateUploaderSnapshot()
    {
        return new UploaderSnapshot
        {
            Id = Guid.NewGuid(),
            Timestamp = ReferenceTime,
            UtcOffset = 0,
            Device = "test-device",
            CorrelationId = Guid.NewGuid(),
            LegacyId = "legacy-" + Guid.NewGuid().ToString("N")[..8],
            CreatedAt = ReferenceTime,
            ModifiedAt = ReferenceTime,
        };
    }

    #endregion
}
