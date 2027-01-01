using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.API.Tests.Controllers;

public class CurrentTherapyStateControllerTests
{
    private readonly Mock<IStateSpanService> _stateSpanService = new();
    private readonly Mock<ISensitivityResolver> _sensitivityResolver = new();
    private readonly Mock<IPumpSnapshotRepository> _pumpSnapshotRepository = new();
    private readonly Mock<ISensorStateReportRepository> _sensorStateReports = new();
    private readonly Mock<ITargetRangeResolver> _targetRangeResolver = new();
    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<IBolusRepository> _boluses = new();
    private readonly Mock<IStateSpanRepository> _suspensionStore = MockStateSpans.Empty();
    private readonly CurrentTherapyStateController _controller;

    public CurrentTherapyStateControllerTests()
    {
        _sensorStateReports.Setup(r => r.GetLastReadingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LastSensorReadings(null, null));

        // The pump readings are the device category, so the response is redacted without it.
        _controller = CreateController(Scope.DevicesRead, Scope.GlucoseRead, Scope.TherapyRead);
    }

    private CurrentTherapyStateController CreateController(params string[] scopes)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = new HashSet<string>(scopes);

        return new CurrentTherapyStateController(
            _stateSpanService.Object,
            _sensitivityResolver.Object,
            _pumpSnapshotRepository.Object,
            _sensorStateReports.Object,
            _targetRangeResolver.Object,
            InsulinDeliveryReaders.Over(_tempBasals.Object, boluses: _boluses.Object, stateSpans: _suspensionStore.Object))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Fact]
    public async Task GetCurrentTherapyState_SurfacesLatestReservoirAndBattery()
    {
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot
            {
                Reservoir = 87.5,
                BatteryPercent = 64,
                BatteryVoltage = 1.45,
            });

        var result = await _controller.GetCurrentTherapyState();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var response = Assert.IsType<CurrentTherapyStateResponse>(ok.Value);
        response.Reservoir.Should().Be(87.5);
        response.PumpBatteryPercent.Should().Be(64);
        response.PumpBatteryVoltage.Should().Be(1.45);
    }

    [Fact]
    public async Task GetCurrentTherapyState_SurfacesTheSensorsReadingsEachWithItsOwnTime()
    {
        var battery = new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
        var life = battery.AddDays(1);
        _sensorStateReports.Setup(r => r.GetLastReadingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LastSensorReadings(new SensorReading(71, battery), new SensorReading(6240, life)));

        var response = await ReadAsync();

        response.TransmitterBatteryPercent.Should().Be(71);
        response.TransmitterBatteryMills.Should().Be(Mills(battery));
        response.SensorLifeLeftMinutes.Should().Be(6240);
        response.SensorLifeLeftMills.Should().Be(Mills(life));
    }

    [Fact]
    public async Task GetCurrentTherapyState_WithNoSensorReadings_LeavesThemAndTheirTimesNull()
    {
        var response = await ReadAsync();

        response.TransmitterBatteryPercent.Should().BeNull();
        response.TransmitterBatteryMills.Should().BeNull();
        response.SensorLifeLeftMinutes.Should().BeNull();
        response.SensorLifeLeftMills.Should().BeNull();
    }

    [Fact]
    public async Task GetCurrentTherapyState_SurfacesTheLinkBatteryVoltageFromTheExtendedStatus()
    {
        var stored = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            """{"Version":"4.0.0","RileyLinkBatteryVoltage":2.93}""");
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 87.5, AdditionalProperties = stored });

        var result = await _controller.GetCurrentTherapyState();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var response = Assert.IsType<CurrentTherapyStateResponse>(ok.Value);
        response.LinkBatteryVoltage.Should().Be(2.93);
    }

    [Fact]
    public async Task GetCurrentTherapyState_WithoutALinkVoltage_LeavesItNull()
    {
        var stored = JsonSerializer.Deserialize<Dictionary<string, object?>>(
            """{"Version":"4.0.0","RileyLinkBatteryVoltage":"n/a"}""");
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 87.5, AdditionalProperties = stored });

        var result = await _controller.GetCurrentTherapyState();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.IsType<CurrentTherapyStateResponse>(ok.Value).LinkBatteryVoltage.Should().BeNull();
    }

    private async Task<CurrentTherapyStateResponse> ReadAsync() =>
        Assert.IsType<CurrentTherapyStateResponse>(
            Assert.IsType<OkObjectResult>((await _controller.GetCurrentTherapyState()).Result).Value);

    private static long Mills(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();

    /// <summary>An uploader that has lost its pump keeps sending the last values it read.</summary>
    [Fact]
    public async Task GetCurrentTherapyState_AnUploaderThatLostItsPump_DatesTheValuesFromThePumpClock()
    {
        var uploaded = new DateTime(2026, 6, 2, 8, 0, 0, DateTimeKind.Utc);
        var read = uploaded.AddHours(-20);
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 60, Timestamp = uploaded, Clock = "2026-06-01T12:00:00Z" });

        var response = await ReadAsync();

        response.PumpValuesMills.Should().Be(Mills(read));
        response.PumpLastReportedMills.Should().Be(Mills(read));
        (await ReadAsync()).PumpLastReportedMills.Should().Be(Mills(read), "no new pump data moves the time");
    }

    [Fact]
    public async Task GetCurrentTherapyState_ACareLinkSnapshotWithoutABatteryLevel_DatesEachLevelOnItsOwn()
    {
        var uploaded = new DateTime(2026, 6, 2, 8, 0, 0, DateTimeKind.Utc);
        var gap = new PumpSnapshot { Device = "CareLink BLE", Reservoir = 60, Timestamp = uploaded };
        _pumpSnapshotRepository.Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(gap);
        _pumpSnapshotRepository.Setup(r => r.GetLastWithLevelAsync(gap, PumpLevel.Battery, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Device = "CareLink BLE", BatteryPercent = 25, Timestamp = uploaded.AddHours(-3) });

        var response = await ReadAsync();

        (response.Reservoir, response.ReservoirMills).Should().Be((60, Mills(uploaded)));
        (response.PumpBatteryPercent, response.PumpBatteryPercentMills).Should().Be((25, Mills(uploaded.AddHours(-3))));
        response.PumpValuesMills.Should().Be(Mills(uploaded.AddHours(-3)), "one time for all the values says the oldest");
        response.PumpLastReportedMills.Should().Be(Mills(uploaded));
    }

    [Fact]
    public async Task GetCurrentTherapyState_ASnapshotWithoutAPumpClock_DatesTheValuesFromItself()
    {
        var uploaded = new DateTime(2026, 6, 2, 8, 0, 0, DateTimeKind.Utc);
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 60, Timestamp = uploaded });

        var response = await ReadAsync();

        response.PumpValuesMills.Should().Be(Mills(uploaded));
        response.PumpLastReportedMills.Should().Be(Mills(uploaded));
    }

    [Fact]
    public async Task GetCurrentTherapyState_AModeWithNoSnapshot_IsDatedFromItsStart()
    {
        var mode = PumpMode(PumpModeState.Automatic, TimeSpan.FromDays(1));
        OpenSpans(mode);

        var response = await ReadAsync();

        response.CurrentPumpMode.Should().Be(PumpModeState.Automatic);
        response.PumpModeStartMills.Should().Be(mode.StartMills);
        response.PumpLastReportedMills.Should().Be(mode.StartMills);
        response.PumpValuesMills.Should().BeNull();
    }

    /// <summary>A source of modes that sends no snapshots, beside the snapshots of a former uploader.</summary>
    [Fact]
    public async Task GetCurrentTherapyState_AModeNewerThanTheSnapshot_IsDatedFromItsStart()
    {
        var mode = PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(1));
        OpenSpans(mode);
        var old = Now.AddDays(-90);
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 60, Timestamp = old });

        var response = await ReadAsync();

        response.PumpLastReportedMills.Should().Be(mode.StartMills);
        response.PumpValuesMills.Should().Be(Mills(old));
    }

    [Fact]
    public async Task GetCurrentTherapyState_AModeDatedAhead_IsDatedFromTheSnapshot()
    {
        OpenSpans(PumpMode(PumpModeState.Suspended, TimeSpan.FromHours(-1)));
        var at = Now.AddMinutes(-20);
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 60, Timestamp = at });

        (await ReadAsync()).PumpLastReportedMills.Should().Be(Mills(at));
    }

    [Fact]
    public async Task GetCurrentTherapyState_ATypedReservoir_IsNotAReportOfThePump()
    {
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromDays(3)));
        var (typed, reported) = (Now.AddMinutes(-5), Now.AddDays(-1));
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 60, Timestamp = typed, DataSource = DataSources.ManualEntry });
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestFromPumpAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 12, Timestamp = reported });

        var response = await ReadAsync();

        response.Reservoir.Should().Be(60);
        response.PumpValuesMills.Should().Be(Mills(typed));
        response.PumpLastReportedMills.Should().Be(Mills(reported));
    }

    [Fact]
    public async Task GetCurrentTherapyState_AnEndedSuspension_GivesTheStartOfTheModeUnderIt()
    {
        var under = PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3));
        OpenSpans(under, PumpMode(PumpModeState.Suspended, TimeSpan.FromMinutes(30)));
        PumpDeliveryStores.HoldBoluses(_boluses, new Bolus { Timestamp = Now.AddMinutes(-10), Insulin = 1.5 });

        (await ReadAsync()).PumpModeStartMills.Should().Be(under.StartMills);
    }

    [Fact]
    public async Task GetCurrentTherapyState_AnUnrecognisedMode_HasNoStart()
    {
        var unknown = PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3));
        unknown.State = "NotAModeWeKnow";
        OpenSpans(unknown);

        (await ReadAsync()).PumpModeStartMills.Should().BeNull();
    }

    [Fact]
    public async Task GetCurrentTherapyState_NoPumpSnapshot_LeavesPumpFieldsNull()
    {
        _pumpSnapshotRepository
            .Setup(r => r.GetLatestAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PumpSnapshot?)null);

        var result = await _controller.GetCurrentTherapyState();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var response = Assert.IsType<CurrentTherapyStateResponse>(ok.Value);
        response.Reservoir.Should().BeNull();
        response.PumpBatteryPercent.Should().BeNull();
        response.PumpBatteryVoltage.Should().BeNull();
        response.LinkBatteryVoltage.Should().BeNull();
        response.PumpValuesMills.Should().BeNull();
        response.PumpLastReportedMills.Should().BeNull();
    }

    [Fact]
    public async Task GetCurrentTherapyState_CarriesTheFixedBandAndTheResolvedTargets()
    {
        _targetRangeResolver
            .Setup(r => r.FindBGTargetRangeAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((80.0, 160.0));

        var result = await _controller.GetCurrentTherapyState();

        var response = Assert.IsType<CurrentTherapyStateResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        response.Thresholds.VeryLow.Should().Be(54);
        response.Thresholds.Low.Should().Be(70);
        response.Thresholds.High.Should().Be(180);
        response.Thresholds.VeryHigh.Should().Be(250);
        response.Thresholds.TargetLow.Should().Be(80.0);
        response.Thresholds.TargetHigh.Should().Be(160.0);
    }

    [Fact]
    public async Task GetCurrentTherapyState_ProfileWithoutTargetSchedule_HasNoTargets()
    {
        _targetRangeResolver
            .Setup(r => r.FindBGTargetRangeAsync(It.IsAny<long>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((double Low, double High)?)null);

        var result = await _controller.GetCurrentTherapyState();

        var response = Assert.IsType<CurrentTherapyStateResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        response.Thresholds.TargetLow.Should().BeNull();
        response.Thresholds.TargetHigh.Should().BeNull();
    }

    [Fact]
    public async Task GetCurrentTherapyState_NoTargetScheduleAtAll_HasNoTargets()
    {
        var result = await _controller.GetCurrentTherapyState();

        var response = Assert.IsType<CurrentTherapyStateResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value);
        response.Thresholds.Low.Should().Be(70);
        response.Thresholds.TargetLow.Should().BeNull();
        response.Thresholds.TargetHigh.Should().BeNull();
    }

    private static readonly DateTime Now = DateTime.UtcNow;

    private static StateSpan PumpMode(PumpModeState state, TimeSpan startedAgo) => new()
    {
        Id = Guid.CreateVersion7().ToString(),
        Category = StateSpanCategory.PumpMode,
        State = state.ToString(),
        StartTimestamp = Now - startedAgo,
    };

    private void OpenSpans(params StateSpan[] spans)
    {
        _stateSpanService
            .Setup(s => s.GetStateSpansAsync(
                StateSpanCategory.PumpMode, It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), true, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StateSpanCategory? _, string? _, DateTime? _, DateTime? _, string? _, bool? _,
                    int count, int _, bool _, CancellationToken _) =>
                (IEnumerable<StateSpan>)[.. spans.Where(s => s.EndTimestamp is null).OrderByDescending(s => s.StartTimestamp).Take(count)]);
        PumpDeliveryStores.HoldPumpModeLikeTheRepository(_suspensionStore, spans);
    }

    private static StateSpan Closed(StateSpan span, TimeSpan endedAgo)
    {
        span.EndTimestamp = Now - endedAgo;
        return span;
    }

    private async Task<PumpModeState?> CurrentPumpMode() =>
        Assert.IsType<CurrentTherapyStateResponse>(
            Assert.IsType<OkObjectResult>((await _controller.GetCurrentTherapyState()).Result).Value).CurrentPumpMode;

    [Fact]
    public async Task CurrentPumpMode_ASuspensionNoDeliveryHasFollowed_IsSuspended()
    {
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3)), PumpMode(PumpModeState.Suspended, TimeSpan.FromMinutes(30)));

        (await CurrentPumpMode()).Should().Be(PumpModeState.Suspended);
    }

    [Fact]
    public async Task CurrentPumpMode_ATempBasalAboveZeroAfterTheSuspension_ReadsTheModeUnderIt()
    {
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3)), PumpMode(PumpModeState.Suspended, TimeSpan.FromMinutes(30)));
        PumpDeliveryStores.HoldTempBasals(_tempBasals, new TempBasal
        {
            StartTimestamp = Now.AddMinutes(-10),
            Rate = 0.8,
            Origin = TempBasalOrigin.Algorithm,
        });

        (await CurrentPumpMode()).Should().Be(PumpModeState.Automatic);
    }

    [Fact]
    public async Task CurrentPumpMode_ABolusAfterTheSuspension_ReadsTheModeUnderIt()
    {
        OpenSpans(PumpMode(PumpModeState.Manual, TimeSpan.FromHours(3)), PumpMode(PumpModeState.Suspended, TimeSpan.FromMinutes(30)));
        PumpDeliveryStores.HoldBoluses(_boluses, new Bolus { Timestamp = Now.AddMinutes(-10), Insulin = 1.5 });

        (await CurrentPumpMode()).Should().Be(PumpModeState.Manual);
    }

    [Fact]
    public async Task CurrentPumpMode_ADeliveryBeforeTheSuspensionStarted_LeavesItSuspended()
    {
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3)), PumpMode(PumpModeState.Suspended, TimeSpan.FromMinutes(30)));
        PumpDeliveryStores.HoldBoluses(_boluses, new Bolus { Timestamp = Now.AddMinutes(-45), Insulin = 1.5 });
        PumpDeliveryStores.HoldTempBasals(_tempBasals, new TempBasal
        {
            StartTimestamp = Now.AddMinutes(-45),
            Rate = 0.8,
            Origin = TempBasalOrigin.Algorithm,
        });

        (await CurrentPumpMode()).Should().Be(PumpModeState.Suspended);
    }

    [Fact]
    public async Task CurrentPumpMode_ATempBasalOfZeroAfterTheSuspension_LeavesItSuspended()
    {
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3)), PumpMode(PumpModeState.Suspended, TimeSpan.FromMinutes(30)));
        PumpDeliveryStores.HoldTempBasals(
            _tempBasals,
            new TempBasal { StartTimestamp = Now.AddMinutes(-20), Rate = 0, Origin = TempBasalOrigin.Algorithm },
            new TempBasal { StartTimestamp = Now.AddMinutes(-10), Rate = 0.8, Origin = TempBasalOrigin.Suspended });

        (await CurrentPumpMode()).Should().Be(PumpModeState.Suspended);
    }

    [Fact]
    public async Task CurrentPumpMode_ASuspensionPastItsCapWithNoDelivery_ReadsTheModeUnderIt()
    {
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromDays(3)), PumpMode(PumpModeState.Suspended, TimeSpan.FromHours(25)));

        (await CurrentPumpMode()).Should().Be(PumpModeState.Automatic);
    }

    [Fact]
    public async Task CurrentPumpMode_AnOldOpenSuspensionBehindANewerClosedOne_ReadsTheModeUnderIt()
    {
        OpenSpans(
            PumpMode(PumpModeState.Automatic, TimeSpan.FromDays(3)),
            PumpMode(PumpModeState.Suspended, TimeSpan.FromHours(30)),
            Closed(PumpMode(PumpModeState.Suspended, TimeSpan.FromHours(26)), TimeSpan.FromHours(25)));

        (await CurrentPumpMode()).Should().Be(PumpModeState.Automatic);
    }

    [Theory]
    [InlineData(false, PumpModeState.Suspended)]
    [InlineData(true, PumpModeState.Automatic)]
    public async Task CurrentPumpMode_TheNewestOpenSuspensionBehindThatOne_IsJudgedByTheRule(bool delivered, PumpModeState expected)
    {
        OpenSpans(
            PumpMode(PumpModeState.Automatic, TimeSpan.FromDays(3)),
            PumpMode(PumpModeState.Suspended, TimeSpan.FromHours(30)),
            Closed(PumpMode(PumpModeState.Suspended, TimeSpan.FromHours(26)), TimeSpan.FromHours(25)),
            PumpMode(PumpModeState.Suspended, TimeSpan.FromHours(3)));
        if (delivered)
            PumpDeliveryStores.HoldBoluses(_boluses, new Bolus { Timestamp = Now.AddMinutes(-10), Insulin = 1.5 });

        (await CurrentPumpMode()).Should().Be(expected);
    }

    [Fact]
    public async Task CurrentPumpMode_ASuspensionDatedAnHourAheadOfTheClock_IsSuspended()
    {
        OpenSpans(
            PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3)),
            PumpMode(PumpModeState.Suspended, TimeSpan.FromHours(-1)));

        (await CurrentPumpMode()).Should().Be(PumpModeState.Suspended);
    }

    [Fact]
    public async Task CurrentPumpMode_ACallerWithoutDevicesRead_ReadsNoPumpMode()
    {
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3)));
        var controller = CreateController(Scope.GlucoseRead, Scope.TherapyRead);

        var response = Assert.IsType<CurrentTherapyStateResponse>(
            Assert.IsType<OkObjectResult>((await controller.GetCurrentTherapyState()).Result).Value);

        response.CurrentPumpMode.Should().BeNull();
        _stateSpanService.Verify(s => s.GetStateSpansAsync(
            It.IsAny<StateSpanCategory?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
            It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CurrentPumpMode_ReadsOnlyTheNewestOpenSpans()
    {
        var stale = Enumerable.Range(0, 12)
            .Select(i => PumpMode(PumpModeState.Manual, TimeSpan.FromHours(10 + i)))
            .Append(PumpMode(PumpModeState.Suspended, TimeSpan.FromHours(1)));
        OpenSpans([PumpMode(PumpModeState.Automatic, TimeSpan.FromDays(30)), .. stale]);

        (await CurrentPumpMode()).Should().Be(PumpModeState.Suspended);
        _stateSpanService.Verify(s => s.GetStateSpansAsync(
            StateSpanCategory.PumpMode, It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
            It.IsAny<string?>(), true, It.Is<int>(c => c < 100), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CurrentPumpMode_AnEndedSuspensionWithNoModeUnderIt_IsNull()
    {
        OpenSpans(PumpMode(PumpModeState.Suspended, TimeSpan.FromMinutes(30)));
        PumpDeliveryStores.HoldBoluses(_boluses, new Bolus { Timestamp = Now.AddMinutes(-10), Insulin = 1.5 });

        (await CurrentPumpMode()).Should().BeNull();
    }

    [Fact]
    public async Task CurrentPumpMode_AnUnrecognisedStateOnTheLatestOpenSpan_IsNull()
    {
        OpenSpans(
            PumpMode(PumpModeState.Manual, TimeSpan.FromHours(3)),
            new StateSpan
            {
                Id = Guid.CreateVersion7().ToString(),
                Category = StateSpanCategory.PumpMode,
                State = "NotAModeWeKnow",
                StartTimestamp = Now.AddHours(-1),
            });

        (await CurrentPumpMode()).Should().BeNull();
    }

    [Fact]
    public async Task CurrentPumpMode_TwoOpenModesStartedTogether_ReadsTheOneWithTheHigherId()
    {
        var start = Now.AddHours(-2);
        OpenSpans(
            new StateSpan { Id = "00000000-0000-7000-8000-000000000002", Category = StateSpanCategory.PumpMode, State = nameof(PumpModeState.Manual), StartTimestamp = start },
            new StateSpan { Id = "00000000-0000-7000-8000-000000000001", Category = StateSpanCategory.PumpMode, State = nameof(PumpModeState.Automatic), StartTimestamp = start });

        (await CurrentPumpMode()).Should().Be(PumpModeState.Manual);
    }

    [Theory]
    [InlineData("suspended", false, PumpModeState.Suspended)]
    [InlineData("SuSpEnDeD", false, PumpModeState.Suspended)]
    [InlineData("suspended", true, PumpModeState.Automatic)]
    [InlineData("SuSpEnDeD", true, PumpModeState.Automatic)]
    public async Task CurrentPumpMode_ASuspensionInAnotherCase_IsSuspendedUntilADeliveryEndsIt(
        string state, bool delivered, PumpModeState expected)
    {
        var suspension = PumpMode(PumpModeState.Automatic, TimeSpan.FromMinutes(30));
        suspension.State = state;
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3)), suspension);
        if (delivered)
            PumpDeliveryStores.HoldBoluses(_boluses, new Bolus { Timestamp = Now.AddMinutes(-10), Insulin = 1.5 });

        (await CurrentPumpMode()).Should().Be(expected);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("8")]
    public async Task CurrentPumpMode_AStateOfOnlyDigits_IsNoMode(string state)
    {
        var numbered = PumpMode(PumpModeState.Automatic, TimeSpan.FromMinutes(30));
        numbered.State = state;
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3)), numbered);

        (await CurrentPumpMode()).Should().BeNull();
    }

    [Theory]
    [InlineData(" Suspended")]
    [InlineData("Suspended ")]
    [InlineData(" Manual")]
    public async Task CurrentPumpMode_APaddedState_IsNoMode(string state)
    {
        var padded = PumpMode(PumpModeState.Automatic, TimeSpan.FromMinutes(30));
        padded.State = state;
        OpenSpans(PumpMode(PumpModeState.Automatic, TimeSpan.FromHours(3)), padded);

        (await CurrentPumpMode()).Should().BeNull();
    }

    [Fact]
    public async Task CurrentPumpMode_AStateInAnyCase_IsRead()
    {
        OpenSpans(new StateSpan
        {
            Id = Guid.CreateVersion7().ToString(),
            Category = StateSpanCategory.PumpMode,
            State = "automatic",
            StartTimestamp = Now.AddHours(-1),
        });

        (await CurrentPumpMode()).Should().Be(PumpModeState.Automatic);
    }
}
