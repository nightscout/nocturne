using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Devices;
using Nocturne.API.Extensions;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Devices;

public class ApsSnapshotControllerEstimateTests
{
    private const long Minute = 60_000;
    private static readonly DateTime Run = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IApsSnapshotRepository> _snapshots = new();
    private readonly Mock<IEntryService> _entries = new();

    private static Entry Reading(double minutesBefore, double mgdl, string? side = null) => new()
    {
        Type = "sgv",
        Sgv = mgdl,
        Mills = Run.ToMills() - (long)(minutesBefore * Minute),
        OutsideSensorRange = side,
    };

    private static ApsSnapshot Snapshot(double? currentBg, int minutesAfter = 0, DateTime? start = null) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = Run.AddMinutes(minutesAfter),
        PredictedStartTimestamp = start,
        CurrentBg = currentBg,
    };

    private async Task<List<ApsSnapshot>> List(ApsSnapshot[] stored, Entry[] readings, params string[] scopes)
    {
        _snapshots
            .Setup(r => r.GetAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);
        _entries
            .Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EntryQuery q, CancellationToken _) => readings
                .Where(r => q.Type == "sgv" && r.Mills >= q.FromMills && r.Mills <= q.ToMills)
                .OrderByDescending(r => r.Mills).Take(q.Count));
        var result = await Controller(scopes).GetAll(null, null);
        return ((PaginatedResponse<ApsSnapshot>)((OkObjectResult)result.Result!).Value!).Data.ToList();
    }

    private ApsSnapshotController Controller(params string[] scopes)
    {
        var http = new DefaultHttpContext();
        http.SetGrantedScopes(new HashSet<string>(scopes));
        return new ApsSnapshotController(
            _snapshots.Object, Mock.Of<ILoopClosedLoopStamper>(), _entries.Object, NullLogger<ApsSnapshotController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    public static TheoryData<double?, Entry[], SensorRangeSide?, bool> Decisions => new()
    {
        { 401, [Reading(1, 401, "Above")], SensorRangeSide.Above, true },
        { 39, [Reading(1, 39, "below")], SensorRangeSide.Below, true },
        { 400.6, [Reading(1, 401, "Above")], SensorRangeSide.Above, true },
        // The loop recorded another value than the reading, so the reading is not what it used.
        { 380, [Reading(1, 401, "Above")], null, true },
        { null, [Reading(1, 401, "Above")], null, true },
        // Glucose was measured again, but the forecast still rests on the stand-in before it.
        { 390, [Reading(6, 401, "Above"), Reading(1, 390)], null, true },
        { 401, [Reading(6, 401, "Above"), Reading(1, 401)], null, true },
        { 401, [Reading(46, 401, "Above")], null, false },
        { 401, [Reading(45, 401, "Above")], SensorRangeSide.Above, true },
        // A loop can write its time to the whole second, just before the reading.
        { 401, [Reading(-0.5 / 60, 401, "Above")], SensorRangeSide.Above, true },
        { 401, [Reading(-1, 401, "Above")], null, false },
        { 180, [Reading(1, 180)], null, false },
        { 401, [], null, false },
    };

    [Theory]
    [MemberData(nameof(Decisions))]
    public async Task A_decision_says_when_its_glucose_and_its_forecast_come_from_a_stand_in(
        double? currentBg, Entry[] readings, SensorRangeSide? side, bool estimate)
    {
        var snapshot = (await List([Snapshot(currentBg)], readings, Scope.DevicesRead, Scope.GlucoseRead)).Single();

        snapshot.CurrentBgOutsideSensorRange.Should().Be(side);
        snapshot.ForecastIsEstimate.Should().Be(estimate);
    }

    [Fact]
    public async Task Each_decision_of_a_list_is_judged_by_its_own_time_over_one_read()
    {
        var read = await List(
            [Snapshot(401), Snapshot(200, minutesAfter: 60), Snapshot(401, minutesAfter: 60, start: Run)],
            [Reading(1, 401, "Above"), Reading(-59, 200)],
            Scope.DevicesRead, Scope.GlucoseRead);

        read.Select(s => (s.CurrentBgOutsideSensorRange, s.ForecastIsEstimate)).Should().Equal(
            (SensorRangeSide.Above, true), (null, false), (SensorRangeSide.Above, true));
        _entries.Verify(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task The_readings_of_a_long_gap_between_decisions_are_not_read()
    {
        const int day = 24 * 60;
        var asked = new List<EntryQuery>();
        var stored = new[] { Snapshot(401, minutesAfter: 900 * day), Snapshot(401), Snapshot(200, minutesAfter: day) };

        var read = await List(stored, [Reading(1, 401, "Above"), Reading(1 - 900 * day, 401, "Above")], Scope.DevicesRead, Scope.GlucoseRead);
        _entries.Invocations.ToList().ForEach(i => asked.Add((EntryQuery)i.Arguments[0]));

        read.Select(s => s.ForecastIsEstimate).Should().Equal(true, true, false);
        asked.Select(q => (q.ToMills - q.FromMills) / Minute).Should().Equal(day + 45, 45);
    }

    [Fact]
    public async Task A_caller_without_the_glucose_scope_is_not_told_and_no_reading_is_read()
    {
        var snapshot = (await List([Snapshot(401)], [Reading(1, 401, "Above")], Scope.DevicesRead)).Single();

        snapshot.CurrentBgOutsideSensorRange.Should().BeNull();
        snapshot.ForecastIsEstimate.Should().BeFalse();
        _entries.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task One_decision_read_by_its_id_is_marked_too()
    {
        var stored = Snapshot(401);
        _snapshots.Setup(r => r.GetByIdAsync(stored.Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Reading(1, 401, "Above")]);

        await Controller(Scope.DevicesRead, Scope.GlucoseRead).GetById(stored.Id);

        stored.ForecastIsEstimate.Should().BeTrue();
    }

    [Fact]
    public async Task Decisions_are_returned_unmarked_when_the_readings_cannot_be_read()
    {
        var stored = Snapshot(401);
        _snapshots.Setup(r => r.GetByIdAsync(stored.Id, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        _entries.Setup(e => e.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NpgsqlException("down"));

        var result = await Controller(Scope.DevicesRead, Scope.GlucoseRead).GetById(stored.Id);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(stored);
        stored.ForecastIsEstimate.Should().BeFalse();
    }
}
