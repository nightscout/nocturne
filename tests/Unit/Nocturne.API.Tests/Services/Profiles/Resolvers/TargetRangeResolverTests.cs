using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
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
        _activeProfileResolver.Setup(r => r.GetActiveProfileNameAsync(NoonMills, default))
            .ReturnsAsync("Night");
        var schedule = MakeSchedule((0, 80.0, 120.0), (6 * 3600, 90.0, 130.0));
        _repo.Setup(r => r.GetByProfileNameAsync("Night", default))
            .ReturnsAsync(new[] { schedule });

        var (low, high) = await _sut.GetBGTargetRangeAsync(NoonMills);

        low.Should().Be(90.0);
        high.Should().Be(130.0);
        _activeProfileResolver.Verify(r => r.GetActiveProfileNameAsync(NoonMills, default), Times.Once);
        _activeProfileResolver.Verify(r => r.GetCircadianAdjustmentAsync(NoonMills, default), Times.Once);
    }

    [Fact]
    public async Task DoesNotApplyCcpAdjustmentToTargets()
    {
        var schedule = MakeSchedule((0, 80.0, 120.0));
        _repo.Setup(r => r.GetByProfileNameAsync("Default", default))
            .ReturnsAsync(new[] { schedule });
        _activeProfileResolver.Setup(r => r.GetCircadianAdjustmentAsync(NoonMills, default))
            .ReturnsAsync(new CircadianAdjustment(200, 0));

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
        _activeProfileResolver.Setup(r => r.GetActiveProfileNameAsync(NoonMills, default))
            .ReturnsAsync("Night");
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
        _activeProfileResolver.Setup(r => r.GetActiveSchedulesAsync(NoonMills, default))
            .ReturnsAsync(new ProfileActivationSnapshot { Targets = ByThreeClocks().Entries, Timezone = LosAngeles });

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
        _activeProfileResolver.Setup(r => r.GetCircadianAdjustmentAsync(NoonMills, default))
            .ReturnsAsync(new CircadianAdjustment(200, 8 * 3_600_000L));

        var entry = await _sut.FindBGTargetEntryAsync(NoonMills);

        entry!.Low.Should().Be(90.0, "12:00 shifted by eight hours is 20:00");
        entry.High.Should().Be(130.0);
    }

    [Fact]
    public async Task TheActivationsSnapshotIsReadInPlaceOfTheStoredSchedule()
    {
        StoredSchedule(MakeSchedule((0, 80.0, 120.0)));
        _activeProfileResolver.Setup(r => r.GetActiveSchedulesAsync(NoonMills, default))
            .ReturnsAsync(new ProfileActivationSnapshot { Targets = MakeSchedule((0, 100.0, 140.0)).Entries });

        (await _sut.FindBGTargetRangeAsync(NoonMills)).Should().Be((100.0, 140.0));
        _repo.Verify(r => r.GetByProfileNameAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
            "a snapshot stands without the stored version being read");
    }

    [Fact]
    public async Task ASnapshotWithoutTargetsGivesNoEntryEvenWhenAStoredScheduleExists()
    {
        StoredSchedule(MakeSchedule((0, 80.0, 120.0)));
        _activeProfileResolver.Setup(r => r.GetActiveSchedulesAsync(NoonMills, default))
            .ReturnsAsync(new ProfileActivationSnapshot { Basal = [new ScheduleEntry { TimeAsSeconds = 0, Value = 1 }] });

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
}
