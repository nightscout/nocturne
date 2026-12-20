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
            factory.Object,
            new TenantClockResolver(
                _settings.Object, new CategoryReadContext(), new ShareClockDouble(_settings.Object),
                NullLogger<TenantClockResolver>.Instance),
            new Mock<IStatisticsService>().WithRealTimeInRange().Object,
            _patients.Object,
            InsulinDeliveryReaders.OverFactory(factory.Object),
            TestTenantCache.Create(),
            TimeProvider.System,
            NullLogger<DataOverviewService>.Instance);
    }

    public void Dispose()
    {
    }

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
    public async Task ACacheHit_ReadsNoPatientRecord()
    {
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = "Australia/Sydney" });

        await _service.GetEHbA1cTimelineAsync(2025);
        await _service.GetEHbA1cTimelineAsync(2025);

        _patients.Verify(r => r.GetAsync(It.IsAny<CancellationToken>()), Times.Once);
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
        _patients.Verify(r => r.GetAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }
}
