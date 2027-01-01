using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.Services.Connectors;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Nightscout;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using SocketIOClient;
using SocketIOClient.Common;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

public class NightscoutRealtimeListenerTests
{
    /// <summary>
    /// Cuts a dial of the discard port short of the production cap and the reconnect backoff. The
    /// tests read only the warning that follows, which the service logs whatever ended the connect.
    /// </summary>
    private static readonly TimeSpan ConnectBudget = TimeSpan.FromSeconds(1);

    /// <summary>
    /// StartRealtimeListenersAsync should complete without throwing when there
    /// are no active tenants in the database.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_NoTenants_DoesNotThrow()
    {
        // Arrange — empty database (no tenants)
        using var db = TestDbContextFactory.CreateSqlite();

        var serviceProvider = BuildServiceProvider(db);
        var sut = new NightscoutConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NightscoutConnectorBackgroundService>.Instance, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        // Act & Assert — should not throw
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
    }

    /// <summary>
    /// StopRealtimeListenersAsync should be safe to call even when no listeners
    /// have been started (i.e. the socket client dictionary is empty).
    /// </summary>
    [Fact]
    public async Task StopRealtimeListenersAsync_NoListenersStarted_DoesNotThrow()
    {
        // Arrange
        using var db = TestDbContextFactory.CreateSqlite();

        var serviceProvider = BuildServiceProvider(db);
        var sut = new NightscoutConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NightscoutConnectorBackgroundService>.Instance, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        // Act & Assert — should not throw
        await InvokeStopRealtimeListenersAsync(sut);
    }

    /// <summary>
    /// StopRealtimeListenersAsync should be safe to call multiple times in a row.
    /// </summary>
    [Fact]
    public async Task StopRealtimeListenersAsync_CalledTwice_DoesNotThrow()
    {
        // Arrange
        using var db = TestDbContextFactory.CreateSqlite();

        var serviceProvider = BuildServiceProvider(db);
        var sut = new NightscoutConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NightscoutConnectorBackgroundService>.Instance, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        // Act & Assert — should not throw on repeated calls
        await InvokeStopRealtimeListenersAsync(sut);
        await InvokeStopRealtimeListenersAsync(sut);
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_CredentialsTheSourceRefused_AreNotSent()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var sent = new ConcurrentQueue<string>();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = "http://127.0.0.1:1", ApiSecret = "refused" };
        var holds = new StoredSignInHolds();
        var serviceProvider = BuildServiceProvider(db, config, sent, holds: holds);

        async Task PassAsync() => await InvokeStartRealtimeListenersAsync(
            new NightscoutConnectorBackgroundService(
                serviceProvider,
                new ConnectorSyncBudget(),
                Mock.Of<IJobLedger>(),
                serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
                NullLogger<NightscoutConnectorBackgroundService>.Instance, TimeProvider.System),
            CancellationToken.None);

        await holds.Open().StartIfRefusedAsync(config, ConnectorSyncReason.SignInSecretRefused, earlier: null);
        await PassAsync();
        sent.Should().BeEmpty();

        holds.Rows.Clear();
        await PassAsync();
        sent.Should().NotBeEmpty("without the hold the listener asks the site");
    }

    /// <summary>
    /// When a tenant exists but the connector config is disabled, StartRealtimeListenersAsync
    /// should skip that tenant without throwing.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_DisabledConnector_SkipsTenant()
    {
        // Arrange — one tenant with a disabled connector config
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = false,
            Url = "http://nightscout.example.com",
        };

        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NightscoutConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NightscoutConnectorBackgroundService>.Instance, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        // Act & Assert — should skip the tenant without throwing
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
    }

    /// <summary>
    /// When a tenant exists but the connector config has no URL, StartRealtimeListenersAsync
    /// should skip that tenant without throwing.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_EmptyUrl_SkipsTenant()
    {
        // Arrange — one tenant with no URL configured
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = true,
            Url = "",
        };

        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NightscoutConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NightscoutConnectorBackgroundService>.Instance, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        // Act & Assert — should skip the tenant without throwing
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
    }

    /// <summary>
    /// A store that is down is the one failure of the configuration load a listener skips the tenant
    /// for. A defect, and the service's own cancellation, are not.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_StoreDownLoadingTheConfiguration_LogsItAndSkipsTenant()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(
            db, loadFailure: () => new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException()));
        var sut = NewService(serviceProvider, logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e => e.Message.Contains("Failed to load Nightscout config"));
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_DefectLoadingTheConfiguration_IsNotLoggedAsAFailedLoad()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, loadFailure: () => new InvalidOperationException("a bug"));
        var sut = NewService(serviceProvider, logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().NotContain(e => e.Message.Contains("Failed to load Nightscout config"));
        logger.Entries.Should().Contain(e => e.Message.Contains("Unexpected error starting real-time listener"));
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_CancelledLoadingTheConfiguration_Propagates()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        using var cts = new CancellationTokenSource();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, loadFailure: () =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        });
        var sut = NewService(serviceProvider, logger);

        var start = () => InvokeStartRealtimeListenersAsync(sut, cts.Token);

        await start.Should().ThrowAsync<OperationCanceledException>();
        logger.Entries.Should().NotContain(e => e.Message.Contains("Failed to load Nightscout config"));
    }

    private static NightscoutConnectorBackgroundService NewService(
        IServiceProvider serviceProvider, ILogger<NightscoutConnectorBackgroundService> logger) =>
        new(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            logger, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

    /// <summary>A service that cuts a connect or a close short only when the test moves <paramref name="clock"/>, however loaded the machine is.</summary>
    private static NightscoutConnectorBackgroundService NewService(
        IServiceProvider serviceProvider, ILogger<NightscoutConnectorBackgroundService> logger, FakeTimeProvider clock) =>
        new(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            logger, clock)
        {
            ConnectTimeout = TimeSpan.FromHours(1),
        };

    /// <summary>
    /// A tenant with an enabled connector pointing at an unreachable instance must fall back to
    /// polling. Regression test for the reconnection-budget overflow: the resulting
    /// ArgumentOutOfRangeException was swallowed by the per-tenant catch, so the only visible
    /// symptom was a recurring warning and no listener ever starting.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_UnreachableInstance_DoesNotFailOnReconnectionBudget()
    {
        // Arrange — one tenant pointing at a closed port (discard service)
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = true,
            Url = "http://127.0.0.1:9",
        };

        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NightscoutConnectorBackgroundService(serviceProvider, new ConnectorSyncBudget(), Mock.Of<IJobLedger>(), serviceProvider.GetRequiredService<ActiveTenantSnapshot>(), logger, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        // Act
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        // Assert — the connect failed (nothing is listening on port 9), but it must have failed by
        // actually attempting to connect, not by rejecting our own options.
        Assert.DoesNotContain(logger.Entries, e => e.Exception is ArgumentOutOfRangeException);
    }

    /// <summary>
    /// Tenants may store a bare host with no scheme; the polling path normalises this via
    /// <see cref="ConnectorUrl.ResolveBase"/>. The listener must reach the connect step against
    /// the same resolved origin rather than be turned away by its absolute-URI guard.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SchemelessUrl_ConnectsToResolvedOrigin()
    {
        // Arrange — a bare host, as three production tenants have stored
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = true,
            Url = "127.0.0.1:9",
        };

        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NightscoutConnectorBackgroundService(serviceProvider, new ConnectorSyncBudget(), Mock.Of<IJobLedger>(), serviceProvider.GetRequiredService<ActiveTenantSnapshot>(), logger, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        // Act
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        // Assert
        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect Socket.IO")
            && e.Message.Contains("https://127.0.0.1:9"));
    }

    [Theory]
    [InlineData("http://127.0.0.1:9")]
    [InlineData]
    public async Task StartRealtimeListenersAsync_ConnectsUnderThePermitForTheApprovedOrigins(params string[] approved)
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = "http://127.0.0.1:9" };
        config.ApproveOrigins(approved);
        var held = new ConcurrentQueue<IReadOnlyCollection<string>>();
        var serviceProvider = BuildServiceProvider(db, config, network: () => new PermitRecorder(held));
        var sut = NewService(
            serviceProvider, NullLogger<NightscoutConnectorBackgroundService>.Instance, new FakeTimeProvider());

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        held.Should().NotBeEmpty().And.OnlyContain(origins => origins.SequenceEqual(approved));
    }

    /// <summary>
    /// A deployment can keep polling behind a restricted REST adapter while connecting the
    /// listener to the original Nightscout Socket.IO origin.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_RealtimeUrlConfigured_UsesRealtimeOrigin()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = true,
            Url = "http://rest-adapter.invalid",
            RealtimeUrl = "http://127.0.0.1:9",
        };

        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NightscoutConnectorBackgroundService(serviceProvider, new ConnectorSyncBudget(), Mock.Of<IJobLedger>(), serviceProvider.GetRequiredService<ActiveTenantSnapshot>(), logger, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect Socket.IO")
            && e.Message.Contains("http://127.0.0.1:9"));
        logger.Entries.Should().NotContain(e => e.Message.Contains("rest-adapter.invalid"));
    }

    /// <summary>
    /// A socket that lost its connection reports Connected == false, but stays in the tracking
    /// dictionary. A repeat listener-startup pass must evict and dispose it so a
    /// fresh client can take its place, rather than treating the tenant as already covered.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_TrackedClientDisconnected_EvictsDeadClient()
    {
        // Arrange — one tenant with an already-tracked client that is not connected
        var tenantId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant");

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = true,
            Url = "http://127.0.0.1:9",
        };

        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NightscoutConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NightscoutConnectorBackgroundService>.Instance, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        var dead = new SocketIO(new Uri("http://127.0.0.1:9"));
        SocketClients(sut)[tenantId] = dead;

        // Act
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        // Assert — the dead client is gone (the replacement connect fails; the tenant polls meanwhile)
        Assert.DoesNotContain(dead, SocketClients(sut).Values);
    }

    /// <summary>
    /// A stored URL the resolver refuses is the listener's to report: it cannot connect, and
    /// letting the rejection reach the per-tenant catch would file it as an unexpected error.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_UnresolvableUrl_ReportsItAndSkipsTenant()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = true,
            Url = "ftp://x",
        };

        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NightscoutConnectorBackgroundService(
            serviceProvider, new ConnectorSyncBudget(), Mock.Of<IJobLedger>(), serviceProvider.GetRequiredService<ActiveTenantSnapshot>(), logger, TimeProvider.System)
        {
            ConnectTimeout = ConnectBudget,
        };

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("cannot be resolved to an absolute http(s) URL")
            && e.Message.Contains("test-tenant"));
        logger.Entries.Should().NotContain(e =>
            e.Message.Contains("Unexpected error starting real-time listener"));
        logger.Entries.Should().NotContain(e => e.Message.Contains("Failed to connect Socket.IO"));
    }

    /// <summary>
    /// The connect cap runs on the injected clock: an instance that accepts the connection and never
    /// answers is given up on when fake time passes the cap, however little real time has gone by.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_UnresponsiveInstance_GivesUpWhenTheClockPassesTheCap()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        var port = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port;

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = true,
            Url = $"http://127.0.0.1:{port}",
        };

        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = NewService(serviceProvider, logger, clock);

        var start = InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        using var accepted = await silent.AcceptTcpClientAsync().WaitAsync(Eventually.DefaultPatience);
        Assert.False(start.IsCompleted);

        await GiveUpAsync(start, clock);

        logger.Entries.Should().Contain(e => e.Message.Contains("Failed to connect Socket.IO"));
        Assert.Empty(SocketClients(sut));
    }

    /// <summary>
    /// A site behind a proxy that admits only a secret path serves Socket.IO under that path. The
    /// handshake has to ask there, carrying the URL's query, or it reaches nothing that answers.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteUnderASubPath_HandshakesUnderThatPath()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        using var site = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        site.Start();
        var port = ((System.Net.IPEndPoint)site.LocalEndpoint).Port;

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = true,
            Url = $"http://127.0.0.1:{port}/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI/?token=reader-abc123&key=a+b%2Bc",
        };

        var clock = new FakeTimeProvider();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = NewService(serviceProvider, new ListLogger<NightscoutConnectorBackgroundService>(), clock);

        var start = InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        using var request = await FirstRequestAsync(site);

        await GiveUpAsync(start, clock);

        request.Line.Should().StartWith("GET /AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI/socket.io/");
        request.Line.Should().Contain("&token=reader-abc123&key=a+b%2Bc ",
            "the handshake carries the query exactly as the reads send it, a + included");
        NightscoutAddress.Resolve(config.Url).For("api/v1/status")
            .Should().EndWith("?token=reader-abc123&key=a+b%2Bc");
    }

    /// <summary>
    /// The stored configuration holds only the shown form of the address, so the listener has to take
    /// the full one from the connector's own loader, or it handshakes where nothing answers.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SubPathStoredEncrypted_HandshakesUnderTheFullPath()
    {
        const string pathSecret = "AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI";
        var tenantId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant");
        using var site = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        site.Start();
        var port = ((System.Net.IPEndPoint)site.LocalEndpoint).Port;

        using var context = db.CreateContext(tenantId);
        var stored = new ConnectorConfigurationService(
            new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
            new SubjectRepository(context.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(context.AsFactory()),
            new MarkingSecrets(),
            Mock.Of<ISignalRBroadcastService>(),
            new AuditContext(),
            Mock.Of<ITenantAccessor>(),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);
        await stored.SaveConfigurationAsync("nightscout", JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
            new { enabled = true, url = $"http://127.0.0.1:{port}/{pathSecret}/?token=reader-abc123" })));
        context.ConnectorConfigurations.AsNoTracking().Single().ConfigurationJson.Should().NotContain(pathSecret);

        var clock = new FakeTimeProvider();
        var serviceProvider = BuildServiceProvider(db, stored: stored);
        var sut = NewService(serviceProvider, new ListLogger<NightscoutConnectorBackgroundService>(), clock);

        var start = InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        using var request = await FirstRequestAsync(site);

        await GiveUpAsync(start, clock);

        request.Line.Should().StartWith($"GET /{pathSecret}/socket.io/").And.Contain("token=reader-abc123");
    }

    /// <summary>
    /// A real-time address that no longer decrypts reads as unset, so the listener connects to the
    /// Nightscout URL as it does when no real-time address was given.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_RealtimeUrlUnreadable_ListensOnTheNightscoutUrl()
    {
        const string sitePath = "site-path";
        var tenantId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant");
        using var site = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        site.Start();
        var port = ((System.Net.IPEndPoint)site.LocalEndpoint).Port;

        using var context = db.CreateContext(tenantId);
        var stored = new ConnectorConfigurationService(
            new ConnectorConfigurationRepository(context.AsFactory(), time: TimeProvider.System),
            new SubjectRepository(context.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(context.AsFactory()),
            new MarkingSecrets(),
            Mock.Of<ISignalRBroadcastService>(),
            new AuditContext(),
            Mock.Of<ITenantAccessor>(),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);
        await stored.SaveConfigurationAsync("nightscout", JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(
            new { enabled = true, url = $"http://127.0.0.1:{port}/{sitePath}", realtimeUrl = "http://127.0.0.1:9/live" })));
        var row = context.ConnectorConfigurations.Single();
        row.EncryptedAddressesJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["url"] = $"{MarkingSecrets.Mark}http://127.0.0.1:{port}/{sitePath}",
            ["realtimeUrl"] = "previous-key:http://127.0.0.1:9/live",
        });
        await context.SaveChangesAsync();
        (await stored.GetConfigurationAsync("nightscout"))!.UnreadableAddresses.Should().Equal("realtimeUrl");

        var clock = new FakeTimeProvider();
        var serviceProvider = BuildServiceProvider(db, stored: stored);
        var sut = NewService(serviceProvider, new ListLogger<NightscoutConnectorBackgroundService>(), clock);

        var start = InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        using var request = await FirstRequestAsync(site);

        await GiveUpAsync(start, clock);

        request.Line.Should().StartWith($"GET /{sitePath}/socket.io/");
    }

    /// <summary>
    /// A site behind a proxy that refuses the WebSocket handshake is listened to on polling.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteRefusingTheWebSocketUpgrade_ListensOnPolling()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();

        var config = new NightscoutConnectorConfiguration
        {
            Enabled = true,
            Url = app.Urls.Single(),
        };

        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sent = new ConcurrentQueue<string>();
        var serviceProvider = BuildServiceProvider(db, config, sent);
        var sut = NewService(serviceProvider, logger, clock);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        try
        {
            var client = OnlyClient(sut, logger);
            client.Connected.Should().BeTrue();
            client.Options.Transport.Should().Be(TransportProtocol.Polling);
            site.WebSocketRequests.Should().Be(1);
            logger.Entries.Should().Contain(e => e.Message.Contains("WebSocket upgrade failed"));
            logger.Entries.Should().NotContain(e => e.Message.Contains("Failed to connect Socket.IO"));
            AssertEachRequestWentThroughTheRealtimeClient(site, sent);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A site that restarts forgets the listener's session and answers each poll of it 400. The
    /// listener must give the session up rather than poll it again as fast as the site answers.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteForgetsThePollingSession_StopsPollingIt()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            var client = OnlyClient(sut, logger);
            client.Connected.Should().BeTrue();

            var before = site.Requests.Count;
            site.Restart(refuseHandshakes: true);
            await Task.Delay(TimeSpan.FromSeconds(2));
            var sent = site.Requests.Count - before;

            sent.Should().BeLessThanOrEqualTo(3, $"the site was sent {sent} requests in two seconds");
            client.Connected.Should().BeFalse();

            // A connection lost this soon counts as a failed connect: the tenant is held.
            before = site.Requests.Count;
            await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
            site.Requests.Count.Should().Be(before);
            SocketClients(sut).Should().BeEmpty();

            clock.Advance(RealtimeReconnectBackoff.FirstDelay);
            await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
            site.Requests.Count.Should().Be(before + 1, "the hold has passed, and the refused handshake fails at once");
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A site that answers the handshake 400, on a WebSocket and then on polling, fails the connect at
    /// once, and is asked again only after a hold that doubles with each failure in a row, not on every
    /// supervision pass.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteRefusingTheHandshake_IsAskedAgainOnlyAfterAGrowingHold()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite();
        site.Restart(refuseHandshakes: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var sut = NewRefusedUpgradeService(db, config, clock);

        async Task<int> PassAsync()
        {
            var before = site.Requests.Count;
            await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
            return site.Requests.Count - before;
        }

        (await PassAsync()).Should().Be(2);
        (await PassAsync()).Should().Be(0);

        clock.Advance(RealtimeReconnectBackoff.FirstDelay / 2 - TimeSpan.FromSeconds(1));
        (await PassAsync()).Should().Be(0);
        clock.Advance(RealtimeReconnectBackoff.FirstDelay / 2 + TimeSpan.FromSeconds(1));
        (await PassAsync()).Should().Be(2);

        clock.Advance(RealtimeReconnectBackoff.FirstDelay - TimeSpan.FromSeconds(1));
        (await PassAsync()).Should().Be(0);
        clock.Advance(RealtimeReconnectBackoff.FirstDelay + TimeSpan.FromSeconds(1));
        (await PassAsync()).Should().Be(2);

        SocketClients(sut).Should().BeEmpty();
    }

    /// <summary>
    /// A connection that lasted and is then lost, as when the site restarts, is connected again within
    /// seconds, without waiting for the next supervision pass.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_ConnectionThatLastedIsLost_ConnectsAgainSoon()
    {
        var tenantId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            var lost = OnlyClient(sut, logger);
            clock.Advance(RealtimeReconnectBackoff.StableConnection);

            site.Restart();
            var lostAt = clock.GetUtcNow();
            await PassQuickRetryAsync(logger, clock, attempt: 0);
            var client = await ConnectedAgainAsync(sut, tenantId, lost, logger);

            client.Options.Transport.Should().Be(TransportProtocol.Polling);
            (clock.GetUtcNow() - lostAt).Should().BeLessThan(ConnectorRealtimeSupervisor.SupervisionInterval / 2);
            site.WebSocketRequests.Should().Be(1, "the site's upgrade is known to fail");
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A site that is still starting when the first retry comes is asked again on a short escalating
    /// schedule, so a restart that takes a minute costs a minute of live data, not a hold of several.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteSlowToRestart_IsConnectedWhenItIsBack()
    {
        var tenantId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            var lost = OnlyClient(sut, logger);
            clock.Advance(RealtimeReconnectBackoff.StableConnection);

            site.Restart(refuseHandshakes: true);
            var lostAt = clock.GetUtcNow();
            var before = site.Requests.Count;
            await PassQuickRetryAsync(logger, clock, attempt: 0);
            await PassQuickRetryAsync(logger, clock, attempt: 1);

            // Retry 3 is scheduled only once retry 2 was refused, so the site comes back after both.
            await QuickRetryScheduledAsync(logger, attempt: 2);
            site.Requests.Count.Should().BeGreaterThanOrEqualTo(before + 2, "each retry was a refused handshake");
            site.Restart();
            clock.Advance(RealtimeReconnectBackoff.QuickRetryWait(2, jitter: 1));
            await ConnectedAgainAsync(sut, tenantId, lost, logger);

            (clock.GetUtcNow() - lostAt).Should().BeLessThan(TimeSpan.FromMinutes(2));
            logger.Messages.Should().NotContain(m => m.Contains("again before"), "no retry was held");
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A site still down after every quick retry is held as a failed connect, so the supervision pass
    /// that follows does not dial it.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteStillDownAfterTheQuickRetries_IsHeld()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            clock.Advance(RealtimeReconnectBackoff.StableConnection);

            site.Restart(refuseHandshakes: true);
            for (var attempt = 0; attempt < RealtimeReconnectBackoff.QuickRetries.Length; attempt++)
                await PassQuickRetryAsync(logger, clock, attempt);
            await Eventually.UntilAsync(
                "the listener to be held", () => logger.Messages.Any(m => m.Contains("again before")));

            var before = site.Requests.Count;
            await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
            site.Requests.Count.Should().Be(before);
            SocketClients(sut).Should().BeEmpty();
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// Some hosts end every connection at 300 s. Each such loss is an ordinary one, reconnected within
    /// seconds, and never puts the tenant into a hold.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_HostEndingEveryConnectionAt300Seconds_IsNeverHeld()
    {
        var tenantId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            var current = OnlyClient(sut, logger);

            for (var cut = 0; cut < 3; cut++)
            {
                clock.Advance(TimeSpan.FromSeconds(299));
                site.Restart();
                await PassQuickRetryAsync(logger, clock, attempt: 0, cut + 1);
                current = await ConnectedAgainAsync(sut, tenantId, current, logger);
            }

            logger.Messages.Should().NotContain(m => m.Contains("soon after it connected"));
            logger.Messages.Should().NotContain(m => m.Contains("again before"));
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// The connection a retry made can be lost before the retry that made it has returned. That loss is
    /// retried like any other, not taken for one the finished series still handles.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_ConnectionLostBeforeItsRetryHasReturned_ConnectsAgainSoon()
    {
        var tenantId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        using var retryMayReturn = new ManualResetEventSlim();
        var started = 0;
        var logger = new ListLogger<NightscoutConnectorBackgroundService>
        {
            Written = message =>
            {
                if (message.StartsWith("Started real-time listener", StringComparison.Ordinal)
                    && Interlocked.Increment(ref started) == 2)
                    retryMayReturn.Wait(Eventually.DefaultPatience);
            },
        };
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            var first = OnlyClient(sut, logger);
            clock.Advance(RealtimeReconnectBackoff.StableConnection);
            site.Restart();
            // Off this thread: a retry can run on the thread that moves the clock, and this one is held.
            var held = Task.Run(() => PassQuickRetryAsync(logger, clock, attempt: 0));
            var second = await ConnectedAgainAsync(sut, tenantId, first, logger);

            clock.Advance(RealtimeReconnectBackoff.StableConnection);
            site.Restart();
            await QuickRetryScheduledAsync(logger, attempt: 0, occurrence: 2);
            // The second retry comes while the first still holds the tenant's connect, and waits for it.
            clock.Advance(RealtimeReconnectBackoff.QuickRetryWait(0, jitter: 1));
            retryMayReturn.Set();

            await ConnectedAgainAsync(sut, tenantId, second, logger);
            await held.WaitAsync(Eventually.DefaultPatience);
        }
        finally
        {
            retryMayReturn.Set();
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A site on a WebSocket that drops it, as when it restarts, is connected again by the service now
    /// that the library does not reconnect by itself.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_WebSocketThatLastedIsDropped_ConnectsAgainOnAWebSocket()
    {
        var tenantId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant");
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
            var lost = OnlyClient(sut, logger);
            lost.Options.Transport.Should().Be(TransportProtocol.WebSocket);
            clock.Advance(RealtimeReconnectBackoff.StableConnection);

            site.Restart();
            await PassQuickRetryAsync(logger, clock, attempt: 0);
            var client = await ConnectedAgainAsync(sut, tenantId, lost, logger);

            client.Options.Transport.Should().Be(TransportProtocol.WebSocket);
            site.WebSocketRequests.Should().Be(2);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A site that closes the WebSocket, as a proxy does when it reloads, ends the connection the
    /// library would otherwise report as still open, so the service connects again.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_WebSocketTheSiteClosed_ConnectsAgainOnAWebSocket()
    {
        var tenantId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenantId, "test-tenant");
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
            var lost = OnlyClient(sut, logger);
            lost.Options.Transport.Should().Be(TransportProtocol.WebSocket);
            clock.Advance(RealtimeReconnectBackoff.StableConnection);

            await site.CloseWebSocketsAsync();
            await PassQuickRetryAsync(logger, clock, attempt: 0);
            var client = await ConnectedAgainAsync(sut, tenantId, lost, logger);

            client.Options.Transport.Should().Be(TransportProtocol.WebSocket);
            lost.Connected.Should().BeFalse();
            site.WebSocketRequests.Should().Be(2);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A parking or maintenance page put in front of the site answers each poll 200 with HTML at once.
    /// The listener must give the session up rather than poll the page as fast as it answers.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteAnswersPollsWithAPage_StopsPollingIt()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            var client = OnlyClient(sut, logger);
            client.Connected.Should().BeTrue();

            var before = site.Requests.Count;
            site.ServeAPage();
            await Task.Delay(TimeSpan.FromSeconds(2));
            var sent = site.Requests.Count - before;

            sent.Should().BeLessThanOrEqualTo(3, $"the site was sent {sent} requests in two seconds");
            client.Connected.Should().BeFalse();
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// Two passes that overlap connect a tenant once: the second leaves it to the first.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_PassesOverlap_ConnectsTheTenantOnce()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);
        site.HoldWebSockets();

        try
        {
            var first = InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
            await Eventually.UntilAsync("the WebSocket handshake to be held", () => site.WebSocketRequests > 0);

            await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
            first.IsCompleted.Should().BeFalse();

            site.ReleaseWebSockets();
            await first.WaitAsync(Eventually.DefaultPatience);

            site.WebSocketRequests.Should().Be(1);
            OnlyClient(sut, logger).Connected.Should().BeTrue();
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A site that refused the upgrade is not asked again on the next start: the connect goes straight
    /// to polling, so it neither dials a WebSocket nor waits for the connect cap to pass.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_UpgradeFailedBefore_ConnectsOnPollingWithoutAnUpgrade()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            await InvokeStopRealtimeListenersAsync(sut);
            var upgradeAttempts = site.WebSocketRequests;

            await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

            site.WebSocketRequests.Should().Be(upgradeAttempts);
            var client = OnlyClient(sut, logger);
            client.Connected.Should().BeTrue();
            client.Options.Transport.Should().Be(TransportProtocol.Polling);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// What failed was the upgrade at one address. A tenant whose realtime address changes, by its
    /// <c>RealtimeUrl</c> or its <c>Url</c>, may now sit behind a proxy that passes it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartRealtimeListenersAsync_AddressChangedSinceTheUpgradeFailed_TriesTheUpgradeAgain(
        bool throughRealtimeUrl)
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var url = app.Urls.Single();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = url };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            await InvokeStopRealtimeListenersAsync(sut);
            var upgradeAttempts = site.WebSocketRequests;

            if (throughRealtimeUrl)
                config.RealtimeUrl = $"{url}/proxied";
            else
                config.Url = $"{url}/proxied";

            await StartAfterTheUpgradeIsRefusedAsync(sut, site, upgradeAttempts);

            site.WebSocketRequests.Should().BeGreaterThan(upgradeAttempts);
            OnlyClient(sut, logger).Connected.Should().BeTrue();
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A proxy that is fixed has to be found without a restart of the service, so the upgrade is tried
    /// again once the retry period has passed.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_UpgradeFailedLongAgo_TriesTheUpgradeAgain()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite(refuseWebSockets: true);
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewRefusedUpgradeService(db, config, clock, logger);

        try
        {
            await StartAfterTheUpgradeIsRefusedAsync(sut, site);
            await InvokeStopRealtimeListenersAsync(sut);
            var upgradeAttempts = site.WebSocketRequests;

            clock.Advance(NightscoutConnectorBackgroundService.UpgradeRetryPeriod);
            await StartAfterTheUpgradeIsRefusedAsync(sut, site, upgradeAttempts);

            site.WebSocketRequests.Should().BeGreaterThan(upgradeAttempts);
            OnlyClient(sut, logger).Connected.Should().BeTrue();
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// The listener dials the WebSocket transport itself, through the connector's realtime client,
    /// rather than upgrading from polling.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteAcceptingTheUpgrade_ListensOnAWebSocketThroughTheConnectorClient()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };

        var sent = new ConcurrentQueue<string>();
        var serviceProvider = BuildServiceProvider(db, config, sent);
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewService(serviceProvider, logger, new FakeTimeProvider());

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        try
        {
            var client = OnlyClient(sut, logger);
            client.Connected.Should().BeTrue();
            client.Options.Transport.Should().Be(TransportProtocol.WebSocket);
            site.WebSocketRequests.Should().Be(1);
            site.WebSocketUserAgent.Should().StartWith("Nocturne");
            site.PollingUserAgent.Should().BeNull("the listener dials the WebSocket, not polling to upgrade from");
            AssertEachRequestWentThroughTheRealtimeClient(site, sent);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    [Theory]
    [InlineData("address")]
    [InlineData("real-time address")]
    [InlineData("secret")]
    [InlineData("access token")]
    public async Task StartRealtimeListenersAsync_SettingItConnectsWithChanged_ConnectsAgainWithTheNewOne(string change)
    {
        var newSite = new EngineIoSite();
        await using var newApp = await newSite.StartAsync();
        await using var listening = await ListeningAsync();
        var url = listening.Config.Url;

        switch (change)
        {
            case "address": listening.Config.Url = newApp.Urls.Single(); break;
            case "real-time address": listening.Config.RealtimeUrl = newApp.Urls.Single(); break;
            case "secret": listening.Config.ApiSecret = "another-secret-value"; break;
            default: listening.Config.Url = $"{url}/?token=reader-abc123"; break;
        }

        await listening.PassAsync();

        listening.First.Connected.Should().BeFalse();
        var current = listening.Current.Should().ContainSingle().Subject;
        current.Should().NotBeSameAs(listening.First);
        current.Connected.Should().BeTrue();
        newSite.WebSocketRequests.Should().Be(change.EndsWith("address", StringComparison.Ordinal) ? 1 : 0);
        listening.Site.Requests.Any(r => r.Contains("token=reader-abc123", StringComparison.Ordinal))
            .Should().Be(change == "access token");
        listening.Logger.Messages.Should().NotContain(m => m.Contains("lost its connection"));
    }

    [Theory]
    [InlineData("turned off")]
    [InlineData("no address")]
    [InlineData("unreadable address")]
    public async Task StartRealtimeListenersAsync_SettingsNoLongerWantAListener_StopsIt(string change)
    {
        await using var listening = await ListeningAsync();

        switch (change)
        {
            case "turned off": listening.Config.Enabled = false; break;
            case "no address": listening.Config.Url = ""; break;
            default: listening.Config.Url = "ftp://site.example"; break;
        }

        await listening.PassAsync();

        listening.First.Connected.Should().BeFalse();
        listening.Current.Should().BeEmpty();
        listening.Logger.Messages.Should().NotContain(m => m.Contains("lost its connection"));
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_AnotherSettingChanged_KeepsTheListener()
    {
        await using var listening = await ListeningAsync();

        listening.Config.SyncIntervalMinutes = 30;
        listening.Config.SyncBoluses = false;
        await listening.PassAsync();

        listening.Current.Should().ContainSingle().Which.Should().BeSameAs(listening.First);
        listening.First.Connected.Should().BeTrue();
        listening.Site.WebSocketRequests.Should().Be(1);
    }

    /// <summary>One tenant's site must not hold the pass that serves every tenant.</summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteThatNeverAnswersTheClose_DoesNotHoldThePass()
    {
        await using var listening = await ListeningAsync();
        listening.Site.IgnoresClose = true;

        listening.Config.Enabled = false;
        var pass = listening.PassAsync();
        await Eventually.UntilAsync(
            "the pass to give up on the close", () => pass.IsCompleted,
            eachStep: () => listening.Clock.Advance(listening.Service.ConnectTimeout));
        await pass;

        listening.Current.Should().BeEmpty();
        listening.First.Connected.Should().BeFalse();
    }

    /// <summary>
    /// Two sites do not answer the end of their connection. Both are told at once, and one limit on the clock ends
    /// both stops.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task StoppingListeners_SitesThatNeverAnswerTheClose_ShareOneLimit(bool atShutdown, bool onPolling)
    {
        await using var first = await ListeningAsync(onPolling);
        await using var second = await ListeningAsync(onPolling);
        first.Site.IgnoresClose = second.Site.IgnoresClose = true;
        // One service holds both, for tenants the active list does not hold, as those deactivated since they connected are.
        var clients = SocketClients(first.Service);
        clients.Clear();
        SocketClients(second.Service).Clear();
        clients[Guid.NewGuid()] = first.First;
        clients[Guid.NewGuid()] = second.First;
        first.Config.Enabled = false;
        bool IsLimit(TimerSpec timer) => timer.DueTime == first.Service.ConnectTimeout;
        var limitsBefore = first.Clock.Created(IsLimit);

        var stopping = atShutdown ? InvokeStopRealtimeListenersAsync(first.Service) : first.PassAsync();
        await first.Clock.WaitForCreatedAsync(limitsBefore + 2, IsLimit, "the service to limit both waits for the end");
        stopping.IsCompleted.Should().BeFalse();
        first.Clock.Advance(first.Service.ConnectTimeout);

        await stopping.WaitAsync(Eventually.DefaultPatience);
        clients.Should().BeEmpty();
        first.First.Connected.Should().BeFalse();
        second.First.Connected.Should().BeFalse();
    }

    /// <summary>A store that is down says nothing about the settings.</summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_StoreDownOnALaterPass_KeepsTheListener()
    {
        await using var listening = await ListeningAsync();

        listening.Loader.Failure = new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException());
        await listening.PassAsync();

        listening.Current.Should().ContainSingle().Which.Should().BeSameAs(listening.First);
        listening.First.Connected.Should().BeTrue();
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_TenantNoLongerActive_StopsTheListener()
    {
        await using var listening = await ListeningAsync();
        // Tracked for a tenant the active list does not hold, as one deactivated since it connected is.
        var clients = SocketClients(listening.Service);
        clients.TryRemove(clients.Keys.Single(), out _);
        clients[Guid.NewGuid()] = listening.First;

        await listening.PassAsync();

        listening.First.Connected.Should().BeFalse();
        listening.Current.Should().ContainSingle().Which.Should().NotBeSameAs(listening.First);
    }

    /// <summary>
    /// Over polling the listener posts the namespace connect and the <c>authorize</c> message, through
    /// the connector client, which follows a redirect of a request with a body only within its origin
    /// (<see cref="Nocturne.Connectors.Core.Services.LinkLocalGuardHandler"/>). A site that answers a
    /// post with a redirect to another origin, here the same host on another port, gets no listener,
    /// and that origin receives nothing.
    /// </summary>
    [Theory]
    [InlineData(StatusCodes.Status307TemporaryRedirect)]
    [InlineData(StatusCodes.Status308PermanentRedirect)]
    public async Task StartRealtimeListenersAsync_SiteRedirectingAPostToAnotherOrigin_SendsNothingThere(int status)
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var elsewhere = new EngineIoSite();
        await using var other = await elsewhere.StartAsync();
        var redirected = 0;
        await using var site = await StartSiteRedirectingPostsAsync(
            status, other.Urls.Single(), () => Interlocked.Increment(ref redirected));
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = site.Urls.Single() };

        var clock = new FakeTimeProvider();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = NewService(serviceProvider, new ListLogger<NightscoutConnectorBackgroundService>(), clock);

        var start = InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        await Eventually.UntilAsync("the site to redirect a post", () => Volatile.Read(ref redirected) > 0);
        await Eventually.UntilAsync(
            "the listener to give up", () => start.IsCompleted, eachStep: () => clock.Advance(sut.ConnectTimeout));
        await start;

        elsewhere.Requests.Should().BeEmpty();
        SocketClients(sut).Should().BeEmpty();
    }

    /// <summary>
    /// Stock Nightscout answers a request over plain <c>http</c> with a redirect to the same address
    /// over <c>https</c>. A site configured with its <c>http</c> address still gets a listener: the
    /// connector client follows that redirect with the body of each polling post
    /// (<see cref="Nocturne.Connectors.Core.Services.LinkLocalGuardHandler"/>).
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SiteConfiguredOverHttpThatRedirectsToHttps_ListensOnPolling()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var overHttps = new EngineIoSite();
        await using var secure = await overHttps.StartAsync();
        var refusedUpgrades = 0;
        await using var plain = await StartSiteRedirectingToHttpsAsync(() => Interlocked.Increment(ref refusedUpgrades));
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = "http://localhost" };

        var clock = new FakeTimeProvider();
        var serviceProvider = BuildServiceProvider(
            db, config, network: () => new LocalhostRoutes(plain.Urls.Single(), secure.Urls.Single()));
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var sut = NewService(serviceProvider, logger, clock);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        Volatile.Read(ref refusedUpgrades).Should().Be(1);

        try
        {
            var client = OnlyClient(sut, logger);
            client.Connected.Should().BeTrue();
            client.Options.Transport.Should().Be(TransportProtocol.Polling);
            overHttps.Requests.Should().Contain(line => line.StartsWith("POST /socket.io/"));
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// The listener sends only through a connector client
    /// (<see cref="ConnectorClientHandler.Guarded"/>). With none registered under the realtime
    /// client's name, it sends neither a polling request nor a WebSocket handshake, and the tenant
    /// is polled.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_RealtimeClientNotRegistered_SendsNothingAndReliesOnPolling()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        var config = new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single() };

        var sent = new ConcurrentQueue<string>();
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, config, sent, connectorClient: false);
        var sut = NewService(serviceProvider, logger, new FakeTimeProvider());

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect Socket.IO")
            && e.Message.Contains("will rely on polling")
            && e.Exception is InvalidOperationException
            && e.Exception.Message.Contains(NightscoutConnectorInstaller.RealtimeHttpClientName));
        logger.Entries.Should().NotContain(e => e.Message.Contains("WebSocket upgrade failed"));
        site.Requests.Should().BeEmpty();
        sent.Should().BeEmpty();
        SocketClients(sut).Should().BeEmpty();
    }

    /// <summary>
    /// A client dials a WebSocket, or polling where its WebSocket failed. Neither sends through a
    /// client that is not a connector client.
    /// </summary>
    [Theory]
    [InlineData(TransportProtocol.WebSocket)]
    [InlineData(TransportProtocol.Polling)]
    public async Task NewClient_RealtimeClientNotRegistered_ConnectsOnNoTransport(TransportProtocol transport)
    {
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        var sent = new ConcurrentQueue<string>();
        using var http = BuildHttpClients(sent, connectorClient: false);
        using var client = NightscoutConnectorBackgroundService.NewClient(
            NightscoutAddress.Resolve(app.Urls.Single()),
            http.GetRequiredService<IHttpClientFactory>(),
            http.GetRequiredService<IHttpMessageHandlerFactory>(),
            transport);
        using var deadline = new CancellationTokenSource(Eventually.DefaultPatience);

        var connect = () => client.ConnectAsync(deadline.Token);

        await connect.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{NightscoutConnectorInstaller.RealtimeHttpClientName}*");
        site.Requests.Should().BeEmpty();
        sent.Should().BeEmpty();
    }

    /// <summary>
    /// A reconnect opens a new WebSocket, so each connect reads the handler it is to send through,
    /// and sends no handshake through one that is not a connector client's.
    /// </summary>
    [Fact]
    public async Task ConnectorClientWebSocket_ClientNotRegistered_SendsNoHandshake()
    {
        var site = new EngineIoSite();
        await using var app = await site.StartAsync();
        var sent = new ConcurrentQueue<string>();
        using var http = BuildHttpClients(sent, connectorClient: false);
        using var request = new HttpRequestMessage();
        using var socket = new ConnectorClientWebSocket(
            http.GetRequiredService<IHttpMessageHandlerFactory>(),
            NightscoutConnectorInstaller.RealtimeHttpClientName,
            request.Headers);
        var address = new UriBuilder(app.Urls.Single())
        {
            Scheme = "ws",
            Path = "/socket.io/",
            Query = "EIO=4&transport=websocket",
        }.Uri;

        var connect = () => socket.ConnectAsync(address, CancellationToken.None);

        await connect.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{NightscoutConnectorInstaller.RealtimeHttpClientName}*");
        site.Requests.Should().BeEmpty();
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectorClientWebSocket_SiteSendsACloseFrame_FailsTheReceive()
    {
        await using var peer = await StartWebSocketPeerAsync(socket =>
            socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "Going Away", CancellationToken.None));
        using var connected = await ConnectedSocketAsync(peer);

        var receive = () => connected.Socket.ReceiveAsync(new byte[16], CancellationToken.None);

        (await receive.Should().ThrowAsync<WebSocketException>().WaitAsync(Eventually.DefaultPatience))
            .Which.Message.Should().Contain(nameof(WebSocketCloseStatus.EndpointUnavailable));
    }

    [Fact]
    public async Task ConnectorClientWebSocket_AMessageLongerThanTheLimit_FailsTheReceive_AndShorterOnesDoNot()
    {
        await using var peer = await StartWebSocketPeerAsync(async socket =>
        {
            foreach (var length in new[] { 100, 100, 101 })
                await socket.SendAsync(new byte[length], WebSocketMessageType.Binary, true, CancellationToken.None);
            await Task.Delay(Timeout.Infinite);
        });
        using var connected = await ConnectedSocketAsync(peer, maxMessageBytes: 100);
        var received = new List<int>();

        var receive = async () =>
        {
            while (true)
                received.Add((await connected.Socket.ReceiveAsync(new byte[64], CancellationToken.None)).Count);
        };

        await receive.Should().ThrowAsync<WebSocketException>().WaitAsync(Eventually.DefaultPatience);
        received.Should().Equal(64, 36, 64, 36, 64);
    }

    [Fact]
    public async Task ConnectorClientWebSocket_PeerThatStopsAnsweringPings_FailsTheReceive()
    {
        await using var peer = await StartWebSocketPeerAsync(_ => Task.Delay(Timeout.Infinite));
        using var connected = await ConnectedSocketAsync(
            peer, new WebSocketKeepAlive(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(300)));

        var failure = await Record.ExceptionAsync(
            () => connected.Socket.ReceiveAsync(new byte[16], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));

        failure.Should().BeAssignableTo<Exception>().Which.Should().NotBeOfType<TimeoutException>();
        connected.Socket.State.Should().Be(WebSocketState.Aborted);
    }

    [Fact]
    public async Task ConnectorClientWebSocket_CloseThisSideSentAndTheSiteEchoed_IsReturnedNotThrown()
    {
        await using var peer = await StartWebSocketPeerAsync(async socket =>
        {
            var closing = await socket.ReceiveAsync(new byte[16], CancellationToken.None);
            await socket.CloseAsync(closing.CloseStatus!.Value, closing.CloseStatusDescription, CancellationToken.None);
        });
        using var connected = await ConnectedSocketAsync(peer);
        var receive = connected.Socket.ReceiveAsync(new byte[16], CancellationToken.None);

        await connected.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None)
            .WaitAsync(Eventually.DefaultPatience);

        (await receive.WaitAsync(Eventually.DefaultPatience)).MessageType.Should().Be(WebSocketMessageType.Close);
    }

    [Fact]
    public async Task ConnectorClientWebSocket_SiteEchoesOnlyAfterTheCloseWasSent_IsReturnedNotThrown()
    {
        var closeSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = await StartWebSocketPeerAsync(async socket =>
        {
            var closing = await socket.ReceiveAsync(new byte[16], CancellationToken.None);
            await closeSent.Task;
            await socket.CloseAsync(closing.CloseStatus!.Value, closing.CloseStatusDescription, CancellationToken.None);
        });
        using var connected = await ConnectedSocketAsync(peer);
        var receive = connected.Socket.ReceiveAsync(new byte[16], CancellationToken.None);

        var close = connected.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        await Eventually.UntilAsync(
            "the close frame to be sent", () => connected.Socket.State == WebSocketState.CloseSent);
        closeSent.SetResult();

        (await receive.WaitAsync(Eventually.DefaultPatience)).MessageType.Should().Be(WebSocketMessageType.Close);
        await close.WaitAsync(Eventually.DefaultPatience);
    }

    [Fact]
    public async Task ConnectorClientWebSocket_SiteClosesBeforeOurCloseFrameIsWritten_IsReturnedNotThrown()
    {
        var siteMayClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var peer = await StartWebSocketPeerAsync(async socket =>
        {
            await siteMayClose.Task;
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            var buffer = new byte[16];
            while ((await socket.ReceiveAsync(buffer, CancellationToken.None)).MessageType != WebSocketMessageType.Close)
            {
            }
        });
        var closeFrame = new CloseFrameHold();
        using var connected = await ConnectedSocketAsync(peer, handler: closeFrame);
        var receive = connected.Socket.ReceiveAsync(new byte[16], CancellationToken.None);

        var close = connected.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        await closeFrame.Held.WaitAsync(Eventually.DefaultPatience);
        siteMayClose.SetResult();

        (await receive.WaitAsync(Eventually.DefaultPatience)).MessageType.Should().Be(WebSocketMessageType.Close);
        connected.Socket.State.Should().Be(WebSocketState.CloseReceived);
        closeFrame.Release();
        await close.WaitAsync(Eventually.DefaultPatience);
    }

    [Fact]
    public void ConnectorClientWebSocket_WithNoKeepAliveGiven_PingsWellWithinASupervisionPass()
    {
        using var http = BuildHttpClients();
        using var request = new HttpRequestMessage();
        using var socket = new ConnectorClientWebSocket(
            http.GetRequiredService<IHttpMessageHandlerFactory>(),
            NightscoutConnectorInstaller.RealtimeHttpClientName,
            request.Headers);

        socket.KeepAlive.Should().Be(ConnectorClientWebSocket.DefaultKeepAlive);
        socket.KeepAlive.Interval.Should().BePositive();
        socket.KeepAlive.Timeout.Should().BePositive();
        (socket.KeepAlive.Interval + socket.KeepAlive.Timeout).Should().BeLessThan(ConnectorRealtimeSupervisor.SupervisionInterval);
    }

    [Fact]
    public void ConnectorClientWebSocket_WithAKeepAliveGiven_UsesIt()
    {
        using var http = BuildHttpClients();
        using var request = new HttpRequestMessage();
        var keepAlive = new WebSocketKeepAlive(TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(3));
        using var socket = new ConnectorClientWebSocket(
            http.GetRequiredService<IHttpMessageHandlerFactory>(),
            NightscoutConnectorInstaller.RealtimeHttpClientName,
            request.Headers,
            keepAlive);

        socket.KeepAlive.Should().Be(keepAlive);
    }

    [Fact]
    public void AuthorizeMessage_WithNoSecretOrToken_SendsNeither()
    {
        var message = NightscoutConnectorBackgroundService.AuthorizeMessage("", null);

        message.Should().NotContainKey("secret", "a hash of an empty secret is a wrong secret");
        message.Should().NotContainKey("token");
        message.Should().Contain("client", "web");
    }

    [Fact]
    public void AuthorizeMessage_WithASecretAndAToken_SendsTheSecretsHashAndTheToken()
    {
        var message = NightscoutConnectorBackgroundService.AuthorizeMessage("secret", "reader-abc123");

        message.Should().Contain("secret", NightscoutConnectorService.ApiSecretHeaderValue("secret")!);
        message.Should().Contain("token", "reader-abc123");
    }

    [Fact]
    public void NewClient_ForASiteUnderASubPath_DialsTheOriginWithTheSitesSocketPath()
    {
        using var http = BuildHttpClients();
        using var client = NightscoutConnectorBackgroundService.NewClient(
            NightscoutAddress.Resolve("https://nscout.example.com/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI/?token=reader-abc123"),
            http.GetRequiredService<IHttpClientFactory>(),
            http.GetRequiredService<IHttpMessageHandlerFactory>());

        Assert.NotNull(client.Options.Path);
        client.Options.Path.TrimEnd('/').Should().Be("/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI/socket.io");
        client.Options.Query!["token"].Should().Be("reader-abc123");
    }

    #region Helpers

    /// <summary>
    /// Reaches the private per-tenant Socket.IO client dictionary.
    /// </summary>
    private static ConcurrentDictionary<Guid, SocketIO> SocketClients(NightscoutConnectorBackgroundService sut)
        => (ConcurrentDictionary<Guid, SocketIO>)typeof(NightscoutConnectorBackgroundService)
            .GetField("_socketClients", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(sut)!;

    /// <summary>The one listener <paramref name="service"/> has. A failure names what the service logged, such as why a connect failed.</summary>
    private static SocketIO OnlyClient(NightscoutConnectorBackgroundService service, ListLogger logger) =>
        SocketClients(service).Values.Should()
            .ContainSingle("the service logged: {0}", string.Join(" | ", logger.Described)).Subject;

    /// <summary>
    /// A service whose one tenant has a connected listener, and the settings its next pass reads.
    /// </summary>
    private static async Task<Listening> ListeningAsync(bool onPolling = false)
    {
        var site = new EngineIoSite(refuseWebSockets: onPolling);
        var app = await site.StartAsync();
        var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var loader = new ChangingConfigLoader(
            new NightscoutConnectorConfiguration { Enabled = true, Url = app.Urls.Single(), ApiSecret = "a-secret-value" });
        var logger = new ListLogger<NightscoutConnectorBackgroundService>();
        var clock = new TimerObservingClock();
        var service = NewService(BuildServiceProvider(db, loader: loader), logger, clock);
        await InvokeStartRealtimeListenersAsync(service, CancellationToken.None);
        return new Listening(db, site, app, service, loader, logger, clock, OnlyClient(service, logger));
    }

    private sealed record Listening(
        SqliteTestDatabase Db,
        EngineIoSite Site,
        WebApplication App,
        NightscoutConnectorBackgroundService Service,
        ChangingConfigLoader Loader,
        ListLogger Logger,
        TimerObservingClock Clock,
        SocketIO First) : IAsyncDisposable
    {
        public NightscoutConnectorConfiguration Config => Loader.Config;

        public ICollection<SocketIO> Current => SocketClients(Service).Values;

        public Task PassAsync() => InvokeStartRealtimeListenersAsync(Service, CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await InvokeStopRealtimeListenersAsync(Service);
            await App.DisposeAsync();
            Db.Dispose();
        }
    }

    private sealed class ChangingConfigLoader(NightscoutConnectorConfiguration config)
        : IConnectorConfigurationLoader<NightscoutConnectorConfiguration>
    {
        public NightscoutConnectorConfiguration Config => config;

        public Exception? Failure { get; set; }

        public Task<NightscoutConnectorConfiguration> LoadForTenantAsync(CancellationToken ct) =>
            Failure is null ? Task.FromResult(config) : Task.FromException<NightscoutConnectorConfiguration>(Failure);
    }

    /// <summary>A WebSocket endpoint that runs <paramref name="serve"/> on each socket it accepts, and reads nothing.</summary>
    private static async Task<WebApplication> StartWebSocketPeerAsync(Func<WebSocket, Task> serve)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var peer = builder.Build();
        peer.UseWebSockets();
        peer.Run(async context => await serve(await context.WebSockets.AcceptWebSocketAsync()));
        await peer.StartAsync();
        return peer;
    }

    private static async Task<ConnectedSocket> ConnectedSocketAsync(
        WebApplication peer, WebSocketKeepAlive? keepAlive = null, DelegatingHandler? handler = null,
        long maxMessageBytes = HttpClientExtensions.DefaultMaxResponseBytes)
    {
        var http = BuildHttpClients(handler: handler);
        var request = new HttpRequestMessage();
        var socket = new ConnectorClientWebSocket(
            http.GetRequiredService<IHttpMessageHandlerFactory>(),
            NightscoutConnectorInstaller.RealtimeHttpClientName,
            request.Headers,
            keepAlive,
            maxMessageBytes);
        var connected = new ConnectedSocket(socket, http, request);
        await socket.ConnectAsync(new UriBuilder(peer.Urls.Single()) { Scheme = "ws" }.Uri, CancellationToken.None)
            .WaitAsync(Eventually.DefaultPatience);
        return connected;
    }

    private sealed record ConnectedSocket(
        ConnectorClientWebSocket Socket, ServiceProvider Http, HttpRequestMessage Request) : IDisposable
    {
        public void Dispose()
        {
            Socket.Dispose();
            Request.Dispose();
            Http.Dispose();
        }
    }

    private static NightscoutConnectorBackgroundService NewRefusedUpgradeService(
        SqliteTestDatabase db,
        NightscoutConnectorConfiguration config,
        FakeTimeProvider clock,
        ListLogger<NightscoutConnectorBackgroundService>? logger = null)
    {
        return NewService(
            BuildServiceProvider(db, config), logger ?? new ListLogger<NightscoutConnectorBackgroundService>(), clock);
    }

    /// <summary>
    /// Waits until the listener has scheduled quick retry <paramref name="attempt"/> (from 0) for the
    /// <paramref name="occurrence"/>th time, which it logs once the wait is on the clock, then moves the
    /// clock past that wait's longest. The clock moves only once the wait is set, so no connect is
    /// timed against a clock that runs on its own.
    /// </summary>
    private static async Task PassQuickRetryAsync(
        ListLogger logger, FakeTimeProvider clock, int attempt, int occurrence = 1)
    {
        await QuickRetryScheduledAsync(logger, attempt, occurrence);
        clock.Advance(RealtimeReconnectBackoff.QuickRetryWait(attempt, jitter: 1));
    }

    /// <summary>
    /// Waits until the listener has scheduled quick retry <paramref name="attempt"/> (from 0) for the
    /// <paramref name="occurrence"/>th time.
    /// </summary>
    private static Task QuickRetryScheduledAsync(ListLogger logger, int attempt, int occurrence = 1) =>
        Eventually.UntilAsync(
            $"retry {attempt + 1} to be scheduled",
            () => logger.Messages.Count(m => m.Contains("again in") && m.Contains($"(attempt {attempt + 1})")) >= occurrence,
            lastSeen: () => string.Join(" | ", logger.Described));

    /// <summary>
    /// The tenant's listener once a client other than <paramref name="lost"/> is connected. A timeout
    /// names everything the service logged, exceptions included.
    /// </summary>
    private static async Task<SocketIO> ConnectedAgainAsync(
        NightscoutConnectorBackgroundService sut, Guid tenantId, SocketIO lost, ListLogger logger)
    {
        SocketIO? connected = null;
        await Eventually.UntilAsync(
            "the listener to connect again",
            () => SocketClients(sut).TryGetValue(tenantId, out connected) && connected != lost && connected.Connected,
            lastSeen: () => string.Join(" | ", logger.Described));
        return connected!;
    }

    /// <summary>
    /// Starts the listeners against a site that refuses the WebSocket handshake, which fails at once,
    /// and checks that the start dialled a WebSocket past <paramref name="upgradeAttempts"/> before it
    /// settled on polling.
    /// </summary>
    private static async Task StartAfterTheUpgradeIsRefusedAsync(
        NightscoutConnectorBackgroundService sut,
        EngineIoSite site,
        int upgradeAttempts = 0)
    {
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        site.WebSocketRequests.Should().BeGreaterThan(upgradeAttempts);
    }

    /// <summary>
    /// Moves the clock past the connect cap until <paramref name="start"/> has given up on a site that
    /// never answers: once for the WebSocket, and again for polling.
    /// </summary>
    private static async Task GiveUpAsync(Task start, FakeTimeProvider clock)
    {
        await Eventually.UntilAsync(
            "the listener to give up", () => start.IsCompleted, eachStep: () => clock.Advance(TimeSpan.FromHours(1)));
        await start;
    }

    /// <summary>The first request <paramref name="site"/> gets, on a connection held open until disposed.</summary>
    private static async Task<AcceptedRequest> FirstRequestAsync(System.Net.Sockets.TcpListener site)
    {
        using var patience = new CancellationTokenSource(Eventually.DefaultPatience);
        var connection = await site.AcceptTcpClientAsync(patience.Token);
        var line = await new StreamReader(connection.GetStream()).ReadLineAsync(patience.Token);
        return new AcceptedRequest(connection, line.Should().NotBeNull("the listener sends a request").And.Subject);
    }

    private sealed record AcceptedRequest(System.Net.Sockets.TcpClient Connection, string Line) : IDisposable
    {
        public void Dispose() => Connection.Dispose();
    }

    /// <summary>
    /// Each request the site received is one the realtime client sent, counted line by line: a
    /// request sent a second time outside the client reads the same as the one recorded.
    /// </summary>
    private static void AssertEachRequestWentThroughTheRealtimeClient(EngineIoSite site, ConcurrentQueue<string> sent)
    {
        var received = site.Requests.ToList();
        var sentCounts = sent.GroupBy(line => line).ToDictionary(lines => lines.Key, lines => lines.Count());

        received.Should().NotBeEmpty();
        received.GroupBy(line => line)
            .Where(lines => lines.Count() > sentCounts.GetValueOrDefault(lines.Key))
            .Select(lines => $"{lines.Key} (received {lines.Count()}, sent {sentCounts.GetValueOrDefault(lines.Key)})")
            .Should().BeEmpty("the site receives only what the realtime client sent, as many times as it sent it");
    }

    /// <summary>
    /// A site that opens an Engine.IO polling session, holds each poll, and answers each post with
    /// <paramref name="status"/> and the same path and query on <paramref name="origin"/>.
    /// </summary>
    private static async Task<WebApplication> StartSiteRedirectingPostsAsync(int status, string origin, Action redirected)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var site = builder.Build();
        site.Run(async context =>
        {
            if (HttpMethods.IsPost(context.Request.Method))
            {
                redirected();
                context.Response.StatusCode = status;
                context.Response.Headers.Location = $"{origin}{context.Request.Path}{context.Request.QueryString}";
                return;
            }

            context.Response.ContentType = "text/plain; charset=UTF-8";
            if (!context.Request.Query.ContainsKey("sid"))
            {
                await context.Response.WriteAsync(
                    "0{\"sid\":\"session\",\"upgrades\":[],\"pingInterval\":25000,\"pingTimeout\":20000,\"maxPayload\":1000000}");
                return;
            }

            try
            {
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
            }
        });
        await site.StartAsync();
        return site;
    }

    /// <summary>
    /// A site that answers as stock Nightscout does over plain <c>http</c>: each request is redirected
    /// to the same path and query on <c>https://localhost</c>. A WebSocket handshake is refused, as by
    /// a proxy that does not pass <c>Upgrade</c> on.
    /// </summary>
    private static async Task<WebApplication> StartSiteRedirectingToHttpsAsync(Action upgradeRefused)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var site = builder.Build();
        site.Run(context =>
        {
            if (context.Request.Headers.Upgrade.Count > 0)
            {
                upgradeRefused();
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return Task.CompletedTask;
            }

            context.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
            context.Response.Headers.Location = $"https://localhost{context.Request.Path}{context.Request.QueryString}";
            return Task.CompletedTask;
        });
        await site.StartAsync();
        return site;
    }

    /// <summary>
    /// Stands in for the network beneath the realtime client's handlers: what is addressed to
    /// <c>localhost</c> over <c>http</c> goes to <paramref name="plain"/> and over <c>https</c> to
    /// <paramref name="secure"/>, two sites on loopback ports. The request keeps the address it was
    /// given.
    /// </summary>
    private sealed class LocalhostRoutes(string plain, string secure) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var addressed = request.RequestUri!;
            var site = new Uri(addressed.Scheme is "https" or "wss" ? secure : plain);
            request.RequestUri = new UriBuilder(addressed)
            {
                Scheme = addressed.Scheme is "ws" or "wss" ? Uri.UriSchemeWs : Uri.UriSchemeHttp,
                Host = site.Host,
                Port = site.Port,
            }.Uri;

            try
            {
                return await base.SendAsync(request, cancellationToken);
            }
            finally
            {
                request.RequestUri = addressed;
            }
        }
    }

    private static Task InvokeStartRealtimeListenersAsync(
        NightscoutConnectorBackgroundService sut,
        CancellationToken cancellationToken) =>
        sut.StartRealtimeListenersAsync(cancellationToken).WaitAsync(Eventually.DefaultPatience);

    private static Task InvokeStopRealtimeListenersAsync(NightscoutConnectorBackgroundService sut) =>
        sut.StopRealtimeListenersAsync().WaitAsync(Eventually.DefaultPatience);

    /// <summary>
    /// Builds a service provider wired up for the NightscoutConnectorBackgroundService, with the
    /// HTTP clients of <see cref="AddHttpClients"/>. When <paramref name="config"/> is null, no
    /// config loader is registered (used for the "no tenants" scenario where it's never resolved).
    /// </summary>
    /// <param name="network">A handler beneath the realtime client's own, in place of the network.</param>
    /// <param name="stored">
    /// The configuration service the installer's own loader reads, through the view a connector holds,
    /// in place of a loader serving <paramref name="config"/>.
    /// </param>
    private static IServiceProvider BuildServiceProvider(
        SqliteTestDatabase db,
        NightscoutConnectorConfiguration? config = null,
        ConcurrentQueue<string>? sent = null,
        bool connectorClient = true,
        Func<DelegatingHandler>? network = null,
        IConnectorConfigurationService? stored = null,
        Func<Exception>? loadFailure = null,
        StoredSignInHolds? holds = null,
        IConnectorConfigurationLoader<NightscoutConnectorConfiguration>? loader = null)
    {
        var services = new ServiceCollection();

        db.AddToServices(services);
        services.AddActiveTenantSnapshot();
        AddHttpClients(services, sent, connectorClient);
        if (network != null)
        {
            services.AddHttpClient(NightscoutConnectorInstaller.RealtimeHttpClientName)
                .AddHttpMessageHandler(network);
        }

        services.AddScoped<ITenantAccessor, Nocturne.API.Multitenancy.HttpContextTenantAccessor>();
        services.AddScoped(_ => (holds ?? new StoredSignInHolds()).Open());
        services.AddSingleton<IConnectorSignInNotices>(new RecordingSignInNotices());

        // After the installer, whose own loader reads the tenant's stored configuration.
        if (stored != null)
        {
            services.AddKeyedSingleton(
                ConnectorServiceKeys.Configuration, ConnectorStoreFailures<IConnectorConfigurationService>.Over(stored));
            services.TryAddSingleton(TimeProvider.System);
        }
        else if (loader != null)
        {
            services.AddScoped(_ => loader);
        }
        else if (loadFailure != null)
        {
            services.AddScoped<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>(
                _ => new FailingConfigLoader(loadFailure));
        }
        else if (config != null)
        {
            services.AddScoped<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>(
                _ => new StaticConfigLoader(config));
        }
        else
        {
            // Register a loader that throws — it should never be called for empty tenant lists
            services.AddScoped<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>(
                _ => throw new InvalidOperationException("Config loader should not be called when there are no tenants"));
        }

        return services.BuildServiceProvider();
    }

    /// <summary>A provider of the HTTP clients of <see cref="AddHttpClients"/> alone.</summary>
    private static ServiceProvider BuildHttpClients(
        ConcurrentQueue<string>? sent = null, bool connectorClient = true, DelegatingHandler? handler = null)
    {
        var services = new ServiceCollection();
        AddHttpClients(services, sent, connectorClient, handler);
        return services.BuildServiceProvider();
    }

    /// <summary>Registers the HTTP clients the connector's installer registers.</summary>
    /// <param name="sent">
    /// Takes the method and path of each request the realtime client sends, a WebSocket handshake
    /// included.
    /// </param>
    /// <param name="connectorClient">
    /// False leaves the installer out, so no client is registered under the realtime client's name,
    /// and records to <paramref name="sent"/> from a default every client name gets.
    /// </param>
    private static void AddHttpClients(
        IServiceCollection services,
        ConcurrentQueue<string>? sent,
        bool connectorClient,
        DelegatingHandler? handler = null)
    {
        services.AddLogging();

        if (!connectorClient)
        {
            services.ConfigureHttpClientDefaults(http =>
                http.AddHttpMessageHandler(() => new RecordingHandler(sent!)));
            return;
        }

        new NightscoutConnectorInstaller().Install(
            services,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Connectors:Nightscout:Enabled"] = "true",
                })
                .Build());

        // Its connect limit runs on the system clock, whatever clock the service has.
        services.AddHttpClient(NightscoutConnectorInstaller.RealtimeHttpClientName)
            .ConfigurePrimaryHttpMessageHandler((primary, _) =>
                ((SocketsHttpHandler)primary).ConnectTimeout = Timeout.InfiniteTimeSpan);

        if (sent != null)
        {
            services.AddHttpClient(NightscoutConnectorInstaller.RealtimeHttpClientName)
                .AddHttpMessageHandler(() => new RecordingHandler(sent));
        }

        if (handler != null)
        {
            services.AddHttpClient(NightscoutConnectorInstaller.RealtimeHttpClientName)
                .AddHttpMessageHandler(() => handler);
        }
    }

    /// <summary>
    /// Holds the Close frame the client writes on an upgraded connection until <see cref="Release"/>, so the
    /// site can close first while the client's own close is still waiting to be sent.
    /// </summary>
    private sealed class CloseFrameHold : DelegatingHandler
    {
        private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Held => _held.Task;

        public void Release() => _release.SetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.SwitchingProtocols)
            {
                var upgraded = await response.Content.ReadAsStreamAsync(cancellationToken);
                response.Content = new UpgradedContent(new CloseHoldingStream(upgraded, _held, _release.Task));
            }

            return response;
        }

        private sealed class UpgradedContent(Stream stream) : HttpContent
        {
            protected override Stream CreateContentReadStream(CancellationToken cancellationToken) => stream;

            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(stream);

            protected override Task SerializeToStreamAsync(Stream target, System.Net.TransportContext? context) =>
                throw new NotSupportedException();

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }

        private sealed class CloseHoldingStream(Stream inner, TaskCompletionSource held, Task release) : Stream
        {
            public override bool CanRead => true;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (!buffer.IsEmpty && (buffer.Span[0] & 0x0F) == 0x8)
                {
                    held.TrySetResult();
                    await release.WaitAsync(cancellationToken);
                }

                await inner.WriteAsync(buffer, cancellationToken);
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                inner.ReadAsync(buffer, cancellationToken);

            public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

            public override void Flush() => inner.Flush();

            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

            public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    /// <summary>Records the origins the permit of each request is for, and sends none.</summary>
    private sealed class PermitRecorder(ConcurrentQueue<IReadOnlyCollection<string>> held) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            held.Enqueue(PrivateAddressPermit.Origins);
            throw new HttpRequestException("Nothing is sent.");
        }
    }

    /// <summary>
    /// Records a method in upper case, as the transport sends it: SocketIOClient names one as its
    /// own enum does (<c>Get</c>).
    /// </summary>
    private sealed class RecordingHandler(ConcurrentQueue<string> sent) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Enqueue($"{request.Method.Method.ToUpperInvariant()} {request.RequestUri!.PathAndQuery}");
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class FailingConfigLoader(Func<Exception> failure)
        : IConnectorConfigurationLoader<NightscoutConnectorConfiguration>
    {
        public Task<NightscoutConnectorConfiguration> LoadForTenantAsync(CancellationToken ct)
            => Task.FromException<NightscoutConnectorConfiguration>(failure());
    }

    private sealed class StaticConfigLoader(NightscoutConnectorConfiguration config)
        : IConnectorConfigurationLoader<NightscoutConnectorConfiguration>
    {
        public Task<NightscoutConnectorConfiguration> LoadForTenantAsync(CancellationToken ct)
            => Task.FromResult(config);
    }

    #endregion
}
