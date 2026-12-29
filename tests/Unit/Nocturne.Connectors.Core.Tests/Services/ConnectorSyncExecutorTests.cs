using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

public class ConnectorSyncExecutorTests
{
    [Fact]
    public void ConnectorId_IsTheRegisteredNameLowered()
    {
        Executor<AcmeConfiguration>().ConnectorId.Should().Be("acmepump");
    }

    [Fact]
    public void ConnectorId_PrefersTheDerivedTypesOwnRegistration()
    {
        // A connector configured by subclassing another connector's config (Gluroo extends
        // Nightscout) inherits its attribute too, and dispatching to the parent's id would run
        // the wrong connector.
        Executor<DerivedConfiguration>().ConnectorId.Should().Be("acmepumpplus");
    }

    [Fact]
    public void ConnectorId_UnregisteredConfiguration_Throws()
    {
        var build = () => Executor<UnregisteredConfiguration>();

        build.Should().Throw<InvalidOperationException>()
            .WithMessage("*ConnectorRegistrationAttribute*");
    }

    [Fact]
    public void ConnectorId_DerivedConfigurationWithoutItsOwnRegistration_Throws()
    {
        // Answering the parent's id here would register a second executor under it, and a trigger
        // resolves by enumeration order — one vendor's credentials fetching under another's trigger.
        var build = () => Executor<DerivedWithoutRegistrationConfiguration>();

        build.Should().Throw<InvalidOperationException>()
            .WithMessage("*ConnectorRegistrationAttribute*");
    }

    [Fact]
    public void AddConnectorSyncExecutor_TwoExecutorsClaimingOneId_Throws()
    {
        var services = new ServiceCollection()
            .AddConnectorSyncExecutor<ConnectorSyncExecutor<StubService<AcmeConfiguration>, AcmeConfiguration>>();

        var register = () => services
            .AddConnectorSyncExecutor<ConnectorSyncExecutor<OtherStubService, AcmeConfiguration>>();

        register.Should().Throw<InvalidOperationException>().WithMessage("*acmepump*");
    }

    [Fact]
    public async Task ExecuteSyncAsync_RunsTheSyncAsACallOfTheScopesTenantAndTheConnector()
    {
        var tenantId = Guid.NewGuid();
        var tenant = new Mock<ITenantAccessor>();
        tenant.SetupGet(t => t.TenantId).Returns(tenantId);
        var service = new CallRecordingService();
        using var provider = new ServiceCollection()
            .AddSingleton(tenant.Object)
            .AddSingleton<IConnectorConfigurationLoader<AcmeConfiguration>>(new AcmeLoader())
            .AddSingleton(service)
            .AddSingleton(new StoredSignInHolds().Open())
            .AddSingleton<IConnectorTokenCache>(new ConnectorTokenCache(TimeProvider.System))
            .BuildServiceProvider();

        await new ConnectorSyncExecutor<CallRecordingService, AcmeConfiguration>()
            .ExecuteSyncAsync(provider, new SyncRequest(), CancellationToken.None);

        service.Call.Should().NotBeNull();
        service.Call!.TenantId.Should().Be(tenantId);
        service.Call.ConnectorId.Should().Be("acmepump");
    }

    [Fact]
    public async Task ExecuteSyncAsync_ARunningLoaderDecision_RunsTheConnector()
    {
        var (result, service) = await ManualSyncAsync(
            """{"enabled":true,"url":"https://ns.example.com"}""", new Dictionary<string, string> { ["apiSecret"] = "s3cr3t" });

        result.Success.Should().BeTrue();
        service.Ran.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteSyncAsync_AMissingRequiredSetting_FailsWithTheLoadersReasonWithoutRunningTheConnector()
    {
        var (result, service) = await ManualSyncAsync("""{"enabled":true,"url":"https://ns.example.com"}""");

        const string reason = "Not syncing: ApiSecret is required but not configured.";
        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.NotSetUp);
        result.Message.Should().Be(reason);
        result.Errors.Should().Equal(reason);
        service.Ran.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteSyncAsync_AConnectorThePersonTurnedOff_FailsWithoutRunningTheConnector()
    {
        var (result, service) = await ManualSyncAsync(
            """{"enabled":false,"url":"https://ns.example.com"}""", new Dictionary<string, string> { ["apiSecret"] = "s3cr3t" });

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.TurnedOff);
        service.Ran.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteSyncAsync_ATenantWithNoConfigurationRow_FailsWithoutRunningTheConnector()
    {
        var (result, service) = await ManualSyncAsync(configuration: null);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.NotSetUp);
        service.Ran.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteSyncAsync_AnUnreadableAddress_FailsWithoutRunningTheConnector()
    {
        var (result, service) = await ManualSyncAsync(
            """{"enabled":true,"url":""}""", new Dictionary<string, string> { ["apiSecret"] = "s3cr3t" }, unreadable: ["url"]);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.UnreadableAddress);
        service.Ran.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteSyncAsync_AConfigurationThatCannotBeRead_FailsWithoutRunningTheConnector()
    {
        var (result, service) = await ManualSyncAsync(
            """{"enabled":true,"url":"https://ns.example.com"}""", readFails: true);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.UnreadableSettings);
        service.Ran.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteSyncAsync_ASecretThatCannotBeRead_FailsWithoutRunningTheConnector()
    {
        var (result, service) = await ManualSyncAsync(
            """{"enabled":true,"url":"https://ns.example.com"}""", secretsFail: true);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.UnreadableSettings);
        service.Ran.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteSyncAsync_ADisabledConfigurationWithNoReason_FailsAsTurnedOff()
    {
        var config = new AcmeConfiguration { Enabled = false };
        var service = new CallRecordingService();
        using var provider = new ServiceCollection()
            .AddSingleton<IConnectorConfigurationLoader<AcmeConfiguration>>(new AcmeLoader(config))
            .AddSingleton(service)
            .AddSingleton(new StoredSignInHolds().Open())
            .AddSingleton<IConnectorTokenCache>(new ConnectorTokenCache(TimeProvider.System))
            .BuildServiceProvider();

        var result = await new ConnectorSyncExecutor<CallRecordingService, AcmeConfiguration>()
            .ExecuteSyncAsync(provider, new SyncRequest(), CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.TurnedOff);
        service.Call.Should().BeNull();
    }

    [Fact]
    public async Task AManualSync_RunsAHeldConnector_EndsTheHold_AndClearsItsError()
    {
        var stored = await HeldAsync();
        var health = new Mock<IConnectorConfigurationService>();

        var result = await ManualSyncOfAsync(stored, health, _ => new SyncResult { Success = true });

        result.Success.Should().BeTrue();
        stored.Rows.Should().BeEmpty();
        health.Verify(h => h.UpdateHealthStateAsync(
            "AcmePump", null, null, string.Empty, null, It.IsAny<ConnectorFailedRead?>(), DateTime.MinValue, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AManualSyncThatCouldNotSignIn_EndsTheHoldAndLeavesTheError()
    {
        var stored = await HeldAsync();
        var health = new Mock<IConnectorConfigurationService>(MockBehavior.Strict);

        await ManualSyncOfAsync(stored, health,
            _ => new SyncResult { Success = false, Reason = ConnectorSyncReason.SignInUnavailable });

        stored.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task AManualSyncOfAConnectorThatIsNotHeld_WritesNoHealth()
    {
        var health = new Mock<IConnectorConfigurationService>(MockBehavior.Strict);

        var result = await ManualSyncOfAsync(new StoredSignInHolds(), health, _ => new SyncResult { Success = true });

        result.Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AManualSyncTheSourceRefuses_HoldsTheConnector(bool tokenProviderSaysSo, bool runReportsSuccess)
    {
        var stored = new StoredSignInHolds();

        await ManualSyncOfAsync(stored, new Mock<IConnectorConfigurationService>(MockBehavior.Strict), cache =>
        {
            if (tokenProviderSaysSo)
                cache.SetSignInFailure("AcmePump", Guid.Empty, ConnectorSyncReason.SignInCredentialsRefused);
            return new SyncResult
            {
                Success = runReportsSuccess,
                Reason = tokenProviderSaysSo ? null : ConnectorSyncReason.SignInSecretRefused,
            };
        });

        (await stored.Open().FindAsync(new AcmeConfiguration(), default))!.InForce.Should().BeTrue();
    }

    [Fact]
    public async Task AManualSyncThatThrowsAfterARefusal_HoldsTheConnector()
    {
        var stored = new StoredSignInHolds();

        var act = () => ManualSyncOfAsync(stored, new Mock<IConnectorConfigurationService>(MockBehavior.Strict), cache =>
        {
            cache.SetSignInFailure("AcmePump", Guid.Empty, ConnectorSyncReason.SignInCredentialsRefused);
            throw new HttpRequestException("later request failed");
        });

        await act.Should().ThrowAsync<HttpRequestException>();
        stored.Rows.Should().ContainKey("AcmePump");
    }

    [Fact]
    public async Task ARefusalOfAnEarlierRun_IsNotReadAsOneOfThisRun()
    {
        var stored = new StoredSignInHolds();
        var cache = new ConnectorTokenCache(TimeProvider.System);
        cache.SetSignInFailure("AcmePump", Guid.Empty, ConnectorSyncReason.SignInCredentialsRefused);

        await ManualSyncOfAsync(stored, new Mock<IConnectorConfigurationService>(MockBehavior.Strict),
            _ => new SyncResult { Success = true }, cache);

        stored.Rows.Should().BeEmpty();
    }

    private static async Task<StoredSignInHolds> HeldAsync()
    {
        var stored = new StoredSignInHolds();
        await stored.Open().StartIfRefusedAsync(
            new AcmeConfiguration(), ConnectorSyncReason.SignInCredentialsRefused, earlier: null);
        return stored;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASync_HoldsThePrivateAddressPermit_WhereItsAddressesAreApproved(bool approved)
    {
        var config = new AcmeConfiguration();
        if (approved)
            config.ApproveOrigins(["http://192.168.1.20:1337"]);
        IReadOnlyCollection<string>? during = null;
        using var provider = new ServiceCollection()
            .AddSingleton<IConnectorConfigurationLoader<AcmeConfiguration>>(new AcmeLoader(config))
            .AddSingleton(new ScriptedService(() =>
            {
                during = Nocturne.Infrastructure.Outbound.PrivateAddressPermit.Origins;
                return new SyncResult { Success = true };
            }))
            .AddSingleton(new StoredSignInHolds().Open())
            .AddSingleton<IConnectorTokenCache>(new ConnectorTokenCache(TimeProvider.System))
            .BuildServiceProvider();

        await new ConnectorSyncExecutor<ScriptedService, AcmeConfiguration>()
            .ExecuteSyncAsync(provider, new SyncRequest(), CancellationToken.None);

        during.Should().Equal(approved ? ["http://192.168.1.20:1337"] : []);
    }

    private static async Task<SyncResult> ManualSyncOfAsync(
        StoredSignInHolds stored,
        Mock<IConnectorConfigurationService> health,
        Func<IConnectorTokenCache, SyncResult> sync,
        IConnectorTokenCache? cache = null)
    {
        cache ??= new ConnectorTokenCache(TimeProvider.System);
        using var provider = new ServiceCollection()
            .AddSingleton<IConnectorConfigurationLoader<AcmeConfiguration>>(new AcmeLoader())
            .AddSingleton(new ScriptedService(() => sync(cache)))
            .AddSingleton(stored.Open())
            .AddSingleton(cache)
            .AddKeyedSingleton(ConnectorServiceKeys.Configuration, health.Object)
            .BuildServiceProvider();

        return await new ConnectorSyncExecutor<ScriptedService, AcmeConfiguration>()
            .ExecuteSyncAsync(provider, new SyncRequest(), CancellationToken.None);
    }

    private sealed class ScriptedService(Func<SyncResult> sync) : StubService<AcmeConfiguration>
    {
        public override Task<SyncResult> SyncDataAsync(
            SyncRequest request, AcmeConfiguration config, CancellationToken cancellationToken,
            ISyncProgressReporter? progressReporter = null) => Task.FromResult(sync());
    }

    private static async Task<(SyncResult Result, ManualSyncService Service)> ManualSyncAsync(
        string? configuration,
        Dictionary<string, string>? secrets = null,
        string[]? unreadable = null,
        bool readFails = false,
        bool secretsFail = false)
    {
        const string name = "ManualSync";
        var store = new Mock<IConnectorConfigurationService>();
        var read = store.Setup(s => s.GetConfigurationAsync(name, It.IsAny<CancellationToken>()));
        if (readFails)
            read.ThrowsAsync(new JsonException("malformed configuration"));
        else
            read.ReturnsAsync(configuration is null
                ? null
                : new ConnectorConfigurationResponse
                {
                    ConnectorName = name,
                    Configuration = JsonDocument.Parse(configuration),
                    UnreadableAddresses = unreadable ?? [],
                });

        var stored = store.Setup(s => s.GetSecretsAsync(name, It.IsAny<CancellationToken>()));
        if (secretsFail)
            stored.ThrowsAsync(new JsonException("malformed secrets"));
        else
            stored.ReturnsAsync(secrets ?? []);

        store.Setup(s => s.GetHealthStateAsync(name, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorHealthStateDto { IsHealthy = true });

        var loader = new ConnectorConfigurationLoader<ManualSyncConfiguration>(
            new ConnectorRegistration<ManualSyncConfiguration>(new ManualSyncConfiguration(), name),
            store.Object,
            NullLogger<ConnectorConfigurationLoader<ManualSyncConfiguration>>.Instance,
            TimeProvider.System);
        var service = new ManualSyncService();
        using var provider = new ServiceCollection()
            .AddSingleton<IConnectorConfigurationLoader<ManualSyncConfiguration>>(loader)
            .AddSingleton(service)
            .AddSingleton(new StoredSignInHolds().Open())
            .AddSingleton<IConnectorTokenCache>(new ConnectorTokenCache(TimeProvider.System))
            .BuildServiceProvider();

        var result = await new ConnectorSyncExecutor<ManualSyncService, ManualSyncConfiguration>()
            .ExecuteSyncAsync(provider, new SyncRequest(), CancellationToken.None);
        return (result, service);
    }

    private static ConnectorSyncExecutor<StubService<TConfig>, TConfig> Executor<TConfig>()
        where TConfig : BaseConnectorConfiguration => new();

    [ConnectorRegistration("AcmePump", "acme-service", "ACME", "ConnectSource.Nightscout", Manufacturer = null, Relay = false)]
    private class AcmeConfiguration : BaseConnectorConfiguration;

    [ConnectorRegistration("AcmePumpPlus", "acme-service", "ACME", "ConnectSource.Nightscout", Manufacturer = null, Relay = false)]
    private sealed class DerivedConfiguration : AcmeConfiguration;

    [ConnectorRegistration("ManualSync", "manual-service", "MANUAL", "ConnectSource.Nightscout", Manufacturer = null, Relay = false)]
    private sealed class ManualSyncConfiguration : BaseConnectorConfiguration
    {
        [ConnectorProperty(ConnectorPropertyKey.ApiSecret, Required = true, Secret = true)]
        public string ApiSecret { get; set; } = string.Empty;

        [ConnectorProperty(ConnectorPropertyKey.Url, Format = "uri")]
        public string Url { get; set; } = string.Empty;
    }

    private sealed class ManualSyncService : StubService<ManualSyncConfiguration>
    {
        public bool Ran { get; private set; }

        public override Task<SyncResult> SyncDataAsync(
            SyncRequest request, ManualSyncConfiguration config, CancellationToken cancellationToken,
            ISyncProgressReporter? progressReporter = null)
        {
            Ran = true;
            return Task.FromResult(new SyncResult { Success = true });
        }
    }

    private sealed class UnregisteredConfiguration : BaseConnectorConfiguration;

    private sealed class DerivedWithoutRegistrationConfiguration : AcmeConfiguration;

    /// <summary>A second service type over the same config, so two executors answer one id.</summary>
    private sealed class OtherStubService : StubService<AcmeConfiguration>;

    private sealed class AcmeLoader(AcmeConfiguration? config = null) : IConnectorConfigurationLoader<AcmeConfiguration>
    {
        public Task<AcmeConfiguration> LoadForTenantAsync(CancellationToken ct) =>
            Task.FromResult(config ?? new AcmeConfiguration());
    }

    /// <summary>Records the call its sync ran in.</summary>
    private sealed class CallRecordingService : StubService<AcmeConfiguration>
    {
        public ConnectorCall? Call { get; private set; }

        public override Task<SyncResult> SyncDataAsync(
            SyncRequest request, AcmeConfiguration config, CancellationToken cancellationToken,
            ISyncProgressReporter? progressReporter = null)
        {
            Call = ConnectorCall.Current;
            return Task.FromResult(new SyncResult());
        }
    }

    private class StubService<TConfig> : IConnectorService<TConfig>
        where TConfig : BaseConnectorConfiguration
    {
        public string ServiceName => nameof(StubService<TConfig>);
        public List<SyncDataType> SupportedDataTypes => [];
        public void Dispose() { }

        public virtual Task<SyncResult> SyncDataAsync(
            SyncRequest request, TConfig config, CancellationToken cancellationToken,
            ISyncProgressReporter? progressReporter = null) =>
            Task.FromResult(new SyncResult());

        public Task<SyncResult> SyncDataAsync(
            TConfig config, CancellationToken cancellationToken = default, DateTime? since = null,
            ISyncProgressReporter? progressReporter = null) =>
            Task.FromResult(new SyncResult());
    }
}
