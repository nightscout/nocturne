using Microsoft.AspNetCore.Http;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Extensions;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// Tests the controller's guard rails — window, tolerance and device validation — and that a
/// valid request echoes the devices and window it compared.
/// </summary>
public class CgmComparisonControllerTests
{
    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly Mock<IPatientDeviceRepository> _devices = new();
    private readonly CgmComparisonController _controller;

    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime WinterStart = new(2025, 11, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = new(2026, 1, 15, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Guid DeviceA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid DeviceB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public CgmComparisonControllerTests()
    {
        _controller = new CgmComparisonController(_glucose.Object, _devices.Object, TenantClockDoubles.In("Europe/London"))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        _controller.HttpContext.SetGrantedScopes(Scope.Normalize([Scope.ReportsRead, Scope.GlucoseRead]));
    }

    private void RegisterDevice(Guid id, string model, DeviceCategory category = DeviceCategory.CGM) =>
        _devices
            .Setup(d => d.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientDevice { Id = id, Model = model, DeviceCategory = category });

    private void RegisterReadings(Guid patientDeviceId, params (double Minutes, double Mgdl)[] readings) =>
        _glucose
            .Setup(g => g.GetForAnalyticsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(),
                It.Is<Guid?>(id => id == patientDeviceId), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync(readings.Select(r => new SensorGlucose
            {
                Timestamp = Start.AddMinutes(r.Minutes),
                Mgdl = r.Mgdl,
            }));

    private static ProblemDetails ProblemOf(ActionResult<CgmComparisonResult> result, int statusCode)
    {
        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(statusCode);
        return objectResult.Value.Should().BeOfType<ProblemDetails>().Subject;
    }

    private void VerifyNoRead() =>
        _glucose.Verify(g => g.GetForAnalyticsAsync(
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()),
            Times.Never);

    [Fact]
    public async Task Compare_carries_the_matched_readings_only_with_the_glucose_scope()
    {
        RegisterTwoCgms();
        var read = (await _controller.Compare(DeviceA, DeviceB, Start, End)).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CgmComparisonResult>().Subject;
        _controller.HttpContext.SetGrantedScopes(Scope.Normalize([Scope.ReportsRead]));

        var narrowed = (await _controller.Compare(DeviceA, DeviceB, Start, End)).Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CgmComparisonResult>().Subject;

        read.Pairs.Should().ContainSingle();
        narrowed.Pairs.Should().BeEmpty();
        narrowed.Metrics.Should().BeEquivalentTo(read.Metrics);
        narrowed.ReadingCountA.Should().Be(1);
    }

    [Fact]
    public async Task Compare_with_missing_dates_returns_bad_request_without_reading()
    {
        var result = await _controller.Compare(DeviceA, DeviceB, default, default);

        ProblemOf(result, 400);
        VerifyNoRead();
    }

    [Fact]
    public async Task Compare_with_end_not_after_start_returns_bad_request()
    {
        var result = await _controller.Compare(DeviceA, DeviceB, End, Start);

        ProblemOf(result, 400);
        VerifyNoRead();
    }

    [Fact]
    public async Task Compare_with_a_range_over_the_analytics_cap_returns_bad_request()
    {
        var result = await _controller.Compare(
            DeviceA, DeviceB, WinterStart, WinterStart.AddDays(V4ReadLimits.MaxAnalyticsSpanDays));

        ProblemOf(result, 400).Detail.Should().Be($"Date range must not exceed {V4ReadLimits.MaxAnalyticsSpanDays} days.");
        VerifyNoRead();
    }

    [Fact]
    public async Task Compare_accepts_a_range_of_exactly_the_analytics_cap()
    {
        RegisterTwoCgms();

        var result = await _controller.Compare(
            DeviceA, DeviceB, WinterStart, WinterStart.AddDays(V4ReadLimits.MaxAnalyticsSpanDays).AddMilliseconds(-1));

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Compare_accepts_the_widest_preset_across_a_fall_back()
    {
        RegisterTwoCgms();

        var result = await _controller.Compare(
            DeviceA, DeviceB, new DateTime(2026, 7, 31, 23, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 29, 23, 59, 59, 999, DateTimeKind.Utc));

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Compare_accepts_the_widest_preset_across_a_spring_forward()
    {
        RegisterTwoCgms();

        var result = await _controller.Compare(
            DeviceA, DeviceB, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 5, 29, 22, 59, 59, 999, DateTimeKind.Utc));

        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Compare_refuses_91_local_days_across_a_fall_back()
    {
        var result = await _controller.Compare(
            DeviceA, DeviceB, new DateTime(2026, 7, 31, 23, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 30, 23, 59, 59, 999, DateTimeKind.Utc));

        ProblemOf(result, 400).Detail.Should().Be($"Date range must not exceed {V4ReadLimits.MaxAnalyticsSpanDays} days.");
        VerifyNoRead();
    }

    [Fact]
    public async Task Compare_counts_utc_days_when_the_tenant_has_no_zone()
    {
        var controller = new CgmComparisonController(_glucose.Object, _devices.Object, TenantClockDoubles.In(null))
        {
            ControllerContext = _controller.ControllerContext,
        };
        RegisterTwoCgms();

        var accepted = await controller.Compare(
            DeviceA, DeviceB, WinterStart, WinterStart.AddDays(V4ReadLimits.MaxAnalyticsSpanDays).AddMilliseconds(-1));
        var refused = await controller.Compare(
            DeviceA, DeviceB, WinterStart, WinterStart.AddDays(V4ReadLimits.MaxAnalyticsSpanDays));

        accepted.Result.Should().BeOfType<OkObjectResult>();
        ProblemOf(refused, 400);
    }

    private void RegisterTwoCgms()
    {
        RegisterDevice(DeviceA, "Sensor A");
        RegisterDevice(DeviceB, "Sensor B");
        RegisterReadings(DeviceA, (0, 100));
        RegisterReadings(DeviceB, (1, 104));
    }

    [Fact]
    public async Task Compare_with_the_same_device_on_both_sides_returns_bad_request()
    {
        var result = await _controller.Compare(DeviceA, DeviceA, Start, End);

        ProblemOf(result, 400).Detail.Should().Be("deviceAId and deviceBId must be different devices.");
        VerifyNoRead();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(30.01)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task Compare_with_a_tolerance_outside_the_allowed_band_returns_bad_request(double tolerance)
    {
        var result = await _controller.Compare(DeviceA, DeviceB, Start, End, tolerance);

        ProblemOf(result, 400);
        VerifyNoRead();
    }

    [Fact]
    public async Task Compare_with_an_unregistered_device_returns_not_found()
    {
        RegisterDevice(DeviceA, "Sensor A");
        _devices
            .Setup(d => d.GetByIdAsync(DeviceB, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PatientDevice?)null);

        var result = await _controller.Compare(DeviceA, DeviceB, Start, End);

        ProblemOf(result, 404).Detail.Should().Be("One or both devices were not found.");
        VerifyNoRead();
    }

    [Fact]
    public async Task Compare_with_a_non_cgm_device_returns_bad_request()
    {
        RegisterDevice(DeviceA, "Sensor A");
        RegisterDevice(DeviceB, "Omnipod 5", DeviceCategory.InsulinPump);

        var result = await _controller.Compare(DeviceA, DeviceB, Start, End);

        ProblemOf(result, 400);
        VerifyNoRead();
    }

    [Fact]
    public async Task Compare_echoes_the_devices_and_window_it_compared()
    {
        RegisterDevice(DeviceA, "Sensor A");
        RegisterDevice(DeviceB, "Sensor B");
        RegisterReadings(DeviceA, (0, 110), (5, 120), (60, 130));
        RegisterReadings(DeviceB, (1, 100), (6, 100));

        var result = await _controller.Compare(DeviceA, DeviceB, Start, End);

        var payload = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CgmComparisonResult>().Subject;

        payload.DeviceAId.Should().Be(DeviceA);
        payload.DeviceAName.Should().Be("Sensor A");
        payload.DeviceBId.Should().Be(DeviceB);
        payload.DeviceBName.Should().Be("Sensor B");
        payload.StartDate.Should().Be(Start);
        payload.EndDate.Should().Be(End);
        payload.ToleranceMinutes.Should().Be(5);
        payload.ReadingCountA.Should().Be(3);
        payload.ReadingCountB.Should().Be(2);
        payload.Pairs.Should().HaveCount(2);
        payload.UnpairedCountA.Should().Be(1);
        payload.UnpairedCountB.Should().Be(0);
        payload.Metrics!.PairCount.Should().Be(2);
        payload.Metrics.MeanAbsoluteDifferenceMgdl.Should().Be(15);
    }

    [Fact]
    public async Task Compare_omits_the_metrics_when_nothing_paired()
    {
        RegisterDevice(DeviceA, "Sensor A");
        RegisterDevice(DeviceB, "Sensor B");
        RegisterReadings(DeviceA, (0, 110));
        RegisterReadings(DeviceB, (60, 100));

        var result = await _controller.Compare(DeviceA, DeviceB, Start, End);

        var payload = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CgmComparisonResult>().Subject;

        payload.Pairs.Should().BeEmpty();
        payload.Metrics.Should().BeNull();
    }

    [Fact]
    public async Task Compare_normalizes_unspecified_kind_dates_to_utc()
    {
        RegisterDevice(DeviceA, "Sensor A");
        RegisterDevice(DeviceB, "Sensor B");
        RegisterReadings(DeviceA, (0, 100));
        RegisterReadings(DeviceB, (1, 104));

        var result = await _controller.Compare(
            DeviceA, DeviceB,
            DateTime.SpecifyKind(Start, DateTimeKind.Unspecified),
            DateTime.SpecifyKind(End, DateTimeKind.Unspecified));

        var payload = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CgmComparisonResult>().Subject;

        payload.StartDate.Kind.Should().Be(DateTimeKind.Utc);
        payload.EndDate.Kind.Should().Be(DateTimeKind.Utc);
    }
}
