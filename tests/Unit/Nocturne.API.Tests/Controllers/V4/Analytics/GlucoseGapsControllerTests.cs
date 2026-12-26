using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>The endpoint with its real service over a mocked repository.</summary>
[Trait("Category", "Unit")]
public class GlucoseGapsControllerTests
{
    private static readonly DateTime Now = new(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly Mock<ISensorGlucoseRepository> _glucose = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(Now));

    private GlucoseGapsController Controller(bool clamped = false)
    {
        var service = new GlucoseGapsService(
            _glucose.Object,
            new ImportedHistory(_glucose.Object, Mock.Of<IOAuthGrantRepository>(), TestTenantCache.Create()),
            _time);
        var http = new DefaultHttpContext();
        if (clamped)
            http.RequestServices = TestRequestServices.HistoryClamped();
        return new GlucoseGapsController(service, _time) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private void Stored(DateTime firstArrival, params GlucoseArrival[] arrivals)
    {
        _glucose.Setup(g => g.GetArrivalsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, CancellationToken _) =>
                arrivals.Where(a => a.Reading.Timestamp >= from && a.Reading.Timestamp < to).ToList());
        _glucose.Setup(g => g.GetStreamFirstArrivalsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new GlucoseStreamArrival(null, "xdrip", null, firstArrival)]);
    }

    private static GlucoseArrival Reading(DateTime at, DateTime arrivedAt) =>
        new(new GlucoseStreamReading(Guid.NewGuid(), at, null, "xdrip", null), arrivedAt, null, IsCanonical: true);

    private static GlucoseGapsReport ReportOf(ActionResult<GlucoseGapsReport> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GlucoseGapsReport>().Subject;

    [Fact]
    public async Task Readings_from_before_the_connections_first_arrival_are_imported_history()
    {
        var connected = Start.AddDays(1);
        Stored(connected, [.. Enumerable.Range(0, 2 * 288)
            .Select(i => Start.AddMinutes(5 * i))
            .Select(at => Reading(at, at < connected ? connected : at.AddMinutes(1)))]);

        var report = ReportOf(await Controller().GetGlucoseGaps(Start, Start.AddDays(2)));

        report.KnownFromMills.Should().Be(connected.AddMinutes(-10).ToMills(), "that reading was not late");
        report.CoverageAtTheTimePercent.Should().BeApproximately(100, 1e-9);
        report.Gaps.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_limited_to_the_last_24_hours_gets_no_gap_for_what_is_hidden_from_it()
    {
        Stored(Start, [.. Enumerable.Range(0, 288)
            .Select(i => Now.AddHours(-24).AddMinutes(5 * i))
            .Select(at => Reading(at, at.AddMinutes(1)))]);

        var report = ReportOf(await Controller(clamped: true).GetGlucoseGaps(Start, Now));

        report.CoverageNowPercent.Should().BeApproximately(100, 1e-9);
        report.Gaps.Should().BeEmpty();
        ReportOf(await Controller().GetGlucoseGaps(Start, Now)).Gaps.Should().ContainSingle();
    }

    [Fact]
    public async Task A_window_wholly_before_the_last_24_hours_is_empty_for_a_limited_caller()
    {
        Stored(Start, Reading(Start.AddHours(1), Start.AddHours(1)));

        ReportOf(await Controller(clamped: true).GetGlucoseGaps(Start, Start.AddDays(1))).CoverageNowPercent.Should().BeNull();
    }

    [Fact]
    public async Task An_empty_and_an_overlong_window_are_refused()
    {
        foreach (var end in new[] { Start, Start.AddDays(V4ReadLimits.MaxDateSpanDays + 1) })
            (await Controller().GetGlucoseGaps(Start, end)).Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        _glucose.VerifyNoOtherCalls();
    }

    [Fact]
    public void It_needs_an_account_that_may_read_glucose()
    {
        typeof(GlucoseGapsController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false).Should().ContainSingle();
        typeof(GlucoseGapsController).GetCustomAttributes(typeof(RequireScopeAttribute), inherit: false).Cast<RequireScopeAttribute>()
            .Should().ContainSingle().Which.Scopes.Should().Equal(Scope.GlucoseRead);
    }
}
