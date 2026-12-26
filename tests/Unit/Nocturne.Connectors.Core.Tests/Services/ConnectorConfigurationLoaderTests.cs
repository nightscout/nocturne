using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
///     Regression tests for <see cref="ConnectorConfigurationLoader{TConfig}"/>.
///     A connector must only run for a tenant that has actually configured it. The startup
///     defaults carry <c>Enabled = true</c> (a property initializer), so when a tenant has no
///     config row the loader must explicitly disable the connector — otherwise every connector
///     polls every tenant with empty credentials, producing auth failures and
///     "configuration not found" health-state noise across all tenants.
/// </summary>
public class ConnectorConfigurationLoaderTests
{
    private const string ConnectorName = "TestConnector";

    private static ConnectorConfigurationLoader<LoaderTestConfig> CreateLoader(
        Mock<IConnectorConfigurationService> configService)
    {
        var registration = new ConnectorRegistration<LoaderTestConfig>(new LoaderTestConfig(), ConnectorName);
        return new ConnectorConfigurationLoader<LoaderTestConfig>(
            registration,
            configService.Object,
            NullLogger<ConnectorConfigurationLoader<LoaderTestConfig>>.Instance,
            TimeProvider.System);
    }

    [Fact]
    public async Task LoadForTenantAsync_DisablesConnector_WhenTenantHasNoConfigRow()
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectorConfigurationResponse?)null);
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());

        var config = await CreateLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeFalse(
            "a connector with no per-tenant config row must not run, even though the defaults set Enabled = true");
        config.NotSyncingReason.Should().Be(ConnectorSyncReason.NotSetUp);
        configService.Verify(
            s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()), Times.Never,
            "the secrets live on the row that does not exist");
    }

    [Fact]
    public async Task LoadForTenantAsync_LoadsConfig_WhenTenantHasConfigRow()
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true, \"username\": \"user@example.com\"}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());

        var config = await CreateLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeTrue("a configured, enabled tenant must still sync");
        config.Username.Should().Be("user@example.com", "the stored configuration must be applied");
    }

    [Fact]
    public async Task LoadForTenantAsync_DisablesConnector_WhenTheRowHoldsOnlyAnEnabledKeyInAnotherCase()
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"Enabled\": false}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());

        var config = await CreateLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeFalse("a disabled connector must not sync, whatever casing the flag was stored in");
        config.NotSyncingReason.Should().BeNull("the person turned it off, which the executor words itself");
    }

    [Fact]
    public async Task LoadForTenantAsync_DisablesConnector_WhenRequiredSecretMissing()
    {
        // The connector has an enabled config row (e.g. enabled via the UI toggle, or its
        // non-secret config saved) but its required secret was never provided.
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true, \"url\": \"https://ns.example.com\"}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());

        var config = await CreateRequiredSecretLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeFalse(
            "a connector enabled without its required credentials must not sync — it would fail authentication every cycle");
    }

    [Fact]
    public async Task LoadForTenantAsync_NamesTheMissingSetting_AsTheReasonItIsNotSyncing()
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());

        var config = await CreateRequiredSecretLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.NotSyncingReason.Should().Be(ConnectorSyncReason.NotSetUp);
        config.NotSyncingDetail.Should().Be("Not syncing: ApiSecret is required but not configured.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadForTenantAsync_DoesNotSync_WhenTheStoredConfigurationCannotBeRead(bool secretsFail)
    {
        var configService = new Mock<IConnectorConfigurationService>();
        var read = configService.Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()));
        if (secretsFail)
        {
            read.ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true}")
            });
            configService
                .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new JsonException("malformed secrets"));
        }
        else
        {
            read.ThrowsAsync(new JsonException("malformed configuration"));
        }

        var config = await CreateLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeFalse("the defaults a failed load seeds are not the tenant's settings");
        config.NotSyncingReason.Should().Be(ConnectorSyncReason.UnreadableSettings);
        configService.Verify(s => s.UpdateHealthStateAsync(
                ConnectorName,
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string>(),
                ConnectorSyncReason.UnreadableSettings,
                It.IsAny<ConnectorFailedRead?>(),
                It.IsAny<DateTime?>(),
                false,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LoadForTenantAsync_DoesNotSync_WhenTheStoredConfigurationIsNotAJsonObject()
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("[]")
            });

        var config = await CreateLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.NotSyncingReason.Should().Be(ConnectorSyncReason.UnreadableSettings);
    }

    public static TheoryData<Exception> Defects => new()
    {
        new InvalidOperationException("a bug"),
        new NullReferenceException(),
        new ArgumentException("a bug"),
    };

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task LoadForTenantAsync_LetsADefectInTheConfigurationReadFailTheRun(Exception defect)
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var load = () => CreateLoader(configService).LoadForTenantAsync(CancellationToken.None);

        (await load.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
        configService.Verify(HealthWrite(), Times.Never);
    }

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task LoadForTenantAsync_LetsADefectInTheSecretsReadFailTheRun(Exception defect)
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var load = () => CreateLoader(configService).LoadForTenantAsync(CancellationToken.None);

        (await load.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
        configService.Verify(HealthWrite(), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadForTenantAsync_LetsAStoreFailureReachTheCaller_NotRecordedAsAnUnreadableConfiguration(
        bool secretsFail)
    {
        var failure = new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException());
        var configService = new Mock<IConnectorConfigurationService>();
        var read = configService.Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()));
        if (secretsFail)
        {
            read.ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true}")
            });
            configService
                .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);
        }
        else
        {
            read.ThrowsAsync(failure);
        }

        var load = () => CreateLoader(configService).LoadForTenantAsync(CancellationToken.None);

        (await load.Should().ThrowAsync<ConnectorStoreUnavailableException>()).Which.Should().BeSameAs(failure);
        configService.Verify(HealthWrite(), Times.Never);
    }

    [Fact]
    public async Task LoadForTenantAsync_LetsTheCallersCancellationPropagate()
    {
        using var cts = new CancellationTokenSource();
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromException<ConnectorConfigurationResponse?>(new OperationCanceledException(cts.Token));
            });

        var load = () => CreateLoader(configService).LoadForTenantAsync(cts.Token);

        await load.Should().ThrowAsync<OperationCanceledException>();
        configService.Verify(HealthWrite(), Times.Never);
    }

    [Fact]
    public async Task LoadForTenantAsync_StillReturnsTheConfiguration_WhenTheHealthWriteFindsTheStoreDown()
    {
        var configService = AddressStore(["url"]);
        configService
            .Setup(s => s.GetHealthStateAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException()));

        var config = await CreateAddressLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.NotSyncingReason.Should().Be(ConnectorSyncReason.UnreadableAddress);
    }

    [Fact]
    public async Task LoadForTenantAsync_StillReturnsTheConfiguration_WhenTheHealthWriteTimesOut()
    {
        var configService = AddressStore(["url"]);
        configService
            .Setup(s => s.UpdateHealthStateAsync(
                ConnectorName, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException("statement timeout"));

        var config = await CreateAddressLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.NotSyncingReason.Should().Be(ConnectorSyncReason.UnreadableAddress);
    }

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task LoadForTenantAsync_LetsADefectInTheHealthWriteFailTheRun(Exception defect)
    {
        var configService = AddressStore(["url"]);
        configService
            .Setup(s => s.GetHealthStateAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ThrowsAsync(defect);

        var load = () => CreateAddressLoader(configService).LoadForTenantAsync(CancellationToken.None);

        (await load.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
    }

    [Fact]
    public async Task LoadForTenantAsync_LetsTheCallersCancellationPropagateFromTheHealthWrite()
    {
        using var cts = new CancellationTokenSource();
        var configService = AddressStore(["url"]);
        configService
            .Setup(s => s.GetHealthStateAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromException<ConnectorHealthStateDto?>(new OperationCanceledException(cts.Token));
            });

        var load = () => CreateAddressLoader(configService).LoadForTenantAsync(cts.Token);

        await load.Should().ThrowAsync<OperationCanceledException>();
    }

    private static System.Linq.Expressions.Expression<Func<IConnectorConfigurationService, Task>> HealthWrite() =>
        s => s.UpdateHealthStateAsync(
            ConnectorName, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
            It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>());

    [Fact]
    public async Task LoadForTenantAsync_KeepsConnectorEnabled_WhenRequiredSecretProvided()
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true, \"url\": \"https://ns.example.com\"}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["apiSecret"] = "s3cr3t" });

        var config = await CreateRequiredSecretLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeTrue("a connector with its required credentials present must sync");
        config.ApiSecret.Should().Be("s3cr3t", "the required secret must be applied from the secret store");
    }

    /// <summary>
    ///     Skipping an incomplete connector is right, but doing it silently is not: the tenant turned
    ///     it on, and with only a debug log it reports healthy forever while never syncing once. A
    ///     CareLink connector sat in exactly that state for seven weeks because its username was blank.
    /// </summary>
    [Fact]
    public async Task LoadForTenantAsync_RecordsWhyItIsNotSyncing_WhenRequiredConfigurationMissing()
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        configService
            .Setup(s => s.GetHealthStateAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto { IsHealthy = true });

        await CreateRequiredSecretLoader(configService).LoadForTenantAsync(CancellationToken.None);

        configService.Verify(s => s.UpdateHealthStateAsync(
                ConnectorName,
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.Is<string>(m => m.Contains("ApiSecret") && m.Contains("required")),
                ConnectorSyncReason.NotSetUp,
                It.IsAny<ConnectorFailedRead?>(),
                It.IsAny<DateTime?>(),
                false,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "the tenant must be told which setting is missing, not left looking healthy");
    }

    [Fact]
    public async Task LoadForTenantAsync_StampsTheHealthErrorWithTheInjectedClock()
    {
        var now = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        configService
            .Setup(s => s.GetHealthStateAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto { IsHealthy = true });
        var registration = new ConnectorRegistration<RequiredSecretTestConfig>(new RequiredSecretTestConfig(), ConnectorName);
        var loader = new ConnectorConfigurationLoader<RequiredSecretTestConfig>(
            registration,
            configService.Object,
            NullLogger<ConnectorConfigurationLoader<RequiredSecretTestConfig>>.Instance,
            new FakeTimeProvider(now));

        await loader.LoadForTenantAsync(CancellationToken.None);

        configService.Verify(s => s.UpdateHealthStateAsync(
                ConnectorName,
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string>(),
                It.IsAny<ConnectorSyncReason?>(),
                It.IsAny<ConnectorFailedRead?>(),
                now.UtcDateTime,
                false,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    ///     The loader runs every poll cycle, so an unchanged message must not be rewritten each time.
    /// </summary>
    [Fact]
    public async Task LoadForTenantAsync_DoesNotRewriteHealthState_WhenAlreadyRecorded()
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        configService
            .Setup(s => s.GetHealthStateAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto
            {
                IsHealthy = false,
                LastErrorMessage = "Not syncing: ApiSecret is required but not configured.",
                LastErrorReason = ConnectorSyncReason.NotSetUp
            });

        await CreateRequiredSecretLoader(configService).LoadForTenantAsync(CancellationToken.None);

        configService.Verify(s => s.UpdateHealthStateAsync(
                It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task LoadForTenantAsync_NamesEveryMissingRequiredSetting()
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse("{\"enabled\": true}")
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        configService
            .Setup(s => s.GetHealthStateAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto { IsHealthy = true });
        var loader = new ConnectorConfigurationLoader<TwoRequiredTestConfig>(
            new ConnectorRegistration<TwoRequiredTestConfig>(new TwoRequiredTestConfig(), ConnectorName),
            configService.Object,
            NullLogger<ConnectorConfigurationLoader<TwoRequiredTestConfig>>.Instance,
            TimeProvider.System);

        await loader.LoadForTenantAsync(CancellationToken.None);

        configService.Verify(s => s.UpdateHealthStateAsync(
                ConnectorName,
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                "Not syncing: Username, ApiSecret are required but not configured.",
                ConnectorSyncReason.NotSetUp,
                It.IsAny<ConnectorFailedRead?>(),
                It.IsAny<DateTime?>(),
                false,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LoadForTenantAsync_KeepsConnectorEnabled_WhenOnlyAnAddressThatFallsBackIsUnreadable()
    {
        var configService = AddressStore(["realtimeUrl"]);

        var config = await CreateAddressLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeTrue("a blank real-time address falls back to the URL the tenant named");
        config.UnreadableAddresses.Should().BeEmpty();
        configService.Verify(s => s.UpdateHealthStateAsync(
                It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData("legacyUrl")]
    [InlineData("syncIntervalMinutes")]
    public async Task LoadForTenantAsync_KeepsConnectorEnabled_WhenTheUnreadableKeyIsNotAnAddressOfTheConnector(string key)
    {
        var configService = AddressStore([key]);

        var config = await CreateAddressLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeTrue("the connector has no field the person could enter again");
        config.UnreadableAddresses.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadForTenantAsync_DisablesConnector_WhenAnAddressThatCannotFallBackIsUnreadable()
    {
        var configService = AddressStore(["url", "realtimeUrl"]);

        var config = await CreateAddressLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeFalse();
        config.UnreadableAddresses.Should().Equal("url");
        config.NotSyncingReason.Should().Be(ConnectorSyncReason.UnreadableAddress);
        configService.Verify(s => s.UpdateHealthStateAsync(
                ConnectorName,
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string>(),
                ConnectorSyncReason.UnreadableAddress,
                It.IsAny<ConnectorFailedRead?>(),
                It.IsAny<DateTime?>(),
                false,
                It.IsAny<CancellationToken>()),
            Times.Once,
            "the unreadable address is the reason, not a missing required value");
    }

    [Fact]
    public async Task LoadForTenantAsync_DoesNotReportAnUnreadableAddress_OnADisabledConnector()
    {
        var configService = AddressStore(["url"], enabled: false);

        var config = await CreateAddressLoader(configService).LoadForTenantAsync(CancellationToken.None);

        config.Enabled.Should().BeFalse();
        configService.Verify(s => s.UpdateHealthStateAsync(
                It.IsAny<string>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string>(),
                It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static Mock<IConnectorConfigurationService> AddressStore(IReadOnlyList<string> unreadable, bool enabled = true)
    {
        var configService = new Mock<IConnectorConfigurationService>();
        configService
            .Setup(s => s.GetConfigurationAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = ConnectorName,
                Configuration = JsonDocument.Parse(
                    $$"""{"enabled":{{(enabled ? "true" : "false")}},"url":"","realtimeUrl":""}"""),
                UnreadableAddresses = unreadable,
            });
        configService
            .Setup(s => s.GetSecretsAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        configService
            .Setup(s => s.GetHealthStateAsync(ConnectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto { IsHealthy = true });
        return configService;
    }

    private static ConnectorConfigurationLoader<AddressTestConfig> CreateAddressLoader(
        Mock<IConnectorConfigurationService> configService) =>
        new(
            new ConnectorRegistration<AddressTestConfig>(new AddressTestConfig(), ConnectorName),
            configService.Object,
            NullLogger<ConnectorConfigurationLoader<AddressTestConfig>>.Instance,
            TimeProvider.System);

    private static ConnectorConfigurationLoader<RequiredSecretTestConfig> CreateRequiredSecretLoader(
        Mock<IConnectorConfigurationService> configService)
    {
        var registration = new ConnectorRegistration<RequiredSecretTestConfig>(new RequiredSecretTestConfig(), ConnectorName);
        return new ConnectorConfigurationLoader<RequiredSecretTestConfig>(
            registration,
            configService.Object,
            NullLogger<ConnectorConfigurationLoader<RequiredSecretTestConfig>>.Instance,
            TimeProvider.System);
    }

    private sealed class LoaderTestConfig : BaseConnectorConfiguration
    {
        public LoaderTestConfig() => ConnectSource = ConnectSource.Dexcom;

        public string Username { get; set; } = string.Empty;
    }

    private sealed class RequiredSecretTestConfig : BaseConnectorConfiguration
    {
        public RequiredSecretTestConfig() => ConnectSource = ConnectSource.Nightscout;

        [ConnectorProperty(ConnectorPropertyKey.ApiSecret, Required = true, Secret = true)]
        public string ApiSecret { get; set; } = string.Empty;
    }

    private sealed class TwoRequiredTestConfig : BaseConnectorConfiguration
    {
        public TwoRequiredTestConfig() => ConnectSource = ConnectSource.Nightscout;

        [ConnectorProperty(ConnectorPropertyKey.Username, Required = true)]
        public string Username { get; set; } = string.Empty;

        [ConnectorProperty(ConnectorPropertyKey.ApiSecret, Required = true, Secret = true)]
        public string ApiSecret { get; set; } = string.Empty;
    }

    private sealed class AddressTestConfig : BaseConnectorConfiguration
    {
        public AddressTestConfig() => ConnectSource = ConnectSource.Nightscout;

        [ConnectorProperty(ConnectorPropertyKey.Url, Format = "uri")]
        public string Url { get; set; } = string.Empty;

        [ConnectorProperty(ConnectorPropertyKey.RealtimeUrl, Format = "uri", BlankFallsBackToTenantAddress = true)]
        public string RealtimeUrl { get; set; } = string.Empty;
    }
}
