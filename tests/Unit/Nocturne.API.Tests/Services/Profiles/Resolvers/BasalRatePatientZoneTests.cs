using FluentAssertions;
using Moq;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>
/// How <see cref="Nocturne.API.Services.Profiles.Resolvers.BasalRateResolver"/> reads the patient's zone: through
/// the tenant cache, so a chart load reads the record once, and as the zone the schedule's time of day is cut in.
/// </summary>
public class BasalRatePatientZoneTests : BasalRateResolverTestBase
{
    // 2024-01-15 00:00:00 UTC
    private const long MidnightMills = 1705276800000;
    private const long EndOfDayMills = MidnightMills + 86_399_999;

    public BasalRatePatientZoneTests()
    {
        // Noon UTC is 23:00 in Sydney, where the schedule's last entry is in force.
        _repo.Setup(r => r.GetByProfileNameAsync("Default", It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeSchedule((0, 0.8), (6 * 3600, 1.0), (22 * 3600, 0.9))]);
        _activeProfileResolver
            .Setup(r => r.GetActiveAtAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<long> times, CancellationToken _) =>
                [.. times.Select(_ => new ActiveProfileAt("Default", null))]);
        _activeProfileResolver
            .Setup(r => r.GetProfileSpansForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProfileSpan("Default", MidnightMills - 3_600_000, null, null)]);
        PatientZone("Australia/Sydney");
    }

    private void PatientZone(string? zone) =>
        _patientRecordRepo.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = zone });

    private void VerifyPatientRecordReads(int times) =>
        _patientRecordRepo.Verify(r => r.GetAsync(It.IsAny<CancellationToken>()), Times.Exactly(times));

    [Fact]
    public async Task ThePointRead_UsesThePatientZoneAndReadsTheRecordOnce()
    {
        (await _sut.GetBasalRateAsync(NoonMills)).Should().Be(0.9);
        (await _sut.GetBasalRateAsync(NoonMills)).Should().Be(0.9);

        VerifyPatientRecordReads(1);
    }

    [Fact]
    public async Task TheBatchRead_UsesThePatientZoneAndReadsTheRecordOnce()
    {
        (await _sut.FindBasalRatesAsync([NoonMills])).Should().Equal(0.9);
        (await _sut.FindBasalRatesAsync([NoonMills])).Should().Equal(0.9);

        VerifyPatientRecordReads(1);
    }

    [Fact]
    public async Task TheRangeResolver_UsesThePatientZoneAndReadsTheRecordOnce()
    {
        (await _sut.BuildResolverAsync(MidnightMills, EndOfDayMills))(NoonMills).Should().Be(0.9);
        (await _sut.BuildResolverAsync(MidnightMills, EndOfDayMills))(NoonMills).Should().Be(0.9);

        VerifyPatientRecordReads(1);
    }

    [Fact]
    public async Task WithNoPatientZone_EveryReadCutsTheDayInUtc()
    {
        PatientZone(null);

        (await _sut.GetBasalRateAsync(NoonMills)).Should().Be(1.0);
        (await _sut.FindBasalRatesAsync([NoonMills])).Should().Equal(1.0);
        (await _sut.BuildResolverAsync(MidnightMills, EndOfDayMills))(NoonMills).Should().Be(1.0);
    }
}
