using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Clinical.Schedules;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.ProfileActivations;

/// <summary>
/// The target range schedule a report reads (<see cref="ITargetRangeResolver.FindPermanentScheduleAsync"/>) against
/// the range the point resolver reads, through the real activation, active profile and target range resolvers.
/// </summary>
public sealed class TargetRangeReportScheduleTests : IDisposable
{
    private const long Hour = 3_600_000;
    private const long Noon = 1_705_320_000_000;
    private const long Midnight = Noon - 12 * Hour;

    private readonly List<ProfileActivation> _stored = [];
    private readonly Mock<ITherapySettingsRepository> _therapy = new();
    private readonly List<TargetRangeSchedule> _schedules = [];
    private readonly Mock<ITargetRangeScheduleRepository> _ranges = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly ITargetRangeResolver _sut;

    public TargetRangeReportScheduleTests()
    {
        var repository = new Mock<IProfileActivationRepository>();
        repository
            .Setup(r => r.GetOverlappingWithoutSnapshotsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, int _, CancellationToken _) => _stored
                .Where(a => a.StartTimestamp <= to && (a.EndTimestamp is null || a.EndTimestamp > from))
                .OrderBy(a => a.StartTimestamp)
                .ToList());
        repository
            .Setup(r => r.GetByIdsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<Guid> ids, CancellationToken _) => _stored.Where(a => ids.Contains(a.Id)).ToList());
        repository
            .Setup(r => r.GetEffectiveSourcesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _therapy.Setup(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _therapy.Setup(r => r.GetDefaultsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _therapy.Setup(r => r.GetStoreIndexAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new ProfileStoreRow("document", true, "Default", At(-48 * Hour), false),
            new ProfileStoreRow("document", true, "Rhys", At(-48 * Hour), false),
        ]);

        _ranges
            .Setup(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string profile, CancellationToken _) => _schedules.Where(t => t.ProfileName == profile).ToList());

        var stores = new ProfileStoreTimelineSource(_therapy.Object);
        var activations = new ProfileActivationResolver(repository.Object, stores, TestTenantCache.Create(_cache), new ScheduleConvention());
        _sut = new TargetRangeResolver(
            _ranges.Object,
            _therapy.Object,
            Mock.Of<IPatientRecordRepository>(),
            new ActiveProfileResolver(activations, repository.Object, stores),
            new ProfileVersionCache(TestTenantCache.Create(_cache)),
            NullLogger<TargetRangeResolver>.Instance);
    }

    public void Dispose() => _cache.Dispose();

    private static DateTime At(long offset) => DateTimeOffset.FromUnixTimeMilliseconds(Noon + offset).UtcDateTime;

    private static List<TargetRangeEntry> Targets(params (int Hours, double Low, double High)[] entries) =>
        [.. entries.Select(e => new TargetRangeEntry
        {
            Time = $"{e.Hours:00}:00",
            TimeAsSeconds = e.Hours * 3600,
            Low = e.Low,
            High = e.High,
        })];

    private void Stored(string profile, long timestamp, List<TargetRangeEntry> entries) =>
        _schedules.Add(new TargetRangeSchedule { ProfileName = profile, Timestamp = At(timestamp), Entries = entries });

    private ProfileActivation Activation(
        long start,
        string profile = "Rhys",
        long? durationMs = null,
        long timeshiftMs = 0,
        List<TargetRangeEntry>? snapshotTargets = null,
        bool snapshotWithoutTargets = false)
    {
        var snapshot = snapshotTargets is not null || snapshotWithoutTargets
            ? new ProfileActivationSnapshot
            {
                Basal = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 1 }],
                CarbRatio = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 10 }],
                Sensitivity = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = 50 }],
                Targets = snapshotTargets,
                Timezone = "UTC",
            }
            : null;
        var activation = new ProfileActivation
        {
            Id = Guid.CreateVersion7(),
            StartTimestamp = At(start),
            EndTimestamp = durationMs is { } d ? At(start + d) : null,
            RequestedDurationMs = durationMs,
            Phase = ProfileActivationPhase.Requested,
            BaseProfileName = profile,
            TimeshiftMs = timeshiftMs,
            Snapshot = snapshot,
            SnapshotIsCustomized = snapshot is not null,
            EnteredBy = "careportal",
        };
        _stored.Add(activation);
        return activation;
    }

    private async Task<List<(double Low, double High)?>> PointRangesAsync(int step)
    {
        var ranges = new List<(double Low, double High)?>();
        for (var seconds = 0; seconds < 86_400; seconds += step)
            ranges.Add(await _sut.FindBGTargetRangeAsync(Midnight + seconds * 1000L));
        return ranges;
    }

    private static List<(double Low, double High)?> ScheduleRanges(TargetRangeSchedule? schedule, int step) =>
        [.. Enumerable.Range(0, 86_400 / step)
            .Select(i => schedule is null ? null : ScheduleResolution.FindRangeAtTime(schedule.Entries, i * step))];

    [Fact]
    public async Task ASnapshotsTargetsAreTheSchedule_AndNotTheStoredProfilesOwn()
    {
        Stored("Rhys", -48 * Hour, Targets((0, 80, 120)));
        var snapshot = Targets((0, 100, 140), (8, 70, 110), (22, 90, 150));
        Activation(-24 * Hour, snapshotTargets: snapshot);

        var schedule = await _sut.FindPermanentScheduleAsync(Noon);

        schedule!.Entries.Select(e => (e.TimeAsSeconds, e.Low, e.High)).Should().Equal(
            (0, 100d, 140d), (8 * 3600, 70d, 110d), (22 * 3600, 90d, 150d));
        ScheduleRanges(schedule, 900).Should().Equal(await PointRangesAsync(900));
    }

    [Theory]
    [InlineData(3 * Hour, 0)]
    [InlineData(-5 * Hour - Hour / 2, 0)]
    [InlineData(25 * Hour, 0)]
    [InlineData(0, 0)]
    [InlineData(-1500, 0)]
    [InlineData(3 * Hour, 6)]
    [InlineData(-5 * Hour - Hour / 2, 6)]
    [InlineData(25 * Hour, 6)]
    [InlineData(0, 6)]
    [InlineData(-1500, 6)]
    public async Task AScheduleMovedByTheTimeshiftReadsAsTheResolverReadsIt(long timeshiftMs, int firstEntryHour)
    {
        Stored("Rhys", -48 * Hour, firstEntryHour == 0
            ? Targets((0, 80, 120), (6, 90, 130), (18, 70, 100))
            : Targets((firstEntryHour, 100, 140), (18, 80, 120)));
        Activation(-24 * Hour, timeshiftMs: timeshiftMs);

        var schedule = await _sut.FindPermanentScheduleAsync(Noon);

        ScheduleRanges(schedule, 900).Should().Equal(await PointRangesAsync(900));
        if (ScheduleShift.WholeHours(timeshiftMs) != 0)
            schedule!.Entries.Select(e => e.TimeAsSeconds).Should().OnlyHaveUniqueItems().And.BeInAscendingOrder().And.Contain(0);
    }

    [Fact]
    public async Task AFractionalNegativeTimeshiftMovesEachBoundaryAsTheResolverReadsIt_ToTheSecond()
    {
        Stored("Rhys", -48 * Hour, Targets((0, 80, 120), (6, 90, 130), (18, 70, 100)));
        Activation(-24 * Hour, timeshiftMs: -1500);

        var schedule = await _sut.FindPermanentScheduleAsync(Noon);

        foreach (var seconds in new[] { 0, 1, 2, 3 }.SelectMany(s => new[] { 6 * 3600 + s, 18 * 3600 + s }))
            ScheduleResolution.FindRangeAtTime(schedule!.Entries, seconds).Should().Be(
                await _sut.FindBGTargetRangeAsync(Midnight + seconds * 1000L), $"at {seconds} s");
    }

    [Fact]
    public async Task AScheduleMovedByTheTimeshiftKeepsEveryLimitOfItsBlocks()
    {
        var entry = Targets((0, 80, 130)).Single();
        (entry.VeryLow, entry.TightLow, entry.TightHigh, entry.VeryHigh) = (55, 75, 135, 240);
        Stored("Rhys", -24 * Hour, [entry]);
        Activation(-24 * Hour, timeshiftMs: 3 * Hour);

        var schedule = await _sut.FindPermanentScheduleAsync(Noon);

        schedule!.Entries.Should().NotBeEmpty().And.OnlyContain(e =>
            e.Low == 80 && e.High == 130 && e.VeryLow == 55 && e.TightLow == 75 && e.TightHigh == 135 && e.VeryHigh == 240);
    }

    [Fact]
    public async Task AScheduleStartingAfterMidnightReadsTheFirstEntryWhereTheShiftedTimeWraps()
    {
        Stored("Rhys", -48 * Hour, Targets((6, 100, 140), (18, 80, 120)));
        Activation(-24 * Hour, timeshiftMs: 3 * Hour);

        var schedule = await _sut.FindPermanentScheduleAsync(Noon);

        ScheduleResolution.FindRangeAtTime(schedule!.Entries, 4 * 3600).Should().Be((100d, 140d));
    }

    [Fact]
    public async Task ASnapshotWithoutTargets_OfAProfileTheStoreHolds_ReadsTheStoredTargetsAsTheResolverDoes()
    {
        Stored("Rhys", -48 * Hour, Targets((0, 80, 120), (9, 90, 130)));
        Activation(-24 * Hour, snapshotWithoutTargets: true);

        var schedule = await _sut.FindPermanentScheduleAsync(Noon);

        schedule!.Entries.Select(e => e.Low).Should().Equal(80, 90);
        ScheduleRanges(schedule, 900).Should().Equal(await PointRangesAsync(900));
    }

    [Fact]
    public async Task ATemporarySwitchInForceIsSkipped_AndThePermanentOneUnderneathDecides()
    {
        Stored("Rhys", -48 * Hour, Targets((0, 80, 120)));
        Activation(-24 * Hour, snapshotTargets: Targets((0, 100, 140)));
        Activation(-Hour, durationMs: 3 * Hour, snapshotTargets: Targets((0, 60, 90)));

        (await _sut.FindBGTargetRangeAsync(Noon)).Should().Be((60d, 90d), "the point resolver reads the temporary switch");
        var schedule = await _sut.FindPermanentScheduleAsync(Noon);

        schedule!.Entries.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Low = 100d, High = 140d });
    }

    [Fact]
    public async Task ASnapshotWithoutTargets_GivesNoScheduleAndDoesNotFallBackToTheStoredOne()
    {
        Stored("Gone", -48 * Hour, Targets((0, 80, 120)));
        Activation(-Hour, profile: "Gone", snapshotWithoutTargets: true);

        (await _sut.FindPermanentScheduleAsync(Noon)).Should().BeNull();
    }

    [Fact]
    public async Task ASnapshotWithAnEmptyTargetList_GivesNoSchedule()
    {
        Stored("Gone", -48 * Hour, Targets((0, 80, 120)));
        Activation(-Hour, profile: "Gone", snapshotTargets: []);

        (await _sut.FindPermanentScheduleAsync(Noon)).Should().BeNull();
    }

    [Fact]
    public async Task WithNoSnapshot_TheStoredVersionInForceAtTheTimeIsTheSchedule()
    {
        Stored("Rhys", -48 * Hour, Targets((0, 80, 120)));
        Stored("Rhys", -Hour, Targets((0, 90, 130)));
        Activation(-24 * Hour);

        (await _sut.FindPermanentScheduleAsync(Noon - 2 * Hour))!.Entries.Single().Low.Should().Be(80);
        (await _sut.FindPermanentScheduleAsync(Noon))!.Entries.Single().Low.Should().Be(90);
    }

    [Fact]
    public async Task BeforeTheFirstStoredVersion_TheNewestIsRead()
    {
        Stored("Rhys", -48 * Hour, Targets((0, 80, 120)));
        Stored("Rhys", -Hour, Targets((0, 90, 130)));
        Activation(-72 * Hour);

        (await _sut.FindPermanentScheduleAsync(Noon - 60 * Hour))!.Entries.Single().Low.Should().Be(90);
    }

    [Fact]
    public async Task AnActivationThatStartsAfterTheTimeIsNotRead()
    {
        Stored("Default", -48 * Hour, Targets((0, 80, 120)));
        Activation(Hour, snapshotTargets: Targets((0, 100, 140)));

        (await _sut.FindPermanentScheduleAsync(Noon))!.Entries.Single().Low.Should().Be(80);
        (await _sut.FindPermanentScheduleAsync(Noon + 2 * Hour))!.Entries.Single().Low.Should().Be(100);
    }

    [Fact]
    public async Task WithNoTargetsStoredOrSnapshotted_ThereIsNoSchedule()
    {
        (await _sut.FindPermanentScheduleAsync(Noon)).Should().BeNull();
    }
}
