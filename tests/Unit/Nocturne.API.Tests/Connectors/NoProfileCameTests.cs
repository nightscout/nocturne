using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Moq;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Connectors;

/// <summary>
/// The connector's page says that no profile came only while the connector asks for profiles, none ever
/// came and the site has none from elsewhere.
/// </summary>
public class NoProfileCameTests
{
    private static readonly Guid TenantId = Guid.CreateVersion7();

    [Theory]
    [InlineData("{}", "false", false, true, true)]
    [InlineData("{}", "true", false, true, false)]
    [InlineData("{}", null, false, true, false)]
    [InlineData("{}", "\"text\"", false, true, false)]
    [InlineData("{\"syncProfiles\":false}", "false", false, true, false)]
    [InlineData("{}", "false", true, true, false)]
    [InlineData("{}", "false", false, false, false)]
    public async Task ItShowsWhileNoProfileCameAndTheSiteHasNone(
        string stored, string? came, bool siteHasProfile, bool readsConfiguration, bool expected)
    {
        using var db = TestDbContextFactory.CreateSqlite();
        using var context = db.CreateContext(TenantId);
        context.Tenants.Add(new TenantEntity { Id = TenantId, Slug = "tenant", DisplayName = "Tenant", IsActive = true });
        await context.SaveChangesAsync();
        var repository = new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System);
        await repository.SaveConfigurationAsync("gluroo", stored, null, null, CancellationToken.None);
        if (came is not null)
            await repository.SetVendorStateAsync(
                "gluroo", ConnectorVendorStateKeys.ProfileCame, JsonNode.Parse(came)!, CancellationToken.None);
        var therapy = new Mock<ITherapySettingsRepository>();
        therapy
            .Setup(t => t.GetAsync(null, null, null, null, It.IsAny<int>(), 0, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(siteHasProfile ? [new TherapySettings()] : []);
        var configurations = ConnectorHistoryReachTests.ConfigurationService(
            context, repository, new ConfigurationBuilder().Build());

        var capabilities = await ConnectorHistoryReachTests.CreateService(context, configurations, therapy.Object)
            .GetConnectorCapabilitiesAsync("gluroo", readsConfiguration);

        capabilities!.NoProfileCame.Should().Be(expected);
    }
}
