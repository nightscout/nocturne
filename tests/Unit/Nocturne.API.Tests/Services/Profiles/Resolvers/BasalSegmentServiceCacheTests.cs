using Microsoft.Extensions.Caching.Memory;
using Moq;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Xunit;

namespace Nocturne.API.Tests.Services.Profiles.Resolvers;

/// <summary>The per-window assignment cache of <see cref="BasalSegmentService"/>.</summary>
public sealed class BasalSegmentServiceCacheTests : IDisposable
{
    private const long From = 1705320000000;
    private const long To = From + 3_600_000;

    private readonly Mock<IActiveProfileResolver> _activeProfile = ActiveProfileResolverMock.WithDefault();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public BasalSegmentServiceCacheTests() =>
        _activeProfile
            .Setup(a => a.GetProfileSpansForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

    public void Dispose() => _cache.Dispose();

    private BasalSegmentService Service(ITenantCache cache, ScheduleReading reading = ScheduleReading.Aaps) => new(
        _activeProfile.Object,
        Mock.Of<IBasalScheduleRepository>(),
        Mock.Of<ITherapySettingsRepository>(),
        Mock.Of<IPatientRecordRepository>(),
        cache,
        new ScheduleConvention { Reading = reading });

    private BasalSegmentService Service() => Service(TestTenantCache.Create(_cache));

    private static async Task DrainAsync(BasalSegmentService service)
    {
        await foreach (var _ in service.GetSegmentsAsync(From, To)) { }
    }

    private void VerifySpanReads(int times) =>
        _activeProfile.Verify(
            a => a.GetProfileSpansForRangeAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()),
            Times.Exactly(times));

    [Fact]
    public async Task A_repeated_window_is_served_from_the_cache()
    {
        var service = Service();

        await DrainAsync(service);
        await DrainAsync(service);

        VerifySpanReads(1);
    }

    [Theory]
    [MemberData(nameof(NarrowedReaders.All), MemberType = typeof(NarrowedReaders))]
    public async Task A_narrowed_reader_never_reads_the_owners_cached_window(string reader)
    {
        var owner = Service();
        var narrowed = Service(NarrowedReaders.Cache(reader, _cache));

        await DrainAsync(owner);
        await DrainAsync(narrowed);
        await DrainAsync(owner);

        VerifySpanReads(2);
    }

    [Fact]
    public async Task A_window_read_as_Nightscout_reads_it_is_never_served_as_AAPS_reads_it()
    {
        var cache = TestTenantCache.Create(_cache);

        await DrainAsync(Service(cache, ScheduleReading.Nightscout));
        await DrainAsync(Service(cache, ScheduleReading.Aaps));
        await DrainAsync(Service(cache, ScheduleReading.Nightscout));
        await DrainAsync(Service(cache, ScheduleReading.Aaps));

        VerifySpanReads(2);
    }
}
