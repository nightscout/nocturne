using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

public class TargetRangeResolverTests : IDisposable
{
    private readonly Mock<ITargetRangeScheduleRepository> _repo = new();
    private readonly Mock<ITherapySettingsRepository> _therapyRepo = new();
    private readonly Mock<IPatientRecordRepository> _patientRecordRepo = new();
    private readonly Mock<IActiveProfileResolver> _activeProfileResolver = ActiveProfileResolverMock.WithDefault();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly ITenantCache _tenantCache;
    private readonly TargetRangeResolver _sut;

    private const long NoonMills = 1705320000000;

    public TargetRangeResolverTests()
    {
        _tenantCache = TestTenantCache.Create(_cache);
        _sut = new TargetRangeResolver(
            _repo.Object,
            _therapyRepo.Object,
            _patientRecordRepo.Object,
            _activeProfileResolver.Object,
            new ProfileVersionCache(_tenantCache),
            NullLogger<TargetRangeResolver>.Instance);
    }

    public void Dispose() => _cache.Dispose();

    private static TargetRangeSchedule MakeSchedule(params (int seconds, double low, double high)[] entries) => new()
    {
        Id = Guid.NewGuid(),
        ProfileName = "Default",
        Entries = entries.Select(e => new TargetRangeEntry
        {
            TimeAsSeconds = e.seconds,
            Low = e.low,
            High = e.high,
        }).ToList(),
    };

    [Fact]
    public async Task ReturnsCorrectLowTarget()
    {
        var schedule = MakeSchedule((0, 80.0, 120.0), (6 * 3600, 90.0, 130.0));
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { schedule });

        var result = await _sut.GetLowBGTargetAsync(NoonMills);

        result.Should().Be(90.0);
    }

    [Fact]
    public async Task ReturnsCorrectHighTarget()
    {
        var schedule = MakeSchedule((0, 80.0, 120.0), (6 * 3600, 90.0, 130.0));
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { schedule });

        var result = await _sut.GetHighBGTargetAsync(NoonMills);

        result.Should().Be(130.0);
    }

    [Fact]
    public async Task RangeReturnsBothTargetsFromOneResolution()
    {
        _activeProfileResolver.SetupActive("Night");
        var schedule = MakeSchedule((0, 80.0, 120.0), (6 * 3600, 90.0, 130.0));
        _repo.Setup(r => r.GetByProfileNameAsync("Night", default))
            .ReturnsAsync(new[] { schedule });

        var (low, high) = await _sut.GetBGTargetRangeAsync(NoonMills);

        low.Should().Be(90.0);
        high.Should().Be(130.0);
        _activeProfileResolver.Verify(
            r => r.GetActiveAtAsync(It.Is<IReadOnlyList<long>>(times => times.SequenceEqual(new[] { NoonMills })), default),
            Times.Once);
    }

    [Fact]
    public async Task DoesNotApplyCcpAdjustmentToTargets()
    {
        var schedule = MakeSchedule((0, 80.0, 120.0));
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { schedule });
        _activeProfileResolver.SetupActive(adjustment: new CircadianAdjustment(200, 0));

        var low = await _sut.GetLowBGTargetAsync(NoonMills);
        var high = await _sut.GetHighBGTargetAsync(NoonMills);

        low.Should().Be(80.0);
        high.Should().Be(120.0);
    }

    [Fact]
    public async Task ReturnsDefaultsWhenNoScheduleExists()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TargetRangeSchedule>());

        var low = await _sut.GetLowBGTargetAsync(NoonMills);
        var high = await _sut.GetHighBGTargetAsync(NoonMills);

        low.Should().Be(70.0);
        high.Should().Be(180.0);
    }

    [Fact]
    public async Task FindReturnsNullWhenNoScheduleExists()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(Array.Empty<TargetRangeSchedule>());

        (await _sut.FindBGTargetRangeAsync(NoonMills)).Should().BeNull();
    }

    [Fact]
    public async Task FindReturnsNullWhenTheScheduleHasNoEntries()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSchedule() });

        (await _sut.FindBGTargetRangeAsync(NoonMills)).Should().BeNull();
        (await _sut.GetBGTargetRangeAsync(NoonMills)).Should().Be((70.0, 180.0));
    }

    [Fact]
    public async Task FindReturnsTheScheduledRange()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { MakeSchedule((0, 80.0, 120.0), (6 * 3600, 90.0, 130.0)) });

        (await _sut.FindBGTargetRangeAsync(NoonMills)).Should().Be((90.0, 130.0));
    }

    [Fact]
    public async Task UsesActiveProfileNameWhenSpecProfileIsNull()
    {
        _activeProfileResolver.SetupActive("Night");
        var schedule = MakeSchedule((0, 100.0, 140.0));
        _repo.Setup(r => r.GetByProfileNameAsync("Night", default))
            .ReturnsAsync(new[] { schedule });

        var result = await _sut.GetLowBGTargetAsync(NoonMills);

        result.Should().Be(100.0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LookupsAcrossAScheduleEditEachGetTheirOwnVersion(bool earlyLookupFirst)
    {
        var olderVersion = MakeSchedule((0, 80.0, 140.0));
        olderVersion.Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(NoonMills).UtcDateTime.AddDays(-1);
        var editedVersion = MakeSchedule((0, 100.0, 140.0));
        editedVersion.Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(NoonMills).UtcDateTime.AddHours(-1);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { editedVersion, olderVersion });
        _repo.Setup(r => r.GetActiveAtAsync("Default", It.IsAny<DateTime>(), default))
            .ReturnsAsync((string _, DateTime at, CancellationToken _) =>
                at < editedVersion.Timestamp ? olderVersion : editedVersion);
        var beforeEdit = NoonMills - 2 * 3_600_000;

        double early;
        double late;
        if (earlyLookupFirst)
        {
            early = await _sut.GetLowBGTargetAsync(beforeEdit);
            late = await _sut.GetLowBGTargetAsync(NoonMills);
        }
        else
        {
            late = await _sut.GetLowBGTargetAsync(NoonMills);
            early = await _sut.GetLowBGTargetAsync(beforeEdit);
        }

        early.Should().Be(80.0);
        late.Should().Be(100.0);
    }

    private static DateTime At(long mills) => DateTimeOffset.FromUnixTimeMilliseconds(mills).UtcDateTime;

    private const string Sydney = "Australia/Sydney";
    private const string LosAngeles = "America/Los_Angeles";

    /// <summary>At <see cref="NoonMills"/> the UTC clock reads 12:00, Sydney 23:00 and Los Angeles 04:00.</summary>
    private static TargetRangeSchedule ByThreeClocks() =>
        MakeSchedule((0, 80.0, 120.0), (6 * 3600, 85.0, 125.0), (18 * 3600, 90.0, 130.0));

    private void StoredSchedule(TargetRangeSchedule schedule) =>
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default)).ReturnsAsync(new[] { schedule });

    private void ProfileSettingsZone(string? zone) =>
        _therapyRepo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { new TherapySettings { ProfileName = "Default", Timezone = zone } });

    private void PatientZone(string? zone) =>
        _patientRecordRepo.Setup(r => r.GetAsync(default)).ReturnsAsync(new PatientRecord { Timezone = zone });

    [Fact]
    public async Task FindEntryReturnsTheEntryWithItsBoundaries()
    {
        var schedule = MakeSchedule((0, 80.0, 120.0), (6 * 3600, 90.0, 130.0));
        schedule.Entries[1].VeryLow = 50;
        schedule.Entries[1].TightHigh = 140;
        schedule.Entries[1].VeryHigh = 250;
        StoredSchedule(schedule);

        var entry = await _sut.FindBGTargetEntryAsync(NoonMills);

        entry.Should().BeSameAs(schedule.Entries[1]);
        (await _sut.FindBGTargetRangeAsync(NoonMills)).Should().Be((entry!.Low, entry.High));
    }

    [Fact]
    public async Task FindEntryReturnsNullWhenNoScheduleExistsOrItHasNoEntries()
    {
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default)).ReturnsAsync(Array.Empty<TargetRangeSchedule>());
        (await _sut.FindBGTargetEntryAsync(NoonMills)).Should().BeNull();

        StoredSchedule(MakeSchedule());
        (await _sut.FindBGTargetEntryAsync(NoonMills)).Should().BeNull();
    }

    [Theory]
    [InlineData(Sydney, null, 90.0)]
    [InlineData(LosAngeles, Sydney, 80.0)]
    [InlineData(null, Sydney, 90.0)]
    [InlineData("", Sydney, 90.0)]
    [InlineData(null, null, 85.0)]
    public async Task TheEntryIsReadAtTheLocalTimeOfThePatientsZoneThenTheProfilesThenUtc(
        string? patientZone, string? profileZone, double expectedLow)
    {
        StoredSchedule(ByThreeClocks());
        PatientZone(patientZone);
        ProfileSettingsZone(profileZone);

        (await _sut.FindBGTargetEntryAsync(NoonMills))!.Low.Should().Be(expectedLow);
    }

    [Fact]
    public async Task TheSnapshotsZoneComesBetweenThePatientsAndTheProfiles()
    {
        ProfileSettingsZone(Sydney);
        _activeProfileResolver.SetupActive(schedules: new ProfileActivationSnapshot { Targets = ByThreeClocks().Entries, Timezone = LosAngeles });

        (await _sut.FindBGTargetEntryAsync(NoonMills))!.Low.Should().Be(80.0);

        PatientZone(Sydney);
        await new LegacyReadCacheInvalidation(_tenantCache, NullLogger<LegacyReadCacheInvalidation>.Instance)
            .WrittenAsync([typeof(PatientRecord)]);
        (await _sut.FindBGTargetEntryAsync(NoonMills))!.Low.Should().Be(90.0);
    }

    [Fact]
    public async Task TheActivationsTimeshiftMovesTheTimeOfDayAndItsPercentageDoesNot()
    {
        StoredSchedule(ByThreeClocks());
        _activeProfileResolver.SetupActive(adjustment: new CircadianAdjustment(200, 8 * 3_600_000L));

        var entry = await _sut.FindBGTargetEntryAsync(NoonMills);

        entry!.Low.Should().Be(80.0, "a shift of eight hours starts each entry eight hours later, so 12:00 reads 04:00");
        entry.High.Should().Be(120.0);
    }

    [Fact]
    public async Task TheActivationsSnapshotIsReadInPlaceOfTheStoredSchedule()
    {
        StoredSchedule(MakeSchedule((0, 80.0, 120.0)));
        _activeProfileResolver.SetupActive(schedules: new ProfileActivationSnapshot { Targets = MakeSchedule((0, 100.0, 140.0)).Entries });

        (await _sut.FindBGTargetRangeAsync(NoonMills)).Should().Be((100.0, 140.0));
        _repo.Verify(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
            "a snapshot stands without the stored version being read");
    }

    [Fact]
    public async Task ASnapshotWithoutTargetsGivesNoEntryEvenWhenAStoredScheduleExists()
    {
        StoredSchedule(MakeSchedule((0, 80.0, 120.0)));
        _activeProfileResolver.SetupActive(schedules: new ProfileActivationSnapshot { Basal = [new ScheduleEntry { TimeAsSeconds = 0, Value = 1 }] });

        (await _sut.FindBGTargetEntryAsync(NoonMills)).Should().BeNull();
        (await _sut.FindBGTargetRangeAsync(NoonMills)).Should().BeNull();
        (await _sut.GetBGTargetRangeAsync(NoonMills)).Should().Be((70.0, 180.0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheEntryTimeIsReadWhenTimeAsSecondsIsAbsentAndEntriesNeedNotBeSorted(bool withSeconds)
    {
        StoredSchedule(new TargetRangeSchedule
        {
            ProfileName = "Default",
            Entries =
            [
                new TargetRangeEntry { Time = "06:00", TimeAsSeconds = withSeconds ? 21600 : null, Low = 80, High = 180 },
                new TargetRangeEntry { Time = "00:00", TimeAsSeconds = withSeconds ? 0 : null, Low = 70, High = 180 },
            ],
        });

        (await _sut.FindBGTargetEntryAsync(NoonMills))!.Low.Should().Be(80);
        (await _sut.FindBGTargetEntryAsync(NoonMills - 8 * 3_600_000L))!.Low.Should().Be(70);
    }

    [Fact]
    public async Task ATimeBeforeTheFirstStoredVersionReadsTheNewestVersion()
    {
        var older = MakeSchedule((0, 80.0, 120.0));
        older.Timestamp = At(NoonMills).AddDays(1);
        var newest = MakeSchedule((0, 100.0, 140.0));
        newest.Timestamp = At(NoonMills).AddDays(2);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default)).ReturnsAsync(new[] { older, newest });

        (await _sut.FindBGTargetEntryAsync(NoonMills))!.Low.Should().Be(100.0);
    }

    private void Spans(params ProfileSpan[] spans) =>
        _activeProfileResolver
            .Setup(r => r.GetProfileSpansForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(spans);

    private static DateTime Utc(string at) =>
        DateTime.Parse(at, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    /// <summary>
    /// Sydney skips 02:00 to 03:00 at 2026-10-03T16:00Z and repeats 02:00 to 03:00 before
    /// 2026-04-04T16:00Z. The schedule there has a boundary at 02:30. A lookup rounds to its nearest
    /// minute, so it reads each boundary half a minute early.
    /// </summary>
    [Theory]
    [InlineData("2026-06-10T10:00Z", "2026-06-10T13:59:30Z", "local midnight")]
    [InlineData("2026-06-10T14:00Z", "2026-06-10T16:29:30Z", "an ordinary day")]
    [InlineData("2026-06-10T16:30Z", "2026-06-10T20:59:30Z", "the boundary itself is past")]
    [InlineData("2026-10-03T15:00Z", "2026-10-03T15:59:30Z", "the gap swallows 02:30, so it falls where the gap ends")]
    [InlineData("2026-04-04T15:00Z", "2026-04-04T15:29:30Z", "the first 02:30 of the fold")]
    [InlineData("2026-04-04T15:40Z", "2026-04-04T15:59:30Z", "the clock steps back over 02:30 at the fold")]
    [InlineData("2026-04-04T16:00Z", "2026-04-04T16:29:30Z", "the second 02:30 of the fold")]
    public async Task TheRangeHoldsUntilTheNextScheduleBoundaryByTheLocalClock(string at, string until, string because)
    {
        StoredSchedule(MakeSchedule((0, 70.0, 180.0), (2 * 3600 + 1800, 80.0, 180.0), (7 * 3600, 90.0, 180.0)));
        PatientZone(Sydney);
        Spans(new ProfileSpan("Default", 0, null, null));

        (await _sut.BGTargetHoldsUntilAsync(Utc(at))).Should().Be(Utc(until), because);
    }

    [Fact]
    public async Task ASwitchesRangeHoldsUntilTheNextBoundaryInItsOwnTimezone()
    {
        var targets = MakeSchedule((0, 70.0, 180.0), (7 * 3600, 90.0, 180.0)).Entries;
        Spans(new ProfileSpan("Default", 0, null, null, new ProfileActivationSnapshot { Targets = targets, Timezone = Sydney }));

        (await _sut.BGTargetHoldsUntilAsync(Utc("2026-06-10T18:00Z"))).Should().Be(Utc("2026-06-10T20:59:30Z"), "07:00 in Sydney");
    }

    /// <summary>
    /// The instant is the first at which the entry the resolver finds is another: every minute before it
    /// finds the same one, across days with a gap and a fold, with and without a timeshift.
    /// </summary>
    [Theory]
    [InlineData("2026-10-02T14:07Z", 0)]
    [InlineData("2026-04-03T14:07Z", 0)]
    [InlineData("2026-10-02T14:07Z", 5_400_000L)]
    [InlineData("2026-04-03T14:07Z", -9_000_000L)]
    public async Task TheRangeHoldsUntilTheFirstMinuteTheResolverFindsAnother(string start, long timeshift)
    {
        StoredSchedule(MakeSchedule((3600, 70.0, 180.0), (2 * 3600 + 1800, 80.0, 180.0), (22 * 3600, 90.0, 180.0)));
        PatientZone(Sydney);
        var shift = timeshift == 0 ? null : new CircadianAdjustment(100, timeshift);
        _activeProfileResolver.SetupActive(adjustment: shift);
        Spans(new ProfileSpan("Default", 0, null, shift));

        var at = Utc(start);
        var end = at.AddDays(2);
        while (at < end)
        {
            var until = await _sut.BGTargetHoldsUntilAsync(at);
            until.Should().BeAfter(at).And.BeBefore(at.AddDays(1));
            var held = (await _sut.FindBGTargetEntryAsync(at.ToMills()))!.Low;
            for (var minute = at; minute < until; minute = minute.AddMinutes(1))
                (await _sut.FindBGTargetEntryAsync(minute.ToMills()))!.Low.Should().Be(held, "{0} is before {1}", minute, until);
            (await _sut.FindBGTargetEntryAsync(until.ToMills() - 1))!.Low.Should().Be(held);
            (await _sut.FindBGTargetEntryAsync(until.ToMills()))!.Low.Should().NotBe(held);
            at = until;
        }
    }

    [Fact]
    public async Task TheRangeHoldsNoLongerThanTheActivationAndTheVersionsItIsReadWith()
    {
        var noon = At(NoonMills);
        var next = MakeSchedule((0, 100.0, 140.0));
        next.Timestamp = noon.AddHours(5);
        var first = MakeSchedule((0, 80.0, 120.0));
        first.Timestamp = noon.AddDays(-1);
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default)).ReturnsAsync(new[] { first, next });

        Spans(new ProfileSpan("Default", NoonMills, null, null));
        (await _sut.BGTargetHoldsUntilAsync(noon)).Should().Be(noon.AddHours(5), "the next stored version starts then");

        var ends = noon.AddMinutes(90);
        Spans(new ProfileSpan("Default", NoonMills, ends.ToMills(), null), new ProfileSpan("Default", ends.ToMills(), null, null));
        (await _sut.BGTargetHoldsUntilAsync(noon)).Should().Be(ends, "a temporary switch ends then");
        var early = new CircadianAdjustment(100, -2 * 3_600_000);
        var changing = MakeSchedule((0, 80.0, 120.0), (12 * 3600, 100.0, 140.0));
        Spans(new ProfileSpan("Default", NoonMills, ends.ToMills(), early, new ProfileActivationSnapshot { Targets = changing.Entries }));
        (await _sut.BGTargetHoldsUntilAsync(noon)).Should().Be(ends, "its timeshift does not move its end");

        Spans(new ProfileSpan("Default", NoonMills, null, null, new ProfileActivationSnapshot { Targets = first.Entries }));
        (await _sut.BGTargetHoldsUntilAsync(noon)).Should().Be(noon.AddDays(1), "a snapshot reads no stored version");
    }
}
