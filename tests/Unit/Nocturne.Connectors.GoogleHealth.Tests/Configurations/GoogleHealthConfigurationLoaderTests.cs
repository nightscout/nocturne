using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Xunit;

namespace Nocturne.Connectors.GoogleHealth.Tests.Configurations;

public class GoogleHealthConfigurationLoaderTests
{
    [Theory]
    [InlineData(true, TestPlatform.ClientId, "refresh", true, null)]
    [InlineData(true, TestPlatform.ClientId, "", false, GoogleHealthConfigurationLoader.NotConnectedMessage)]
    [InlineData(true, null, "refresh", false, GoogleHealthConfigurationLoader.NotConnectedMessage)]
    [InlineData(true, "tenant.apps.googleusercontent.com", "refresh", false, GoogleHealthConfigurationLoader.NotConnectedMessage)]
    [InlineData(false, TestPlatform.ClientId, "refresh", false, GoogleHealthConfigurationLoader.NoClientMessage)]
    public async Task A_tenant_that_is_on_syncs_only_while_it_holds_a_token_its_instance_client_issued(
        bool platformConfigured, string? sessionClientId, string refreshToken, bool enabled, string? reason)
    {
        var secrets = new Dictionary<string, string> { ["refreshToken"] = refreshToken };
        if (sessionClientId is not null) secrets["clientId"] = sessionClientId;
        var loader = Loader(JsonDocument.Parse("""{"enabled":true}"""), secrets, platformConfigured);

        var configuration = await loader.LoadForTenantAsync(default);

        configuration.Enabled.Should().Be(enabled);
        configuration.NotSyncingReason.Should().Be(reason);
    }

    [Fact]
    public async Task A_tenant_the_person_turned_off_does_not_sync_whatever_its_grant()
    {
        var loader = Loader(
            JsonDocument.Parse("""{"enabled":false}"""),
            new Dictionary<string, string> { ["refreshToken"] = "refresh", ["clientId"] = TestPlatform.ClientId },
            platformConfigured: true);

        var configuration = await loader.LoadForTenantAsync(default);

        configuration.Enabled.Should().BeFalse();
        configuration.NotSyncingReason.Should().BeNull("the executor words a connector the person turned off");
    }

    [Fact]
    public async Task A_manual_sync_of_a_tenant_the_person_turned_off_never_reaches_the_connector()
    {
        var loader = Loader(
            JsonDocument.Parse("""{"enabled":false}"""),
            new Dictionary<string, string> { ["refreshToken"] = "refresh", ["clientId"] = TestPlatform.ClientId },
            platformConfigured: true);
        var service = new Mock<IConnectorService<GoogleHealthConnectorConfiguration>>(MockBehavior.Strict);
        using var provider = new ServiceCollection()
            .AddSingleton<IConnectorConfigurationLoader<GoogleHealthConnectorConfiguration>>(loader)
            .AddSingleton(service.Object)
            .BuildServiceProvider();

        var result = await new ConnectorSyncExecutor<IConnectorService<GoogleHealthConnectorConfiguration>, GoogleHealthConnectorConfiguration>()
            .ExecuteSyncAsync(provider, new SyncRequest(), default);

        result.Success.Should().BeFalse();
        result.Message.Should().Be(BaseConnectorConfiguration.TurnedOffMessage);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_stored_enabled_flag_does_not_override_the_grant()
    {
        var loader = Loader(
            JsonDocument.Parse("""{"enabled":true}"""), new Dictionary<string, string>(), platformConfigured: true);

        (await loader.LoadForTenantAsync(default)).Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_row_that_never_stored_an_enabled_flag_is_off_whatever_its_grant()
    {
        var loader = Loader(
            null,
            new Dictionary<string, string> { ["refreshToken"] = "refresh", ["clientId"] = TestPlatform.ClientId },
            platformConfigured: true);

        var configuration = await loader.LoadForTenantAsync(default);

        configuration.Enabled.Should().BeFalse();
        configuration.NotSyncingReason.Should().BeNull();
    }

    [Fact]
    public async Task A_tenant_with_no_row_stays_disabled()
    {
        var configurations = new Mock<IConnectorConfigurationService>();
        configurations.Setup(service => service.GetConfigurationAsync("GoogleHealth", It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectorConfigurationResponse?)null);

        var loader = Loader(configurations, platformConfigured: true);

        var configuration = await loader.LoadForTenantAsync(default);

        configuration.Enabled.Should().BeFalse();
        configuration.NotSyncingReason.Should().Be(BaseConnectorConfiguration.NotConfiguredMessage);
    }

    private static GoogleHealthConfigurationLoader Loader(
        JsonDocument? configuration, Dictionary<string, string> secrets, bool platformConfigured)
    {
        var configurations = new Mock<IConnectorConfigurationService>();
        configurations.Setup(service => service.GetConfigurationAsync("GoogleHealth", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "GoogleHealth",
                Configuration = configuration!
            });
        configurations.Setup(service => service.GetSecretsAsync("GoogleHealth", It.IsAny<CancellationToken>()))
            .ReturnsAsync(secrets);
        return Loader(configurations, platformConfigured);
    }

    private static GoogleHealthConfigurationLoader Loader(
        Mock<IConnectorConfigurationService> configurations, bool platformConfigured) =>
        new(
            new ConnectorConfigurationLoader<GoogleHealthConnectorConfiguration>(
                new ConnectorRegistration<GoogleHealthConnectorConfiguration>(new(), "GoogleHealth"),
                configurations.Object,
                NullLogger<ConnectorConfigurationLoader<GoogleHealthConnectorConfiguration>>.Instance,
                TimeProvider.System),
            platformConfigured ? TestPlatform.Options() : new FixedGoogleHealthPlatformSettings(new GoogleHealthPlatformOptions()));
}
