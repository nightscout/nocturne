using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Glucose;

public class ProfileSnapshotServiceTests
{
    private const long Hour = 3_600_000L;
    private const long Day = 24 * Hour;

    private const double FallbackLow = 70.0;
    private const double FallbackHigh = 180.0;

    private static readonly DateTimeOffset Midnight = new(2024, 1, 15, 0, 0, 0, TimeSpan.Zero);

    private readonly Mock<ITherapyTimelineResolver> _timeline = new();
    private readonly Mock<IBasalSegmentService> _basal = MockBasalSegments.Of(Entry(0, 1.0));
    private readonly Mock<ITargetRangeResolver> _targetRange = new();
    private readonly Mock<ITherapySettingsResolver> _therapySettings = new();
    private readonly Mock<IPatientInsulinRepository> _insulins = new();
    private readonly FakeTimeProvider _clock = new(Midnight);
    private readonly ProfileSnapshotService _sut;

    private readonly long _now = Midnight.ToUnixTimeMilliseconds();

    public ProfileSnapshotServiceTests()
    {
        _therapySettings.Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _therapySettings
            .Setup(r => r.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(5.0);
        GivenStoredTargets(_ => (100.0, 120.0));
        _insulins.Setup(r => r.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientInsulin { Peak = 60, Curve = "ultra-rapid", Dia = 5.0 });

        _sut = new ProfileSnapshotService(
            _timeline.Object,
            _basal.Object,
            _targetRange.Object,
            _therapySettings.Object,
            _insulins.Object,
            _clock,
            NullLogger<ProfileSnapshotService>.Instance);
    }

    private static ScheduleEntry Entry(int seconds, double value) => new() { TimeAsSeconds = seconds, Value = value };

    private static TherapySnapshot Snapshot(
        double dia = 5.0,
        double? ccpPercentage = null,
        long ccpTimeshiftMs = 0,
        TimeZoneInfo? timezone = null,
        IEnumerable<ScheduleEntry>? sens = null,
        IEnumerable<ScheduleEntry>? carb = null) =>
        new(dia, 30.0, timezone, ccpPercentage, ccpTimeshiftMs,
            sens ?? new[] { Entry(0, 50.0) },
            carb ?? new[] { Entry(0, 10.0) });

    private void GivenSchedule(Func<long, long, List<BasalSegment>> segments) =>
        _basal.Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns((long from, long to, CancellationToken _) => segments(from, to).ToAsyncEnumerable());

    private void GivenStoredTargets(Func<long, (double Low, double High)?> targetsAt) =>
        _targetRange.Setup(r => r.FindBGTargetRangeAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, string? _, CancellationToken _) => targetsAt(t));

    private void GivenTimeline(params TherapySegment[] segments) =>
        _timeline.Setup(r => r.BuildAsync(_now, _now + Day, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TherapyTimeline(segments));

    [Fact]
    public async Task FlatProfile_EmitsSingleSegmentSpanningTheWindow()
    {
        GivenTimeline(new TherapySegment(_now, _now + Day, Snapshot()));

        var result = (await _sut.BuildAsync(null))!;

        result.FetchedAtMills.Should().Be(_now);
        result.Segments.Should().ContainSingle();
        var seg = result.Segments[0];
        seg.StartMills.Should().Be(_now);
        seg.EndMills.Should().Be(_now + Day);
        seg.Dia.Should().Be(5.0);
        seg.Sens.Should().Be(50.0);
        seg.CarbRatio.Should().Be(10.0);
        seg.Basal.Should().Be(1.0);
        seg.MinBg.Should().Be(100.0);
        seg.MaxBg.Should().Be(120.0);
        seg.Peak.Should().Be(60);
        seg.Curve.Should().Be("ultra-rapid");
    }

    [Fact]
    public async Task IntraDayBasalChange_CoalescesToDistinctStatesNotEveryMinute()
    {
        GivenSchedule((from, to) => MockBasalSegments.Over(from, to, [Entry(0, 0.8), Entry(6 * 3600, 1.0)]));
        GivenTimeline(new TherapySegment(_now, _now + Day, Snapshot()));

        var result = (await _sut.BuildAsync(null))!;

        result.Segments.Should().HaveCount(2);
        result.Segments[0].StartMills.Should().Be(_now);
        result.Segments[0].EndMills.Should().Be(_now + 6 * Hour);
        result.Segments[0].Basal.Should().Be(0.8);
        result.Segments[1].StartMills.Should().Be(_now + 6 * Hour);
        result.Segments[1].EndMills.Should().Be(_now + Day);
        result.Segments[1].Basal.Should().Be(1.0);
    }

    [Fact]
    public async Task SegmentsAreContiguousAndCoverTheFullWindow()
    {
        GivenSchedule((from, to) => MockBasalSegments.Over(from, to, [Entry(0, 0.8), Entry(6 * 3600, 1.0), Entry(18 * 3600, 0.6)]));
        var sens = new[] { Entry(0, 45.0), Entry(12 * 3600, 55.0) };
        GivenTimeline(new TherapySegment(_now, _now + Day, Snapshot(sens: sens)));

        var result = (await _sut.BuildAsync(null))!;

        result.Segments[0].StartMills.Should().Be(_now);
        result.Segments[^1].EndMills.Should().Be(_now + Day);
        for (var i = 1; i < result.Segments.Count; i++)
            result.Segments[i].StartMills.Should().Be(result.Segments[i - 1].EndMills);
    }

    [Fact]
    public async Task CcpActive_ScalesSensCarbInverse_ButNotTargets()
    {
        GivenTimeline(new TherapySegment(_now, _now + Day, Snapshot(ccpPercentage: 200)));

        var result = (await _sut.BuildAsync(null))!;

        var seg = result.Segments.Should().ContainSingle().Subject;
        seg.Sens.Should().Be(25.0);
        seg.CarbRatio.Should().Be(5.0);
        seg.MinBg.Should().Be(100.0);
        seg.MaxBg.Should().Be(120.0);
    }

    [Fact]
    public async Task ProfileSwitchInWindow_ProducesGroupsWithDistinctTargetsPerSide()
    {
        var split = _now + 8 * Hour;
        _timeline.Setup(r => r.BuildAsync(_now, _now + Day, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TherapyTimeline(new[]
            {
                new TherapySegment(_now, split, Snapshot()),
                new TherapySegment(split, _now + Day, Snapshot()),
            }));
        GivenStoredTargets(t => t >= split ? (110.0, 120.0) : (100.0, 120.0));

        var result = (await _sut.BuildAsync(null))!;

        result.Segments.Should().HaveCount(2);
        result.Segments[0].MinBg.Should().Be(100.0);
        result.Segments[1].MinBg.Should().Be(110.0);
        result.Segments[1].StartMills.Should().Be(split);
    }

    [Fact]
    public async Task NoData_EmitsSingleDefaultSegmentMatchingPredictionServiceDefaults()
    {
        _therapySettings.Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        GivenSchedule((_, _) => []);
        _insulins.Setup(r => r.GetPrimaryBolusInsulinAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientInsulin { Dia = 4.0 });
        _therapySettings
            .Setup(r => r.GetDIAAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4.0);

        var result = (await _sut.BuildAsync(null))!;

        var seg = result.Segments.Should().ContainSingle().Subject;
        seg.StartMills.Should().Be(_now);
        seg.EndMills.Should().Be(_now + Day);
        seg.Dia.Should().Be(4.0);
        seg.Basal.Should().Be(0);
        seg.Sens.Should().Be(50.0);
        seg.CarbRatio.Should().Be(10.0);
        seg.MinBg.Should().Be(100.0);
        seg.MaxBg.Should().Be(120.0);
        seg.Peak.Should().Be(75);
        seg.Curve.Should().Be("rapid-acting");
        seg.DefaultTargets.Should().BeTrue();
        result.UsesDefaults.Should().BeTrue();
        _timeline.Verify(r => r.BuildAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TherapyDataWithATargetSchedule_MarksNeitherTheSnapshotNorTheSegmentAsDefaults()
    {
        GivenTimeline(new TherapySegment(_now, _now + Day, Snapshot()));

        var result = (await _sut.BuildAsync(null))!;

        result.UsesDefaults.Should().BeFalse();
        result.Segments.Should().ContainSingle().Which.DefaultTargets.Should().BeFalse();
    }

    [Fact]
    public async Task TherapyDataWithoutATargetSchedule_EmitsTheFallbackTargetsMarkedAsDefaultsOnly()
    {
        GivenStoredTargets(_ => null);
        GivenTimeline(new TherapySegment(_now, _now + Day, Snapshot()));

        var result = (await _sut.BuildAsync(null))!;

        result.UsesDefaults.Should().BeFalse();
        var seg = result.Segments.Should().ContainSingle().Subject;
        seg.DefaultTargets.Should().BeTrue();
        seg.MinBg.Should().Be(FallbackLow);
        seg.MaxBg.Should().Be(FallbackHigh);
        seg.Sens.Should().Be(50.0);
    }

    [Fact]
    public async Task ChangeBetweenStoredAndFallbackTargets_StartsANewSegmentEvenWhenTheNumbersMatch()
    {
        var split = _now + 8 * Hour;
        GivenStoredTargets(t => t >= split ? null : (FallbackLow, FallbackHigh));
        GivenTimeline(new TherapySegment(_now, _now + Day, Snapshot()));

        var result = (await _sut.BuildAsync(null))!;

        result.Segments.Should().HaveCount(2);
        result.Segments[0].DefaultTargets.Should().BeFalse();
        result.Segments[1].DefaultTargets.Should().BeTrue();
        result.Segments[1].StartMills.Should().Be(split);
    }

    [Fact]
    public async Task NoData_TakesTheDiaTheResolverGives()
    {
        _therapySettings.Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _therapySettings
            .Setup(r => r.GetDIAAsync(_now, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(4.5);

        var result = (await _sut.BuildAsync(null))!;

        result.Segments.Should().ContainSingle().Which.Dia.Should().Be(4.5);
    }

    [Fact]
    public async Task NoTherapySettingsAndNoInsulin_SendsNoSnapshot()
    {
        var sut = new ProfileSnapshotService(
            _timeline.Object,
            _basal.Object,
            _targetRange.Object,
            UnsetTherapySettings(hasData: false),
            Mock.Of<IPatientInsulinRepository>(),
            _clock,
            NullLogger<ProfileSnapshotService>.Instance);

        var result = await sut.BuildAsync(null);

        result.Should().BeNull();
        _timeline.Verify(r => r.BuildAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TherapySettingsWithNoDiaAndNoInsulin_SendsNoSnapshot()
    {
        var sut = new ProfileSnapshotService(
            _timeline.Object,
            _basal.Object,
            _targetRange.Object,
            UnsetTherapySettings(hasData: true),
            Mock.Of<IPatientInsulinRepository>(),
            _clock,
            NullLogger<ProfileSnapshotService>.Instance);
        GivenTimeline(new TherapySegment(_now, _now + Day, new TherapySnapshot(
            null, 30.0, null, null, 0, [Entry(0, 50.0)], [Entry(0, 10.0)])));

        var result = await sut.BuildAsync(null);

        result.Should().BeNull();
    }

    [Fact]
    public async Task AProfileSwitchToOneWithNoDia_SendsNoSnapshot()
    {
        var split = _now + 8 * Hour;
        _timeline.Setup(r => r.BuildAsync(_now, _now + Day, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TherapyTimeline(new[]
            {
                new TherapySegment(_now, split, Snapshot()),
                new TherapySegment(split, _now + Day, new TherapySnapshot(
                    null, 30.0, null, null, 0, [Entry(0, 50.0)], [Entry(0, 10.0)])),
            }));

        var result = await _sut.BuildAsync(null);

        result.Should().BeNull();
    }

    /// <summary>A resolver with nothing set up, as one with no DIA set answers.</summary>
    private static ITherapySettingsResolver UnsetTherapySettings(bool hasData)
    {
        var settings = new Mock<ITherapySettingsResolver>();
        settings.Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hasData);
        return settings.Object;
    }

    [Fact]
    public async Task NoTherapySettings_StillSendsTheBasalSchedule_CutWhereItsRateChanges()
    {
        _therapySettings.Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        GivenSchedule((from, to) => MockBasalSegments.Over(from, to, [Entry(0, 0.8), Entry(6 * 3600, 1.2), Entry(18 * 3600, 0.6)]));

        var result = (await _sut.BuildAsync(null))!;

        result.UsesDefaults.Should().BeTrue();
        result.Segments.Select(s => (s.StartMills, s.EndMills, s.Basal)).Should().Equal(
            (_now, _now + 6 * Hour, 0.8),
            (_now + 6 * Hour, _now + 18 * Hour, 1.2),
            (_now + 18 * Hour, _now + Day, 0.6));
    }

    [Fact]
    public async Task ANamedProfile_ReadsThatProfilesSchedule()
    {
        _therapySettings.Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _basal.Setup(s => s.GetSegmentsAsync(It.IsAny<long>(), It.IsAny<long>(), "Night", It.IsAny<CancellationToken>()))
            .Returns((long from, long to, string _, CancellationToken _) =>
                MockBasalSegments.Over(from, to, [Entry(0, 0.4)]).ToAsyncEnumerable());

        var result = (await _sut.BuildAsync("Night"))!;

        result.Segments.Should().ContainSingle().Which.Basal.Should().Be(0.4);
    }

    [Fact]
    public async Task ANamedProfileUnderATemporaryPercentageSwitch_SendsTheRateThePointResolverReads()
    {
        var switchEnd = _now + 2 * Hour;
        var activeProfile = ActiveProfileResolverMock.WithDefault();
        activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(_now, _now + Day, It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProfileSpan("Default", _now, switchEnd, new CircadianAdjustment(150, 0)),
                new ProfileSpan("Default", switchEnd, _now + Day, null),
            ]);
        activeProfile
            .Setup(a => a.GetCircadianAdjustmentAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long t, CancellationToken _) => t < switchEnd ? new CircadianAdjustment(150, 0) : null);
        var schedules = new Mock<IBasalScheduleRepository>();
        schedules.Setup(r => r.GetByProfileNameAsync("Night", It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new BasalSchedule
            {
                ProfileName = "Night",
                Timestamp = Midnight.AddDays(-7).UtcDateTime,
                Entries = [Entry(0, 1.0)],
            },
        ]);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = TestTenantCache.Create(memory);
        var pointResolver = new BasalRateResolver(
            schedules.Object, Mock.Of<ITherapySettingsRepository>(), Mock.Of<IPatientRecordRepository>(),
            activeProfile.Object, new ProfileVersionCache(cache), NullLogger<BasalRateResolver>.Instance);
        var sut = new ProfileSnapshotService(
            _timeline.Object,
            new BasalSegmentService(
                activeProfile.Object, schedules.Object, Mock.Of<ITherapySettingsRepository>(),
                Mock.Of<IPatientRecordRepository>(), cache),
            _targetRange.Object,
            _therapySettings.Object,
            _insulins.Object,
            _clock,
            NullLogger<ProfileSnapshotService>.Instance);
        _timeline.Setup(r => r.BuildAsync(_now, _now + Day, "Night", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TherapyTimeline([new TherapySegment(_now, _now + Day, Snapshot())]));

        var result = (await sut.BuildAsync("Night"))!;

        long[] instants = [_now, switchEnd - 1, switchEnd, _now + 3 * Hour, _now + Day - 1];
        var sent = instants.Select(t => result.Segments.Single(s => s.StartMills <= t && t < s.EndMills).Basal);
        var read = new List<double?>();
        foreach (var t in instants)
            read.Add(await pointResolver.GetBasalRateAsync(t, "Night"));
        sent.Should().Equal(1.5, 1.5, 1.0, 1.0, 1.0);
        read.Should().Equal(1.5, 1.5, 1.0, 1.0, 1.0);
    }

    [Fact]
    public async Task ScheduleSegmentsOfOneRate_AreNotCutApart()
    {
        GivenSchedule((from, to) =>
        [
            new BasalSegment(from, from + 3 * Hour, 1.0, 1.0, "Default"),
            new BasalSegment(from + 3 * Hour, to, 1.0, 1.0, "Night"),
        ]);
        GivenTimeline(new TherapySegment(_now, _now + Day, Snapshot()));

        var result = (await _sut.BuildAsync(null))!;

        result.Segments.Should().ContainSingle().Which.Basal.Should().Be(1.0);
    }

    [Fact]
    public async Task AZeroRateEntryBesideTimeWithNoSchedule_IsNotCutApart()
    {
        _therapySettings.Setup(r => r.HasDataAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        GivenSchedule((from, _) => [new BasalSegment(from, from + 3 * Hour, 0, 0, "Default")]);

        var result = (await _sut.BuildAsync(null))!;

        result.Segments.Should().ContainSingle().Which.Basal.Should().Be(0);
    }

    [Fact]
    public async Task ResolverFault_PropagatesAndDoesNotEmitDefaults()
    {
        _timeline.Setup(r => r.BuildAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        var act = () => _sut.BuildAsync(null);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void ResponseEmitsBothDefaultFlagsWhenFalse()
    {
        var response = new ProfileSnapshotResponse { Segments = { new ProfileSnapshotSegment() } };

        var json = JsonSerializer.Serialize(response);

        json.Should().Contain("\"uses_defaults\":false");
        json.Should().Contain("\"default_targets\":false");
    }

    [Fact]
    public void ResponseSerializesSnakeCaseAndEmitsZeroScalars()
    {
        var response = new ProfileSnapshotResponse
        {
            FetchedAtMills = _now,
            Segments = { new ProfileSnapshotSegment { MinBg = 0.0, Curve = "rapid-acting" } },
        };

        var json = JsonSerializer.Serialize(response);

        json.Should().Contain("\"fetched_at_mills\"");
        json.Should().Contain("\"segments\"");
        json.Should().Contain("\"start_mills\"");
        json.Should().Contain("\"end_mills\"");
        json.Should().Contain("\"carb_ratio\"");
        json.Should().Contain("\"min_bg\":0");
        json.Should().Contain("\"max_bg\":0");
        json.Should().Contain("\"peak\":0");
    }
}
