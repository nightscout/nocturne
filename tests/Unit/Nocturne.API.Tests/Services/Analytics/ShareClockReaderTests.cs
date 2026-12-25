using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Analytics;

[Trait("Category", "Unit")]
public class ShareClockReaderTests
{
    private readonly Mock<IPatientRecordRepository> _patients = new();
    private readonly ShareClockReader _reader;

    public ShareClockReaderTests()
    {
        var cache = TestTenantCache.Create();
        var services = new ServiceCollection();
        services.AddSingleton(cache);
        services.AddScoped<ProfileVersionCache>();
        services.AddScoped(sp =>
        {
            var versions = sp.GetRequiredService<ProfileVersionCache>();
            var settings = new Mock<ITherapySettingsResolver>();
            settings
                .Setup(s => s.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .Returns((string? _, CancellationToken ct) => versions.GetPatientTimezoneAsync(_patients.Object, ct));
            return settings.Object;
        });
        _reader = new ShareClockReader(services.BuildServiceProvider(), Mock.Of<ITenantAccessor>());
    }

    [Fact]
    public async Task TheCurrentRead_SkipsTheCachedZone_AndTheCachedReadKeepsIt()
    {
        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = "Australia/Sydney" });
        (await _reader.ReadTimezoneAsync(CancellationToken.None)).Should().Be("Australia/Sydney");

        _patients.Setup(r => r.GetAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PatientRecord { Timezone = "Australia/Perth" });

        (await _reader.ReadCurrentTimezoneAsync(CancellationToken.None)).Should().Be("Australia/Perth");
        (await _reader.ReadTimezoneAsync(CancellationToken.None)).Should().Be("Australia/Sydney");
    }
}
