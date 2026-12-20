using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>How <see cref="BasalSegmentService"/> reads the profile versions through <see cref="ProfileVersionCache"/>.</summary>
public sealed class BasalSegmentServiceCacheTests : IDisposable
{
    private const long Hour = 3_600_000;
    private const long From = 1_705_320_000_000;
    private const long To = From + 4 * Hour;

    private readonly Mock<IActiveProfileResolver> _activeProfile = ActiveProfileResolverMock.WithDefault();
    private readonly Mock<IBasalScheduleRepository> _schedules = new();
    private readonly Mock<ITherapySettingsRepository> _settings = new();
    private readonly Mock<IPatientRecordRepository> _patients = new();
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly ITenantCache _cache;

    public BasalSegmentServiceCacheTests()
    {
        _cache = TestTenantCache.Create(_memory);
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long from, long to, CancellationToken _) => [new ProfileSpan("Default", from, to, null)]);
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(0.7)]);
        _settings.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = "Australia/Sydney" });
    }

    public void Dispose() => _memory.Dispose();

    private static BasalSchedule Version(double rate) => new()
    {
        ProfileName = "Default",
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(From).UtcDateTime,
        Entries = [new ScheduleEntry { Time = "00:00", TimeAsSeconds = 0, Value = rate }],
    };

    private BasalSegmentService Service(ProfileVersionCache versions) => new(
        _activeProfile.Object,
        _schedules.Object,
        _settings.Object,
        _patients.Object,
        versions);

    private BasalSegmentService Service() => Service(new ProfileVersionCache(_cache));

    private void VerifyVersionReads(int times)
    {
        _schedules.Verify(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()), Times.Exactly(times));
        _settings.Verify(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()), Times.Exactly(times));
    }

    [Fact]
    public async Task TheTwoWindowsOfAChartLoad_ReadEachProfilesVersionsOnce()
    {
        await Service().GetSegmentsAsync(From - 6 * Hour, To).ToListAsync();
        await Service().GetSegmentsAsync(From, To).ToListAsync();

        VerifyVersionReads(1);
    }

    [Fact]
    public async Task AScopeThatReadsUncached_ReadsTheRepositoriesAgain()
    {
        await Service().GetSegmentsAsync(From, To).ToListAsync();
        var versions = new ProfileVersionCache(_cache);
        versions.ReadUncached();

        await Service(versions).GetSegmentsAsync(From, To).ToListAsync();

        VerifyVersionReads(2);
    }

    private void VerifyPatientRecordReads(int times) =>
        _patients.Verify(r => r.GetAsync(It.IsAny<CancellationToken>()), Times.Exactly(times));

    [Fact]
    public async Task TheTwoWindowsOfAChartLoad_ReadThePatientRecordOnce()
    {
        await Service().GetSegmentsAsync(From - 6 * Hour, To).ToListAsync();
        await Service().GetSegmentsAsync(From, To).ToListAsync();

        VerifyPatientRecordReads(1);
    }

    [Fact]
    public async Task AScopeThatReadsUncached_ReadsThePatientRecordAgain()
    {
        await Service().GetSegmentsAsync(From, To).ToListAsync();
        var versions = new ProfileVersionCache(_cache);
        versions.ReadUncached();

        await Service(versions).GetSegmentsAsync(From, To).ToListAsync();
        await Service(versions).GetSegmentsAsync(From, To).ToListAsync();

        VerifyPatientRecordReads(2);
    }

    [Fact]
    public async Task APatientRecordWrite_IsSeenByTheNextRead()
    {
        var versions = new ProfileVersionCache(_cache);
        (await versions.GetPatientTimezoneAsync(_patients.Object, default)).Should().Be("Australia/Sydney");
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = "Europe/London" });

        (await versions.GetPatientTimezoneAsync(_patients.Object, default)).Should().Be("Australia/Sydney");
        await new LegacyReadCacheInvalidation(_cache, NullLogger<LegacyReadCacheInvalidation>.Instance)
            .WrittenAsync([typeof(PatientRecord)]);

        (await versions.GetPatientTimezoneAsync(_patients.Object, default)).Should().Be("Europe/London");
    }

    [Fact]
    public async Task APatientWithNoRecord_IsReadOnceAndHasNoTimezone()
    {
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync((PatientRecord?)null);
        var versions = new ProfileVersionCache(_cache);

        (await versions.GetPatientTimezoneAsync(_patients.Object, default)).Should().BeNull();
        (await versions.GetPatientTimezoneAsync(_patients.Object, default)).Should().BeNull();

        VerifyPatientRecordReads(1);
    }

    [Theory]
    [InlineData(typeof(BasalSchedule))]
    [InlineData(typeof(TherapySettings))]
    public async Task AProfileScopedWrite_ClearsTheVersionsItReads(Type written)
    {
        var before = await Service().GetSegmentsAsync(From, To).ToListAsync();
        _schedules.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([Version(1.1)]);

        await new LegacyReadCacheInvalidation(_cache, NullLogger<LegacyReadCacheInvalidation>.Instance)
            .WrittenAsync([written]);
        var after = await Service().GetSegmentsAsync(From, To).ToListAsync();

        before.Should().OnlyContain(s => s.UnitsPerHour == 0.7);
        after.Should().NotBeEmpty().And.OnlyContain(s => s.UnitsPerHour == 1.1);
        VerifyVersionReads(2);
    }
}
