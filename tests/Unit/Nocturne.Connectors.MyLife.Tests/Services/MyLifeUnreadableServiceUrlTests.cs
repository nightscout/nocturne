using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>
///     With no service address MyLife dials the one the vendor names for the account, so a stored
///     address that no longer decrypts must stop the connector rather than read as unset.
/// </summary>
public class MyLifeUnreadableServiceUrlTests
{
    private const string ConnectorName = "MyLife";

    [Fact]
    public async Task An_unreadable_service_address_stops_the_connector_and_says_why()
    {
        var store = Store(unreadable: ["serviceUrl"]);

        var config = await Loader(store).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeFalse();
        config.UnreadableAddresses.Should().Equal("serviceUrl");
        store.Verify(s => s.UpdateHealthStateAsync(
                ConnectorName,
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                "Not syncing: a stored address does not decrypt under the instance key.",
                ConnectorSyncReason.UnreadableAddress,
                It.IsAny<ConnectorFailedRead?>(),
                It.IsAny<DateTime?>(),
                false,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Stopping_for_an_unreadable_address_leaves_the_stored_enabled_flag_as_it_is()
    {
        var store = Store(unreadable: ["serviceUrl"]);

        await Loader(store).LoadForTenantAsync(CancellationToken.None);

        store.Verify(s => s.SetActiveAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(s => s.SaveConfigurationAsync(
            It.IsAny<string>(), It.IsAny<JsonDocument>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<UnreadableAddress>?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_readable_service_address_leaves_the_connector_running()
    {
        var store = Store(unreadable: []);

        var config = await Loader(store).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeTrue();
        config.UnreadableAddresses.Should().BeEmpty();
    }

    /// <summary>
    ///     A manual sync does not consult the enabled flag, so it is refused before the connector is
    ///     resolved. The provider holds no <see cref="MyLifeConnectorService"/>: reaching it would throw.
    /// </summary>
    [Fact]
    public async Task A_manual_sync_with_an_unreadable_service_address_fails_without_reaching_the_connector()
    {
        var store = Store(unreadable: ["serviceUrl"]);
        await using var provider = new ServiceCollection()
            .AddSingleton<IConnectorConfigurationLoader<MyLifeConnectorConfiguration>>(Loader(store))
            .BuildServiceProvider();

        var result = await new ConnectorSyncExecutor<MyLifeConnectorService, MyLifeConnectorConfiguration>()
            .ExecuteSyncAsync(provider, new SyncRequest(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.UnreadableAddress);
    }

    private static Mock<IConnectorConfigurationService> Store(IReadOnlyList<string> unreadable)
    {
        var store = new Mock<IConnectorConfigurationService>();
        store
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse(
                    """{"enabled":true,"username":"someone@example.com","serviceUrl":""}"""),
                UnreadableAddresses = unreadable,
            });
        store
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["password"] = "hunter2" });
        store
            .Setup(s => s.GetHealthStateAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto { IsHealthy = true });
        return store;
    }

    private static ConnectorConfigurationLoader<MyLifeConnectorConfiguration> Loader(
        Mock<IConnectorConfigurationService> store) =>
        new(
            new ConnectorRegistration<MyLifeConnectorConfiguration>(new MyLifeConnectorConfiguration(), ConnectorName),
            store.Object,
            NullLogger<ConnectorConfigurationLoader<MyLifeConnectorConfiguration>>.Instance,
            TimeProvider.System);
}
