using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Controllers.V4;
using Nocturne.API.Controllers.V4.Sleep;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Sleep.Report;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Sleep;

/// <summary>
/// The heart rate, HRV, blood oxygen and breathing rate of a sleep session belong to the heart rate scope,
/// on the session and on its samples.
/// </summary>
[Trait("Category", "Unit")]
public class SleepBodyFiguresTests
{
    private static readonly DateTime Night = new(2026, 12, 1, 22, 0, 0, DateTimeKind.Utc);
    private readonly Mock<ISleepService> _sleep = new();
    private readonly Mock<ISleepReportService> _reports = new();

    private SleepController Controller(params string[] scopes) =>
        new(_sleep.Object) { ControllerContext = Granted(scopes) };

    private SleepReportController Reports(bool mayRead) =>
        new(_reports.Object, TenantClockDoubles.In("Europe/London"))
        {
            ControllerContext = mayRead
                ? Granted(Scope.SleepRead, Scope.GlucoseRead, Scope.HeartRateRead)
                : Granted(Scope.SleepRead, Scope.GlucoseRead),
        };

    private static ControllerContext Granted(params string[] scopes)
    {
        var http = new DefaultHttpContext();
        http.Items["GrantedScopes"] = Scope.Normalize(scopes);
        return new ControllerContext { HttpContext = http };
    }

    private static SleepSession Stored() => new()
    {
        SleepScore = 80,
        AvgHeartRate = 55,
        MinHeartRate = 47,
        AvgHrv = 60,
        AvgSpo2 = 97,
        AvgBreathRate = 14,
        BiometricSamples = [new() { Timestamp = Night, HeartRate = 50, Hrv = 61, Spo2 = 98, RespirationRate = 13, Movement = 2 }],
    };

    private static void ShouldHoldTheFigures(SleepSession session, bool held)
    {
        var sample = session.BiometricSamples.Should().ContainSingle().Subject;
        float?[] figures =
        [
            session.AvgHeartRate, session.MinHeartRate, session.AvgHrv, session.AvgSpo2, session.AvgBreathRate,
            sample.HeartRate, sample.Hrv, sample.Spo2, sample.RespirationRate,
        ];

        if (held)
            figures.Should().Equal(55, 47, 60, 97, 14, 50, 61, 98, 13);
        else
            figures.Should().OnlyContain(figure => figure == null);
        session.SleepScore.Should().Be(80);
        sample.Movement.Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASessionIsReadWithItsBodyFiguresOnlyUnderTheHeartRateScope(bool mayRead)
    {
        _sleep.Setup(s => s.GetSessionByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(Stored);
        _sleep.Setup(s => s.GetSessionsAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<SleepSessionType?>(), It.IsAny<SleepSource?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [Stored()]);
        var controller = mayRead ? Controller(Scope.SleepRead, Scope.HeartRateRead) : Controller(Scope.SleepRead);

        var one = (await controller.GetSession(Guid.CreateVersion7())).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SleepSession>().Subject;
        var listed = (await controller.GetSessions()).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PaginatedResponse<SleepSession>>().Subject;

        ShouldHoldTheFigures(one, mayRead);
        ShouldHoldTheFigures(listed.Data.Should().ContainSingle().Subject, mayRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReportOfANightHoldsTheBodyFiguresOnlyUnderTheHeartRateScope(bool mayRead)
    {
        _reports.Setup(s => s.GetSingleNightReportAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SleepSingleNightReport { Session = Stored() });

        var report = (await Reports(mayRead).GetSingleNight(Guid.CreateVersion7())).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SleepSingleNightReport>().Subject;

        ShouldHoldTheFigures(report.Session, mayRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReportOfADateHoldsTheBodyFiguresOnlyUnderTheHeartRateScope(bool mayRead)
    {
        _reports.Setup(s => s.GetSingleNightReportByDateAsync(It.IsAny<DateOnly>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SleepSingleNightReport { Session = Stored() });

        var report = (await Reports(mayRead).GetSingleNightByDate("2026-12-01")).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SleepSingleNightReport>().Subject;

        ShouldHoldTheFigures(report.Session, mayRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTrendsHoldTheHrvOnlyUnderTheHeartRateScope(bool mayRead)
    {
        _reports.Setup(s => s.GetTrendsReportAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<SleepSource?>(), It.IsAny<TimeZoneInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SleepTrendsReport
            {
                Nights = [new() { SleepScore = 80, HrvMeanMs = 60 }],
                Summary = new() { MeanScore = 80, MeanHrvMs = 60 },
            });

        var report = (await Reports(mayRead).GetTrends(Night, Night.AddDays(3))).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SleepTrendsReport>().Subject;

        var night = report.Nights.Should().ContainSingle().Subject;
        (night.SleepScore, report.Summary.MeanScore).Should().Be((80, 80));
        (night.HrvMeanMs, report.Summary.MeanHrvMs).Should().Be(mayRead ? (60, 60) : (null, null));
    }

    [Fact]
    public async Task AnUpdateByACallerWhoIsNotShownThem_KeepsTheStoredFigures()
    {
        SleepSession? written = null;
        _sleep.Setup(s => s.GetSessionByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(Stored);
        _sleep.Setup(s => s.UpdateSessionAsync(It.IsAny<Guid>(), It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, SleepSession sent, CancellationToken _) =>
            {
                written = Copy(sent);
                return sent;
            });
        var controller = Controller(Scope.SleepReadWrite);
        var id = Guid.CreateVersion7();
        var read = (SleepSession)((OkObjectResult)(await controller.GetSession(id)).Result!).Value!;

        var answer = (await controller.UpdateSession(id, read)).Result
            .Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<SleepSession>().Subject;

        ShouldHoldTheFigures(written!, held: true);
        ShouldHoldTheFigures(answer, held: false);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ACreateOverAStoredSessionByACallerWhoIsNotShownThem_KeepsTheStoredFigures(bool bulk, bool bySourceRecord)
    {
        SleepSession? written = null;
        var id = Guid.CreateVersion7();
        if (bySourceRecord)
            _sleep.Setup(s => s.GetSessionBySourceRecordAsync(SleepSource.Fitbit, "night-1", It.IsAny<CancellationToken>())).ReturnsAsync(Stored);
        else
            _sleep.Setup(s => s.GetSessionByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(Stored);
        _sleep.Setup(s => s.UpsertSessionAsync(It.IsAny<SleepSession>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SleepSession sent, CancellationToken _) =>
            {
                written = Copy(sent);
                return sent;
            });
        var sent = new SleepSession
        {
            Id = bySourceRecord ? null : id.ToString(),
            Source = SleepSource.Fitbit,
            OriginalId = bySourceRecord ? "night-1" : null,
            SleepScore = 80,
            BiometricSamples = [new() { Timestamp = Night, Movement = 2 }],
        };

        var controller = Controller(Scope.SleepReadWrite);
        var answer = bulk
            ? (await controller.CreateSessionsBulk([sent])).Result.Should().BeOfType<ObjectResult>()
                .Which.Value.Should().BeOfType<SleepSession[]>().Which.Should().ContainSingle().Subject
            : (await controller.CreateSession(sent)).Result.Should().BeOfType<CreatedAtActionResult>()
                .Which.Value.Should().BeOfType<SleepSession>().Subject;

        ShouldHoldTheFigures(written!, held: true);
        ShouldHoldTheFigures(answer, held: false);
    }

    private static SleepSession Copy(SleepSession session) =>
        System.Text.Json.JsonSerializer.Deserialize<SleepSession>(System.Text.Json.JsonSerializer.Serialize(session))!;
}
