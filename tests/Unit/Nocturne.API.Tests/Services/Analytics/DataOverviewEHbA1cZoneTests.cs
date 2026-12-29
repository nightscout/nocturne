using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Analytics;

/// <summary>
/// The eHbA1c timeline, whose years live in the cache for weeks, takes the patient's zone from the stored
/// record and never from the short profile cache.
/// </summary>
[Trait("Category", "Unit")]
public class DataOverviewEHbA1cZoneTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly string _dbName = $"ehba1c_zone_{Guid.NewGuid()}";
    private readonly Mock<ITherapySettingsResolver> _settings = new();
    private readonly Mock<IPatientRecordRepository> _patients = new();
    private readonly MemoryCache _local = new(new MemoryCacheOptions());
    private readonly DataOverviewService _service;

    public DataOverviewEHbA1cZoneTests()
    {
        _settings.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("UTC");
        var factory = new Mock<INocturneDbContextFactory>();
        factory
            .Setup(f => f.CreateAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var context = TestDbContextFactory.CreateInMemoryContext(_dbName);
                context.TenantId = TenantId;
                return context;
            });
        _service = new DataOverviewService(
            DataOverviewReaders.Over(factory.Object),
            new TenantClockResolver(
                _settings.Object, new CategoryReadContext(), new ShareClockDouble(_settings.Object),
                NullLogger<TenantClockResolver>.Instance),
            new Mock<IStatisticsService>().WithRealTimeInRange().Object,
            _patients.Object,
            InsulinDeliveryReaders.OverFactory(factory.Object),
            TestTenantCache.Create(_local),
            TimeProvider.System,
            NullLogger<DataOverviewService>.Instance);
    }

    public void Dispose() => _local.Dispose();

    [Fact]
    public async Task AStoredPatientZone_IsUsedWithoutAskingTheCachedResolver()
    {
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = "Australia/Sydney" });

        var timeline = await _service.GetEHbA1cTimelineAsync(2025);

        timeline.TimeZoneUnavailableReason.Should().BeNull();
        _settings.Verify(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Not/AZone")]
    public async Task NoUsableStoredZone_FallsBackToTheResolversOrder(string? stored)
    {
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = stored });

        await _service.GetEHbA1cTimelineAsync(2025);

        _settings.Verify(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EachRead_ResolvesTheZoneOnceBeforeTheCacheLookup()
    {
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = "Australia/Sydney" });

        await _service.GetEHbA1cTimelineAsync(2025);
        await _service.GetEHbA1cTimelineAsync(2025);

        _patients.Verify(r => r.GetAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task AFailedPatientRecordRead_GivesTheResponseWithLookupFailed()
    {
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));

        var timeline = await _service.GetEHbA1cTimelineAsync(2025);

        timeline.TimeZoneUnavailableReason.Should().Be(TimeZoneUnavailableReason.LookupFailed);
        timeline.Year.Should().Be(2025);
    }

    [Fact]
    public async Task AResponseWithNoUsableZone_IsNotCached()
    {
        _settings.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord());

        var first = await _service.GetEHbA1cTimelineAsync(2025);
        await _service.GetEHbA1cTimelineAsync(2025);

        first.TimeZoneUnavailableReason.Should().Be(TimeZoneUnavailableReason.NotConfigured);
        _local.Count.Should().Be(0);
        _patients.Verify(r => r.GetAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private const string Sydney = "Australia/Sydney";
    private const string LosAngeles = "America/Los_Angeles";

    private void ProfileZoneIs(string zone) =>
        _settings.Setup(p => p.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(zone);

    private async Task SeedReadingsAtUtcAsync(DateTime utc)
    {
        await using var context = TestDbContextFactory.CreateInMemoryContext(_dbName);
        for (var i = 0; i < 30; i++)
        {
            context.SensorGlucose.Add(new SensorGlucoseEntity
            {
                Id = Guid.NewGuid(),
                TenantId = TenantId,
                Timestamp = utc.AddSeconds(i),
                Mgdl = 120,
                SysCreatedAt = DateTime.UtcNow,
                SysUpdatedAt = DateTime.UtcNow,
            });
        }

        await context.SaveChangesAsync();
    }

    private async Task<string?> FirstPointDateAsync() =>
        (await _service.GetEHbA1cTimelineAsync(2024)).Points.FirstOrDefault()?.Date;

    [Fact]
    public async Task AProfileZoneChange_IsReadAfterTheCachedYear()
    {
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PatientRecord());
        await SeedReadingsAtUtcAsync(new DateTime(2024, 3, 10, 14, 30, 0, DateTimeKind.Utc));

        ProfileZoneIs(LosAngeles);
        var before = await FirstPointDateAsync();
        ProfileZoneIs(Sydney);
        var after = await FirstPointDateAsync();

        before.Should().Be("2024-03-10");
        after.Should().Be("2024-03-11");
    }

    [Fact]
    public async Task APatientRecordZoneChange_IsReadAfterTheCachedYear()
    {
        var record = new PatientRecord { Timezone = LosAngeles };
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => record);
        await SeedReadingsAtUtcAsync(new DateTime(2024, 3, 10, 14, 30, 0, DateTimeKind.Utc));

        var before = await FirstPointDateAsync();
        record = new PatientRecord { Timezone = Sydney };
        var after = await FirstPointDateAsync();

        before.Should().Be("2024-03-10");
        after.Should().Be("2024-03-11");
    }

    [Fact]
    public async Task AProfileZoneChange_LeavesAStoredPatientZoneReadingTheSameCachedYear()
    {
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = Sydney });
        await SeedReadingsAtUtcAsync(new DateTime(2024, 3, 10, 14, 30, 0, DateTimeKind.Utc));

        ProfileZoneIs(LosAngeles);
        var before = await FirstPointDateAsync();
        ProfileZoneIs("UTC");
        var after = await FirstPointDateAsync();

        before.Should().Be("2024-03-11");
        after.Should().Be("2024-03-11");
    }

    private async Task SeedSourcesAsync(params string[] sources)
    {
        ProfileZoneIs("UTC");
        await using var context = TestDbContextFactory.CreateInMemoryContext(_dbName);
        foreach (var source in sources)
        {
            for (var i = 0; i < 30; i++)
            {
                context.SensorGlucose.Add(new SensorGlucoseEntity
                {
                    Id = Guid.NewGuid(),
                    TenantId = TenantId,
                    Timestamp = new DateTime(2024, 3, 10, 12, 0, 0, DateTimeKind.Utc).AddSeconds(i),
                    Mgdl = 120,
                    DataSource = source,
                });
            }
        }

        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task ASourceTheSiteDoesNotHave_LeavesNothingInTheCache()
    {
        await SeedSourcesAsync("dexcom");
        await _service.GetEHbA1cTimelineAsync(2024, ["dexcom"]);
        var held = _local.Count;

        for (var i = 0; i < 20; i++)
            (await _service.GetEHbA1cTimelineAsync(2024, [$"source-{i}"])).Points.Should().BeEmpty();
        await _service.GetEHbA1cTimelineAsync(2024, ["dexcom", "source-0"]);

        _local.Count.Should().Be(held);
    }

    [Fact]
    public async Task OneSourceNamedMoreThanOnce_SharesOneEntry()
    {
        await SeedSourcesAsync("dexcom");
        await _service.GetEHbA1cTimelineAsync(2024, ["dexcom"]);
        var held = _local.Count;

        await _service.GetEHbA1cTimelineAsync(2024, ["dexcom", "dexcom"]);

        _local.Count.Should().Be(held);
    }

    [Fact]
    public async Task ASelection_SharesOneEntryInAnyOrder()
    {
        await SeedSourcesAsync("a", "b");
        await _service.GetEHbA1cTimelineAsync(2024, ["a", "b"]);
        var held = _local.Count;

        await _service.GetEHbA1cTimelineAsync(2024, ["b", "a"]);

        _local.Count.Should().Be(held);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("a,b")]
    public async Task ASourcesName_NeverReadsTheEntryOfAnotherSelection(string name)
    {
        await SeedSourcesAsync("a", "b", name);

        var one = await _service.GetEHbA1cTimelineAsync(2024, [name]);
        var both = await _service.GetEHbA1cTimelineAsync(2024, ["a", "b"]);
        var every = await _service.GetEHbA1cTimelineAsync(2024);

        new[] { one, both, every }.Select(t => t.SensorReadingCount).Should().Equal(30, 60, 90);
    }
}
