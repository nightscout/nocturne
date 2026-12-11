using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.Services.Profiles;
using Nocturne.Core.Contracts.Profiles;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services;

/// <summary>
/// The snapshot is read by support as a statement of how the tenant is configured, so a field it
/// could not read has to arrive empty rather than carrying the default nobody chose.
/// </summary>
[Trait("Category", "Unit")]
public class SupportDiagnosticsServiceTests
{
    private static readonly Guid TenantId = Guid.Parse("55555555-5555-5555-5555-555555555555");

    [Theory]
    [InlineData(typeof(StoreOutage))]
    [InlineData(typeof(System.Text.Json.JsonException))]
    public async Task GetAsync_leavesTheTenantConfigurationBlankWhenTheSettingsReadFails(Type failure)
    {
        var connectorHealth = new Mock<IConnectorHealthService>();
        connectorHealth
            .Setup(c => c.GetConnectorStatusesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var uiSettings = new Mock<IUISettingsService>();
        uiSettings
            .Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync((Exception)Activator.CreateInstance(failure)!);

        var sut = new SupportDiagnosticsService(
            connectorHealth.Object,
            uiSettings.Object,
            Mock.Of<ITherapySettingsResolver>(),
            new AlertRepository(new TestNocturneDbContextFactory(NewContext())),
            NullLogger<SupportDiagnosticsService>.Instance
        );

        var snapshot = await sut.GetAsync();

        snapshot.GlucoseUnits.Should().BeNull();
        snapshot.TimeFormat.Should().BeNull();
        snapshot.DataSourcePriority.Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_doesNotHideADefectInTheSettingsRead()
    {
        var connectorHealth = new Mock<IConnectorHealthService>();
        var uiSettings = new Mock<IUISettingsService>();
        uiSettings
            .Setup(s => s.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("defect"));
        var sut = new SupportDiagnosticsService(
            connectorHealth.Object,
            uiSettings.Object,
            Mock.Of<ITherapySettingsResolver>(),
            new AlertRepository(new TestNocturneDbContextFactory(NewContext())),
            NullLogger<SupportDiagnosticsService>.Instance
        );

        await sut.Invoking(s => s.GetAsync()).Should().ThrowAsync<InvalidOperationException>();
    }

    private static NocturneDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new NocturneDbContext(options) { TenantId = TenantId };
    }
}
