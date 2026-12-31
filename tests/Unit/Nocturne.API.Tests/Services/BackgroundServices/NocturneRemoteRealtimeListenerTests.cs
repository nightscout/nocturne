using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.Services.Connectors;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.NocturneRemote;
using Nocturne.Connectors.NocturneRemote.Configurations;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

public class NocturneRemoteRealtimeListenerTests
{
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
        var sut = new NocturneRemoteConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NocturneRemoteConnectorBackgroundService>.Instance, TimeProvider.System);

        // Act & Assert — should not throw
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
    }

    /// <summary>
    /// StopRealtimeListenersAsync should be safe to call even when no listeners
    /// have been started (i.e. the hub connection dictionary is empty).
    /// </summary>
    [Fact]
    public async Task StopRealtimeListenersAsync_NoListenersStarted_DoesNotThrow()
    {
        // Arrange
        using var db = TestDbContextFactory.CreateSqlite();

        var serviceProvider = BuildServiceProvider(db);
        var sut = new NocturneRemoteConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NocturneRemoteConnectorBackgroundService>.Instance, TimeProvider.System);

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
        var sut = new NocturneRemoteConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NocturneRemoteConnectorBackgroundService>.Instance, TimeProvider.System);

        // Act & Assert — should not throw on repeated calls
        await InvokeStopRealtimeListenersAsync(sut);
        await InvokeStopRealtimeListenersAsync(sut);
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_CredentialsTheSourceRefused_AreNotSent()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var sent = new ConcurrentQueue<string>();
        var config = new NocturneRemoteConnectorConfiguration { Enabled = true, Url = "http://127.0.0.1:1", AccessToken = "refused" };
        var holds = new StoredSignInHolds();
        var serviceProvider = BuildServiceProvider(db, config, sent, holds: holds);

        async Task PassAsync() => await InvokeStartRealtimeListenersAsync(
            new NocturneRemoteConnectorBackgroundService(
                serviceProvider,
                new ConnectorSyncBudget(),
                Mock.Of<IJobLedger>(),
                serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
                NullLogger<NocturneRemoteConnectorBackgroundService>.Instance, TimeProvider.System),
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

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = false,
            Url = "http://remote.example.com",
            AccessToken = "test-token",
        };

        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NocturneRemoteConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NocturneRemoteConnectorBackgroundService>.Instance, TimeProvider.System);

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
        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(
            db, loader: new FailingConfigLoader(() => new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException())));
        var sut = NewService(serviceProvider, logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e => e.Message.Contains("Failed to load NocturneRemote config"));
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_DefectLoadingTheConfiguration_IsNotLoggedAsAFailedLoad()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, loader: new FailingConfigLoader(() => new InvalidOperationException("a bug")));
        var sut = NewService(serviceProvider, logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().NotContain(e => e.Message.Contains("Failed to load NocturneRemote config"));
        logger.Entries.Should().Contain(e => e.Message.Contains("Unexpected error starting real-time listener"));
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_CancelledLoadingTheConfiguration_Propagates()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        using var cts = new CancellationTokenSource();
        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, loader: new FailingConfigLoader(() =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        }));
        var sut = NewService(serviceProvider, logger);

        var start = () => InvokeStartRealtimeListenersAsync(sut, cts.Token);

        await start.Should().ThrowAsync<OperationCanceledException>();
        logger.Entries.Should().NotContain(e => e.Message.Contains("Failed to load NocturneRemote config"));
        logger.Entries.Should().NotContain(e => e.Message.Contains("Unexpected error starting real-time listener"));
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

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = "",
            AccessToken = "test-token",
        };

        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NocturneRemoteConnectorBackgroundService(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            NullLogger<NocturneRemoteConnectorBackgroundService>.Instance, TimeProvider.System);

        // Act & Assert — should skip the tenant without throwing
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
    }

    /// <summary>
    /// Pins the listener's own call site: a tenant storing a bare host must reach the connect
    /// step against the resolved absolute hub URI, rather than being turned away by the
    /// absolute-URI guard in front of it.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_SchemelessUrl_ConnectsToResolvedHubUri()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = "127.0.0.1:9",
            AccessToken = "test-token",
        };

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NocturneRemoteConnectorBackgroundService(
            serviceProvider, new ConnectorSyncBudget(), Mock.Of<IJobLedger>(), serviceProvider.GetRequiredService<ActiveTenantSnapshot>(), logger, TimeProvider.System);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect SignalR")
            && e.Message.Contains("127.0.0.1:9/…"));
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_AFailedConnection_LogsOnlyTheHostOfTheAddress()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = "https://synthetic-user:synthetic-pass@127.0.0.1:9/synthetic-secret-path",
            AccessToken = "test-token",
        };

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = NewService(serviceProvider, logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        var failure = logger.Entries.Should().ContainSingle(e => e.Message.Contains("Failed to connect SignalR")).Subject;
        failure.Message.Should().Contain("at 127.0.0.1:9/…,");
        failure.Message.Should().NotContain("synthetic-user").And.NotContain("synthetic-pass").And.NotContain("synthetic-secret-path");
    }

    /// <summary>
    /// A cancellation the caller asked for while a connect is under way stops the start. It is not a
    /// failed connect to fall back from, nor an unexpected error to log.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_CallerCancelsDuringTheConnect_PropagatesAndLogsNothing()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        using var cts = new CancellationTokenSource();
        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = "127.0.0.1:9",
            AccessToken = "test-token",
        };

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(
            BuildServiceProvider(db, loader: new CancellingConfigLoader(config, cts)), logger);

        var act = () => InvokeStartRealtimeListenersAsync(sut, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        logger.Entries.Should().NotContain(e => e.Message.Contains("Failed to connect SignalR"));
        logger.Entries.Should().NotContain(e => e.Message.Contains("Unexpected error starting real-time listener"));
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// The next pass reads the stored settings, with no word from the save: any instance may have taken it.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_TokenChanged_ConnectsAgainWithTheNewOne()
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen);
        await using var listening = await ListeningAsync(remote.Urls.Single());

        listening.Config.AccessToken = "new-token";
        seen.Clear();
        await listening.PassAsync();

        listening.First.State.Should().Be(HubConnectionState.Disconnected);
        var current = listening.Current.Should().ContainSingle().Subject;
        current.Should().NotBeSameAs(listening.First);
        current.State.Should().Be(HubConnectionState.Connected);
        seen.Where(r => r.PathAndQuery.Contains("/negotiate", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Authorization.Should().Be("Bearer new-token");
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_AddressChanged_LeavesTheOldRemoteForTheNew()
    {
        var newSeen = new ConcurrentQueue<SeenRequest>();
        await using var oldRemote = await StartRemoteAsync(new ConcurrentQueue<SeenRequest>());
        await using var newRemote = await StartRemoteAsync(newSeen);
        await using var listening = await ListeningAsync(oldRemote.Urls.Single());

        listening.Config.Url = newRemote.Urls.Single();
        await listening.PassAsync();

        listening.First.State.Should().Be(HubConnectionState.Disconnected);
        listening.Current.Should().ContainSingle().Which.State.Should().Be(HubConnectionState.Connected);
        newSeen.Should().NotBeEmpty();
    }

    /// <summary>A lost connection retries for ever with the token it was made with, so a new token replaces it too.</summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_TokenChangedWhileTheConnectionIsRetried_ConnectsWithTheNewOne()
    {
        var oldRemote = await StartRemoteAsync(new ConcurrentQueue<SeenRequest>());
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var newRemote = await StartRemoteAsync(seen);
        await using var listening = await ListeningAsync(oldRemote.Urls.Single());

        await oldRemote.DisposeAsync();
        await Eventually.UntilAsync(
            "the connection to be retried", () => listening.First.State == HubConnectionState.Reconnecting);
        listening.Config.Url = newRemote.Urls.Single();
        listening.Config.AccessToken = "new-token";
        await listening.PassAsync();

        listening.First.State.Should().Be(HubConnectionState.Disconnected);
        listening.Current.Should().ContainSingle().Which.State.Should().Be(HubConnectionState.Connected);
        seen.Should().Contain(r => r.Authorization == "Bearer new-token");
    }

    [Theory]
    [InlineData("turned off")]
    [InlineData("no address")]
    [InlineData("unreadable address")]
    [InlineData("unusable token")]
    public async Task StartRealtimeListenersAsync_SettingsNoLongerWantAListener_StopsIt(string change)
    {
        await using var remote = await StartRemoteAsync(new ConcurrentQueue<SeenRequest>());
        await using var listening = await ListeningAsync(remote.Urls.Single());

        switch (change)
        {
            case "turned off": listening.Config.Enabled = false; break;
            case "no address": listening.Config.Url = ""; break;
            case "unreadable address": listening.Config.Url = "ftp://remote.example"; break;
            default: listening.Config.AccessToken = "to\nken"; break;
        }

        await listening.PassAsync();

        listening.First.State.Should().Be(HubConnectionState.Disconnected);
        listening.Current.Should().BeEmpty();
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_AnotherSettingChanged_KeepsTheListener()
    {
        await using var remote = await StartRemoteAsync(new ConcurrentQueue<SeenRequest>());
        await using var listening = await ListeningAsync(remote.Urls.Single());

        listening.Config.SyncIntervalMinutes = 30;
        listening.Config.SyncBoluses = false;
        await listening.PassAsync();

        listening.Current.Should().ContainSingle().Which.Should().BeSameAs(listening.First);
        listening.First.State.Should().Be(HubConnectionState.Connected);
    }

    /// <summary>A store that is down says nothing about the settings.</summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_StoreDownOnALaterPass_KeepsTheListener()
    {
        await using var remote = await StartRemoteAsync(new ConcurrentQueue<SeenRequest>());
        await using var listening = await ListeningAsync(remote.Urls.Single());

        listening.Loader.Failure = new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException());
        await listening.PassAsync();

        listening.Current.Should().ContainSingle().Which.Should().BeSameAs(listening.First);
        listening.First.State.Should().Be(HubConnectionState.Connected);
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_TenantNoLongerActive_StopsTheListener()
    {
        await using var remote = await StartRemoteAsync(new ConcurrentQueue<SeenRequest>());
        await using var listening = await ListeningAsync(remote.Urls.Single());
        // Tracked for a tenant the active list does not hold, as one deactivated since it connected is.
        var connections = HubConnections(listening.Service);
        connections.TryRemove(connections.Keys.Single(), out _);
        connections[Guid.NewGuid()] = listening.First;

        await listening.PassAsync();

        listening.First.State.Should().Be(HubConnectionState.Disconnected);
        listening.Current.Should().ContainSingle().Which.Should().NotBeSameAs(listening.First);
    }

    /// <summary>
    /// Two remotes answer the negotiation and then nothing. Both connects are under way at once, the
    /// third site's listener starts meanwhile, and the pass ends when the connects run out of time.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_RemotesThatNeverAnswerTheTransport_HoldNoOtherSiteAndEnd()
    {
        var silentSeen = new ConcurrentQueue<SeenRequest>();
        await using var silentA = await StartRemoteAsync(silentSeen, intercept: NeverAnsweredAsync);
        await using var silentB = await StartRemoteAsync(silentSeen, intercept: NeverAnsweredAsync);
        await using var answering = await StartRemoteAsync(new ConcurrentQueue<SeenRequest>());
        var answeringId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite()
            .SeedTenant(Guid.NewGuid(), "silent-a")
            .SeedTenant(answeringId, "answering")
            .SeedTenant(Guid.NewGuid(), "silent-b");
        var urls = new Dictionary<string, string>
        {
            ["silent-a"] = silentA.Urls.Single(),
            ["silent-b"] = silentB.Urls.Single(),
            ["answering"] = answering.Urls.Single(),
        };
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(BuildServiceProvider(db, urls: urls), logger, clock);

        var pass = InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        try
        {
            await Eventually.UntilAsync(
                "both silent remotes to be asked for a WebSocket and the other site to be connected",
                () => silentSeen.Count(r => r.Transport == HttpTransportType.WebSockets) == 2
                    && HubConnections(sut).Count == 1);
            pass.IsCompleted.Should().BeFalse();

            clock.Advance(sut.ConnectTimeout);
            await pass.WaitAsync(Eventually.DefaultPatience);

            HubConnections(sut).Should().ContainSingle().Which.Key.Should().Be(answeringId);
            logger.Entries.Where(e => e.Message.Contains("Failed to connect SignalR"))
                .Should().HaveCount(2).And.OnlyContain(e => e.Message.Contains("will rely on polling"));
            logger.Entries.Should().NotContain(e => e.Message.Contains("Unexpected error"));
        }
        finally
        {
            clock.Advance(sut.ConnectTimeout);
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// The transport opens and the remote never answers the message sent over it, which the SignalR client waits for
    /// also once its start is cancelled.
    /// </summary>
    [Theory]
    [InlineData(HttpTransportType.ServerSentEvents)]
    [InlineData(HttpTransportType.LongPolling)]
    public async Task StartRealtimeListenersAsync_RemoteThatNeverAnswersTheHandshake_EndsAtTheLimit(HttpTransportType transport)
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen, transport, silent: request => request.Method == "POST");
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var clock = new FakeTimeProvider();
        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(
            BuildServiceProvider(db, urls: new Dictionary<string, string> { ["test-tenant"] = remote.Urls.Single() }),
            logger, clock);

        var pass = InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        await Eventually.UntilAsync("the remote to get the handshake", () => seen.Any(r =>
            r.Method == "POST" && !r.PathAndQuery.Contains("/negotiate", StringComparison.Ordinal)));
        clock.Advance(sut.ConnectTimeout);

        await pass.WaitAsync(Eventually.DefaultPatience);
        logger.Entries.Should().Contain(e => e.Message.Contains("Failed to connect SignalR"));
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>The caller's cancellation of a connect that is under way is no failed connect.</summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_CancelledWhileARemoteDoesNotAnswer_PropagatesAndLogsNothing()
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var silent = await StartRemoteAsync(seen, intercept: NeverAnsweredAsync);
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "silent");
        using var cts = new CancellationTokenSource();
        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(
            BuildServiceProvider(db, urls: new Dictionary<string, string> { ["silent"] = silent.Urls.Single() }),
            logger, new FakeTimeProvider());

        var pass = InvokeStartRealtimeListenersAsync(sut, cts.Token);
        await Eventually.UntilAsync(
            "the remote to be asked for a WebSocket", () => seen.Any(r => r.Transport == HttpTransportType.WebSockets));
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => pass.WaitAsync(Eventually.DefaultPatience))
            .Should().ThrowAsync<OperationCanceledException>();
        logger.Entries.Should().BeEmpty();
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// A proxy that swallows the WebSocket upgrade still passes server-sent events. The first connect
    /// and the SignalR client's own reconnect both get past the upgrade.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartRealtimeListenersAsync_UpgradeNeverAnswered_ListensOnServerSentEvents(bool onReconnect)
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        var swallow = !onReconnect;
        HttpContext? opened = null;
        await using var remote = await StartRemoteAsync(seen, intercept: context =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
                return Task.FromResult(false);
            if (Volatile.Read(ref swallow))
                return NeverAnsweredAsync(context);
            opened = context;
            return Task.FromResult(false);
        });
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var clock = new FakeTimeProvider();
        var sut = NewService(
            BuildServiceProvider(db, urls: new Dictionary<string, string> { ["test-tenant"] = remote.Urls.Single() }),
            new ListLogger<NocturneRemoteConnectorBackgroundService>(), clock);

        var pass = InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        try
        {
            if (onReconnect)
            {
                await pass.WaitAsync(Eventually.DefaultPatience);
                seen.Clear();
                Volatile.Write(ref swallow, true);
                opened!.Abort();
            }

            await Eventually.UntilAsync(
                "the remote to be asked for a WebSocket", () => seen.Any(r => r.Transport == HttpTransportType.WebSockets));
            clock.Advance(sut.ConnectTimeout / 2);

            await pass.WaitAsync(Eventually.DefaultPatience);
            await Eventually.UntilAsync(
                "the listener to be connected",
                () => HubConnections(sut).Values.SingleOrDefault()?.State == HubConnectionState.Connected);
            seen.Should().Contain(r => r.Transport == HttpTransportType.ServerSentEvents);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A client on long polling tells the remote that it ends the connection. A remote that does not answer
    /// that holds neither the pass nor the shutdown.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingAListener_RemoteThatDoesNotAnswerTheEnd_IsNotWaitedForWithoutLimit(bool atShutdown)
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        var isSilent = false;
        await using var remote = await StartRemoteAsync(
            seen, HttpTransportType.LongPolling, silent: _ => Volatile.Read(ref isSilent));
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var loader = new ChangingConfigLoader(new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = "test-token",
        });
        var clock = new TimerObservingClock();
        var sut = NewService(
            BuildServiceProvider(db, loader: loader), new ListLogger<NocturneRemoteConnectorBackgroundService>(), clock);
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        HubConnections(sut).Should().ContainSingle();

        loader.Config.Enabled = false;
        seen.Clear();
        Volatile.Write(ref isSilent, true);
        bool IsLimit(TimerSpec timer) => timer.DueTime == sut.ConnectTimeout;
        var limitsBefore = clock.Created(IsLimit);
        var stopping = atShutdown
            ? InvokeStopRealtimeListenersAsync(sut)
            : InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        await Eventually.UntilAsync("the remote to be told of the end", () => seen.Any(r => r.Method != "GET"));
        // The remote can hear of the end before the service has put its limit on the clock.
        await clock.WaitForCreatedAsync(limitsBefore + 1, IsLimit, "the service to limit its wait for the end");
        stopping.IsCompleted.Should().BeFalse();
        clock.Advance(sut.ConnectTimeout);

        await stopping.WaitAsync(Eventually.DefaultPatience);
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// Two remotes do not answer the end. Both are told at once, a third site's listener stops, or starts,
    /// meanwhile, and one limit on the clock ends both.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingListeners_RemotesThatDoNotAnswerTheEnd_ShareOneLimitAndHoldNoOtherSite(bool atShutdown)
    {
        ConcurrentQueue<SeenRequest>[] seen = [new(), new()];
        var isSilent = false;
        await using var silentA = await StartRemoteAsync(
            seen[0], HttpTransportType.LongPolling, silent: _ => Volatile.Read(ref isSilent));
        await using var silentB = await StartRemoteAsync(
            seen[1], HttpTransportType.LongPolling, silent: _ => Volatile.Read(ref isSilent));
        await using var answering = await StartRemoteAsync(new ConcurrentQueue<SeenRequest>());
        var answeringId = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite()
            .SeedTenant(Guid.NewGuid(), "silent-a")
            .SeedTenant(answeringId, "answering")
            .SeedTenant(Guid.NewGuid(), "silent-b");
        var urls = new Dictionary<string, string>
        {
            ["silent-a"] = silentA.Urls.Single(),
            ["silent-b"] = silentB.Urls.Single(),
            ["answering"] = answering.Urls.Single(),
        };
        var clock = new TimerObservingClock();
        var sut = NewService(BuildServiceProvider(db, urls: urls), new ListLogger<NocturneRemoteConnectorBackgroundService>(), clock);
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        var connections = HubConnections(sut);
        connections.Should().HaveCount(3);

        if (!atShutdown)
        {
            // Tracked for tenants the active list does not hold, as those deactivated since they connected are.
            foreach (var id in connections.Keys.Where(id => id != answeringId).ToList())
            {
                connections.TryRemove(id, out var connection);
                connections[Guid.NewGuid()] = connection!;
            }

            connections.TryRemove(answeringId, out var ended);
            await ended!.DisposeAsync();
            urls["silent-a"] = urls["silent-b"] = urls["answering"];
        }

        foreach (var requests in seen)
            requests.Clear();
        Volatile.Write(ref isSilent, true);
        bool IsLimit(TimerSpec timer) => timer.DueTime == sut.ConnectTimeout;
        var limitsBefore = clock.Created(IsLimit);
        var stopping = atShutdown
            ? InvokeStopRealtimeListenersAsync(sut)
            : InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        await Eventually.UntilAsync(
            "both silent remotes to be told of the end and the other site to be done",
            () => seen.All(requests => requests.Any(r => r.Method != "GET"))
                && (atShutdown ? connections.IsEmpty : connections.Count == 3));
        // The remotes can hear of the end before the service has put its limits on the clock.
        await clock.WaitForCreatedAsync(
            limitsBefore + (atShutdown ? 3 : 5), IsLimit, "the service to limit each wait for the end, and each connect");
        stopping.IsCompleted.Should().BeFalse();
        clock.Advance(sut.ConnectTimeout);

        await stopping.WaitAsync(Eventually.DefaultPatience);
        connections.Should().HaveCount(atShutdown ? 0 : 3);
        await InvokeStopRealtimeListenersAsync(sut);
    }

    /// <summary>
    /// A remote that answers negotiate but fails every transport it offered makes the client throw an
    /// <see cref="AggregateException"/> of the transport failures. That is a failed connect to fall
    /// back from, with the connection disposed, not an unexpected error.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_EveryOfferedTransportFails_IsAFailedConnectAndLeavesNoConnection()
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(
            seen,
            HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            intercept: context =>
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                return Task.FromResult(true);
            });
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = "test-token",
        };

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(BuildServiceProvider(db, config), logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect SignalR") && e.Exception is AggregateException);
        logger.Entries.Should().NotContain(e => e.Message.Contains("Unexpected error starting real-time listener"));
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// A remote that refuses the handshake with an error makes the client throw a
    /// <see cref="HubException"/>, which is a failed connect too.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_HandshakeRefusedWithAnError_IsAFailedConnectAndLeavesNoConnection()
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(
            seen,
            HttpTransportType.WebSockets,
            intercept: async context =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                    return false;

                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await socket.ReceiveAsync(new byte[1024], CancellationToken.None);
                await socket.SendAsync(
                    "{\"error\":\"nope\"}"u8.ToArray(),
                    System.Net.WebSockets.WebSocketMessageType.Text,
                    true,
                    CancellationToken.None);
                await socket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                return true;
            });
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = "test-token",
        };

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(BuildServiceProvider(db, config), logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect SignalR") && e.Exception is HubException);
        logger.Entries.Should().NotContain(e => e.Message.Contains("Unexpected error starting real-time listener"));
        HubConnections(sut).Should().BeEmpty();
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_AMessageLongerThanTheLimit_FailsTheConnection()
    {
        await using var remote = await StartRemoteAsync(
            new ConcurrentQueue<SeenRequest>(),
            HttpTransportType.WebSockets,
            intercept: async context =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                    return false;

                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await socket.ReceiveAsync(new byte[1024], CancellationToken.None);
                await socket.SendAsync(
                    new byte[HubMessageLimitWebSocket.DefaultMaxMessageBytes + 1],
                    System.Net.WebSockets.WebSocketMessageType.Text,
                    true,
                    CancellationToken.None);
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
                return true;
            });
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = "test-token",
        };
        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(BuildServiceProvider(db, config), logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect SignalR") && e.Exception is WebSocketException);
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// A connect that failed on every transport is a failed connect only when each transport failed
    /// for a reason a connect fails. A defect among them, wrapped as the client wraps it, is not.
    /// </summary>
    [Fact]
    public void IsFailedConnect_AnAggregateIsOneOnlyWhenEveryInnerExceptionIs()
    {
        var failed = new HttpRequestException("500");
        var defect = new NullReferenceException();

        NocturneRemoteConnectorBackgroundService.IsFailedConnect(
            new AggregateException(failed, new Exception("wrapped", failed)), CancellationToken.None).Should().BeTrue();
        NocturneRemoteConnectorBackgroundService.IsFailedConnect(
            new AggregateException(failed, defect), CancellationToken.None).Should().BeFalse();
        NocturneRemoteConnectorBackgroundService.IsFailedConnect(
            new AggregateException(failed, new Exception("wrapped", defect)), CancellationToken.None).Should().BeFalse();
    }

    [Fact]
    public void IsFailedConnect_ACancellationTheCallerAskedForIsNot_ButATimeoutIs()
    {
        using var cts = new CancellationTokenSource();
        NocturneRemoteConnectorBackgroundService.IsFailedConnect(new OperationCanceledException(), cts.Token).Should().BeTrue();

        cts.Cancel();

        NocturneRemoteConnectorBackgroundService.IsFailedConnect(new OperationCanceledException(), cts.Token).Should().BeFalse();
        NocturneRemoteConnectorBackgroundService.IsFailedConnect(new NullReferenceException(), cts.Token).Should().BeFalse();
    }

    /// <summary>
    /// A connection that fails to stop is reported, and the rest still stop. A stop takes no token, so
    /// no cancellation of the caller reaches it.
    /// </summary>
    [Fact]
    public async Task StopRealtimeListenersAsync_AConnectionThatFailsToStop_IsReportedAndTheRestStop()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(BuildServiceProvider(db), logger);
        var disposed = new HubConnectionBuilder().WithUrl("http://127.0.0.1:9/hubs/data").Build();
        await disposed.DisposeAsync();
        var idle = new HubConnectionBuilder().WithUrl("http://127.0.0.1:9/hubs/data").Build();
        HubConnections(sut)[Guid.NewGuid()] = disposed;
        HubConnections(sut)[Guid.NewGuid()] = idle;

        await InvokeStopRealtimeListenersAsync(sut);

        logger.Entries.Should().Contain(e => e.Message.Contains("Error disposing a"));
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// A stored URL the resolver refuses is the listener's to report: it cannot connect, and
    /// letting the rejection reach the per-tenant catch would file it as an unexpected error.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_UnresolvableUrl_ReportsItAndSkipsTenant()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = "ftp://x",
            AccessToken = "test-token",
        };

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var serviceProvider = BuildServiceProvider(db, config);
        var sut = new NocturneRemoteConnectorBackgroundService(
            serviceProvider, new ConnectorSyncBudget(), Mock.Of<IJobLedger>(), serviceProvider.GetRequiredService<ActiveTenantSnapshot>(), logger, TimeProvider.System);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("cannot be resolved to an absolute http(s) URL")
            && e.Message.Contains("test-tenant"));
        logger.Entries.Should().NotContain(e =>
            e.Message.Contains("Unexpected error starting real-time listener"));
        logger.Entries.Should().NotContain(e => e.Message.Contains("Failed to connect SignalR"));
    }

    [Theory]
    [InlineData("http://127.0.0.1:9")]
    [InlineData]
    public async Task StartRealtimeListenersAsync_ConnectsUnderThePermitForTheApprovedOrigins(params string[] approved)
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var config = new NocturneRemoteConnectorConfiguration { Enabled = true, Url = "http://127.0.0.1:9", AccessToken = "test-token" };
        config.ApproveOrigins(approved);
        var held = new ConcurrentQueue<IReadOnlyCollection<string>>();
        var sut = NewService(
            BuildServiceProvider(db, config, network: () => new PermitRecorder(held)),
            NullLogger<NocturneRemoteConnectorBackgroundService>.Instance);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        held.Should().NotBeEmpty().And.OnlyContain(origins => origins.SequenceEqual(approved));
    }

    /// <summary>
    /// The negotiate request goes through the connector client, so its address is checked as the
    /// address of a read is: a link-local one is not requested.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_NegotiateRequest_IsCheckedAsTheConnectorsReadsAre()
    {
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = "http://169.254.1.1",
            AccessToken = "test-token",
        };

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(BuildServiceProvider(db, config), logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect SignalR") && e.Exception is OutboundRefusedException);
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// A remote may answer the negotiate request with another address, in the negotiate response or as
    /// an HTTP redirect. The request that follows goes through the connector client too, so that
    /// address is checked like the first.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartRealtimeListenersAsync_AddressANegotiateRedirectNames_IsCheckedAsTheConnectorsReadsAre(bool httpRedirect)
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen, routes: app =>
            app.MapPost("/moved/hubs/data/negotiate", context =>
            {
                if (httpRedirect)
                {
                    context.Response.Redirect(
                        "http://169.254.1.1/hubs/data/negotiate", permanent: false, preserveMethod: true);
                    return Task.CompletedTask;
                }

                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync("""{"url":"http://169.254.1.1/hubs/data"}""");
            }));
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = $"{remote.Urls.Single()}/moved",
            AccessToken = "test-token",
        };

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(BuildServiceProvider(db, config), logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect SignalR") && e.Exception is OutboundRefusedException);
        seen.Should().ContainSingle().Which.PathAndQuery.Should().StartWith("/moved/hubs/data/negotiate");
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// The long polling and server-sent events transports post what the connection sends, through the
    /// connector client, which follows a redirect of a request with a body only within its origin
    /// (<see cref="Nocturne.Connectors.Core.Services.LinkLocalGuardHandler"/>). A remote that answers
    /// such a post with a redirect to another origin, here the same host on another port, gets no
    /// connection, and that origin receives nothing.
    /// </summary>
    [Theory]
    [InlineData(HttpTransportType.LongPolling, false)]
    [InlineData(HttpTransportType.LongPolling, true)]
    [InlineData(HttpTransportType.ServerSentEvents, false)]
    [InlineData(HttpTransportType.ServerSentEvents, true)]
    public async Task StartRealtimeListenersAsync_RemoteRedirectingASendToAnotherOrigin_SendsNothingThere(
        HttpTransportType transport, bool permanent)
    {
        var seenElsewhere = new ConcurrentQueue<SeenRequest>();
        await using var elsewhere = await StartRemoteAsync(seenElsewhere, transport);
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen, transport, routes: app =>
            app.Use((context, next) =>
            {
                if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != "/hubs/data")
                    return next(context);

                context.Response.Redirect(
                    $"{elsewhere.Urls.Single()}/hubs/data{context.Request.QueryString}", permanent, preserveMethod: true);
                return Task.CompletedTask;
            }));
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = "test-token",
        };

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(BuildServiceProvider(db, config), logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        seen.Should().Contain(r => r.Method == "POST" && r.PathAndQuery.StartsWith("/hubs/data?"));
        seenElsewhere.Should().BeEmpty();
        logger.Entries.Should().Contain(e => e.Message.Contains("Failed to connect SignalR"));
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// Told to skip the negotiate request, the SignalR client dials the WebSocket first. The socket
    /// goes through the connector client as a request does, so its address is checked the same way.
    /// </summary>
    [Fact]
    public async Task SendThroughConnectorClient_WebSocketOpenedWithoutNegotiation_IsCheckedAsTheConnectorsReadsAre()
    {
        using var db = TestDbContextFactory.CreateSqlite();
        var serviceProvider = BuildServiceProvider(db);

        await using var connection = new HubConnectionBuilder()
            .WithUrl("http://169.254.1.1/hubs/data", options =>
            {
                NocturneRemoteConnectorBackgroundService.SendThroughConnectorClient(
                    options,
                    serviceProvider.GetRequiredService<IHttpClientFactory>(),
                    serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>(),
                    StoredToken(options.Url!),
                    Eventually.DefaultPatience,
                    TimeProvider.System);
                options.SkipNegotiation = true;
                options.Transports = HttpTransportType.WebSockets;
            })
            .Build();

        var start = () => connection.StartAsync();

        await start.Should().ThrowAsync<WebSocketException>()
            .WithInnerException(typeof(OutboundRefusedException));
    }

    /// <summary>
    /// The SignalR client builds its <see cref="HttpClient"/> when it makes a connection, whichever
    /// transport it is told to use, so a connection that dials a WebSocket first also reads the
    /// realtime client's handler before it sends.
    /// </summary>
    [Fact]
    public async Task SendThroughConnectorClient_WebSocketOpenedWithoutNegotiation_RealtimeClientNotRegistered_SendsNothing()
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen);
        using var db = TestDbContextFactory.CreateSqlite();
        var sent = new ConcurrentQueue<string>();
        var serviceProvider = BuildServiceProvider(db, sent: sent, connectorClient: false);

        await using var connection = new HubConnectionBuilder()
            .WithUrl($"{remote.Urls.Single()}/hubs/data", options =>
            {
                NocturneRemoteConnectorBackgroundService.SendThroughConnectorClient(
                    options,
                    serviceProvider.GetRequiredService<IHttpClientFactory>(),
                    serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>(),
                    StoredToken(options.Url!),
                    Eventually.DefaultPatience,
                    TimeProvider.System);
                options.SkipNegotiation = true;
                options.Transports = HttpTransportType.WebSockets;
            })
            .Build();

        var start = () => connection.StartAsync();

        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{NocturneRemoteConnectorInstaller.RealtimeHttpClientName}*");
        seen.Should().BeEmpty();
        sent.Should().BeEmpty();
    }

    /// <summary>
    /// The listener opens each WebSocket itself, and reads the realtime client's handler before it
    /// builds the socket: with no connector client under that name it sends no handshake, and asks
    /// for no access token. It reads the stored token for a header only after a provider that gives
    /// none, as this one does for an address on the configured origin, so it has not read that
    /// either. The factory is called as the SignalR client calls it, since a connection reads the
    /// same handler for its <see cref="HttpClient"/> first.
    /// </summary>
    [Fact]
    public async Task SendThroughConnectorClient_WebSocketFactory_RealtimeClientNotRegistered_SendsNoHandshake()
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen);
        using var db = TestDbContextFactory.CreateSqlite();
        var sent = new ConcurrentQueue<string>();
        var serviceProvider = BuildServiceProvider(db, sent: sent, connectorClient: false);
        var accessTokensAsked = 0;
        var options = new HttpConnectionOptions
        {
            AccessTokenProvider = () =>
            {
                Interlocked.Increment(ref accessTokensAsked);
                return Task.FromResult<string?>(null);
            },
        };
        NocturneRemoteConnectorBackgroundService.SendThroughConnectorClient(
            options,
            serviceProvider.GetRequiredService<IHttpClientFactory>(),
            serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>(),
            StoredToken(new Uri(remote.Urls.Single())), Eventually.DefaultPatience, TimeProvider.System);
        var address = new UriBuilder(remote.Urls.Single()) { Scheme = "ws", Path = "/hubs/data" }.Uri;

        var open = async () =>
        {
            using var socket = await options.WebSocketFactory!(
                new WebSocketConnectionContext(address, options), CancellationToken.None);
        };

        await open.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{NocturneRemoteConnectorInstaller.RealtimeHttpClientName}*");
        accessTokensAsked.Should().Be(0);
        seen.Should().BeEmpty();
        sent.Should().BeEmpty();
    }

    /// <summary>
    /// Whichever transport the remote offers, every request it receives, the negotiate request and the
    /// transport's own, went out through the connector's realtime client and carries the site's token.
    /// </summary>
    [Theory]
    [InlineData(HttpTransportType.WebSockets)]
    [InlineData(HttpTransportType.ServerSentEvents)]
    [InlineData(HttpTransportType.LongPolling)]
    public async Task StartRealtimeListenersAsync_AllowedAddress_ConnectsOnEachTransportThroughTheConnectorClient(
        HttpTransportType transport)
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen, transport);
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = "test-token",
        };

        var sent = new ConcurrentQueue<string>();
        var sut = NewService(
            BuildServiceProvider(db, config, sent),
            new ListLogger<NocturneRemoteConnectorBackgroundService>());

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        try
        {
            HubConnections(sut).Values.Should().ContainSingle()
                .Which.State.Should().Be(HubConnectionState.Connected);

            var received = seen.ToList();
            received.Should().Contain(r => r.Method == "POST" && r.PathAndQuery.StartsWith("/hubs/data/negotiate"));
            received.Should().Contain(r => r.Transport == transport);
            received.Should().OnlyContain(r => r.Authorization == "Bearer test-token" && r.UserAgent != "");
            received.Select(r => r.Line).Should().BeSubsetOf(sent);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    [Fact]
    public async Task StartRealtimeListenersAsync_ALostListenerWhoseTokenIsRefused_IsStopped()
    {
        var remote = await StartRemoteAsync(new ConcurrentQueue<SeenRequest>());
        var tenant = Guid.NewGuid();
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(tenant, "test-tenant");
        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = "test-token",
        };
        var holds = new StoredSignInHolds();
        var sut = NewService(
            BuildServiceProvider(db, config, new ConcurrentQueue<string>(), holds: holds),
            new ListLogger<NocturneRemoteConnectorBackgroundService>());
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        var listener = HubConnections(sut)[tenant];
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Reconnecting += _ =>
        {
            lost.TrySetResult();
            return Task.CompletedTask;
        };
        await remote.DisposeAsync();
        await lost.Task.WaitAsync(Eventually.DefaultPatience);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);
        HubConnections(sut).Should().ContainKey(tenant, "a lost listener whose token is good reconnects by itself");

        await holds.Open().StartIfRefusedAsync(config, ConnectorSyncReason.SignInSecretRefused, earlier: null);
        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        HubConnections(sut).Should().BeEmpty();
        listener.State.Should().Be(HubConnectionState.Disconnected);
    }

    /// <summary>
    /// A negotiate response may name another address with an access token for it. The SignalR client
    /// sends that token in place of the configured one, on the WebSocket as on its requests.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_NegotiateRedirectWithAnAccessToken_ConnectsThereWithThatToken()
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen, routes: app =>
            app.MapPost("/moved/hubs/data/negotiate", context =>
            {
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync(
                    $$"""{"url":"{{app.Urls.Single()}}/hubs/data","accessToken":"redirect-token"}""");
            }));
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = $"{remote.Urls.Single()}/moved",
            AccessToken = "test-token",
        };

        var sent = new ConcurrentQueue<string>();
        var sut = NewService(
            BuildServiceProvider(db, config, sent),
            new ListLogger<NocturneRemoteConnectorBackgroundService>());

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        try
        {
            HubConnections(sut).Values.Should().ContainSingle()
                .Which.State.Should().Be(HubConnectionState.Connected);

            var received = seen.ToList();
            received.Should().Contain(r =>
                r.PathAndQuery.StartsWith("/moved/") && r.Authorization == "Bearer test-token");
            var redirected = received.Where(r => r.PathAndQuery.StartsWith("/hubs/data")).ToList();
            redirected.Should().Contain(r => r.Transport == HttpTransportType.WebSockets);
            redirected.Should().OnlyContain(r => r.Authorization == "Bearer redirect-token");
            received.Select(r => r.Line).Should().BeSubsetOf(sent);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// A request to the connector's configured address carries the connector's token. A request to an
    /// address a negotiate response named on another origin, here the same host on another port,
    /// carries the access token that response supplied, if any, on every transport.
    /// </summary>
    [Theory]
    [InlineData(HttpTransportType.WebSockets, null)]
    [InlineData(HttpTransportType.ServerSentEvents, null)]
    [InlineData(HttpTransportType.LongPolling, null)]
    [InlineData(HttpTransportType.WebSockets, "redirect-token")]
    [InlineData(HttpTransportType.ServerSentEvents, "redirect-token")]
    [InlineData(HttpTransportType.LongPolling, "redirect-token")]
    public async Task StartRealtimeListenersAsync_AddressANegotiateResponseNamesOnAnotherOrigin_CarriesTheTokenThatResponseSupplied(
        HttpTransportType transport, string? redirectToken)
    {
        var seenElsewhere = new ConcurrentQueue<SeenRequest>();
        await using var elsewhere = await StartRemoteAsync(seenElsewhere, transport);
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen, routes: app =>
            app.MapPost("/moved/hubs/data/negotiate", context =>
            {
                var address = $"{elsewhere.Urls.Single()}/hubs/data";
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync(redirectToken is null
                    ? $$"""{"url":"{{address}}"}"""
                    : $$"""{"url":"{{address}}","accessToken":"{{redirectToken}}"}""");
            }));
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = $"{remote.Urls.Single()}/moved",
            AccessToken = "test-token",
        };

        var sut = NewService(
            BuildServiceProvider(db, config),
            new ListLogger<NocturneRemoteConnectorBackgroundService>());

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        try
        {
            HubConnections(sut).Values.Should().ContainSingle()
                .Which.State.Should().Be(HubConnectionState.Connected);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }

        seen.Should().ContainSingle().Which.Authorization.Should().Be("Bearer test-token");
        seenElsewhere.Should().Contain(r => r.Method == "POST" && r.PathAndQuery.StartsWith("/hubs/data/negotiate"));
        seenElsewhere.Should().Contain(r => r.Transport == transport);
        var carried = redirectToken is null ? "" : $"Bearer {redirectToken}";
        seenElsewhere.Should().OnlyContain(r => r.Authorization == carried);
    }

    /// <summary>
    /// A negotiate response may name another path on the origin the connector is configured with. Every
    /// request there, on every transport, carries the connector's token.
    /// </summary>
    [Theory]
    [InlineData(HttpTransportType.WebSockets)]
    [InlineData(HttpTransportType.ServerSentEvents)]
    [InlineData(HttpTransportType.LongPolling)]
    public async Task StartRealtimeListenersAsync_NegotiateRedirectToAnotherPathOnTheConfiguredOrigin_SendsTheConnectorsToken(
        HttpTransportType transport)
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen, transport, routes: app =>
            app.MapPost("/moved/hubs/data/negotiate", context =>
            {
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync($$"""{"url":"{{app.Urls.Single()}}/hubs/data"}""");
            }));
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = $"{remote.Urls.Single()}/moved",
            AccessToken = "test-token",
        };

        var sut = NewService(
            BuildServiceProvider(db, config),
            new ListLogger<NocturneRemoteConnectorBackgroundService>());

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        try
        {
            HubConnections(sut).Values.Should().ContainSingle()
                .Which.State.Should().Be(HubConnectionState.Connected);
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }

        seen.Should().Contain(r => r.PathAndQuery.StartsWith("/moved/hubs/data/negotiate"));
        seen.Should().Contain(r => r.Method == "POST" && r.PathAndQuery.StartsWith("/hubs/data/negotiate"));
        seen.Should().Contain(r => r.Transport == transport);
        seen.Should().OnlyContain(r => r.Authorization == "Bearer test-token");
    }

    /// <summary>
    /// An origin is a scheme, a host and a port. A default port written out, a host in another case or
    /// in its ASCII form, and a WebSocket scheme for its HTTP one all name the configured origin.
    /// </summary>
    [Theory]
    [InlineData("http://remote.example/base", "http://remote.example/hubs/data")]
    [InlineData("http://remote.example/base", "http://remote.example:80/hubs/data")]
    [InlineData("http://remote.example:80", "http://REMOTE.Example/hubs/data")]
    [InlineData("https://remote.example", "https://remote.example:443/hubs/data")]
    [InlineData("http://remote.example", "ws://remote.example/hubs/data?id=1")]
    [InlineData("https://remote.example:443", "wss://remote.example/hubs/data?id=1")]
    [InlineData("http://remote.example", "ws://remote.example:80/hubs/data")]
    [InlineData("http://[::1]:5000", "ws://[0:0:0:0:0:0:0:1]:5000/hubs/data")]
    [InlineData("https://b\u00fccher.example", "https://xn--bcher-kva.example/hubs/data")]
    public void ConfiguredOriginToken_AddressOnTheConfiguredOrigin_IsSentTheToken(string configured, string address) =>
        StoredToken(new Uri(configured)).AuthorizationFor(new Uri(address)).Should().Be("Bearer test-token");

    /// <summary>
    /// The same host on the other scheme or on another port is another origin, as is a host that only
    /// holds the configured one's name, or that ends it with a dot.
    /// </summary>
    [Theory]
    [InlineData("http://remote.example", "https://remote.example/hubs/data")]
    [InlineData("http://remote.example", "wss://remote.example/hubs/data")]
    [InlineData("https://remote.example", "http://remote.example:443/hubs/data")]
    [InlineData("https://remote.example", "ws://remote.example/hubs/data")]
    [InlineData("http://remote.example", "http://remote.example:8080/hubs/data")]
    [InlineData("http://remote.example", "http://other.example/hubs/data")]
    [InlineData("http://remote.example", "http://remote.example.other.example/hubs/data")]
    [InlineData("http://remote.example", "http://remote.example@other.example/hubs/data")]
    [InlineData("http://remote.example", "http://remote.example./hubs/data")]
    [InlineData("http://[::1]:5000", "http://[::2]:5000/hubs/data")]
    public void ConfiguredOriginToken_AddressOnAnotherOrigin_IsSentNone(string configured, string address) =>
        StoredToken(new Uri(configured)).AuthorizationFor(new Uri(address)).Should().BeNull();

    /// <summary>
    /// A header carries visible ASCII and spaces. The listener opens no connection with a stored token
    /// that holds anything else: it says so, naming the tenant and not the token.
    /// </summary>
    [Theory]
    [InlineData("test\r\ntoken")]
    [InlineData("test-t\u00f6ken")]
    public async Task StartRealtimeListenersAsync_TokenAHeaderCannotCarry_OpensNoConnectionAndReportsIt(
        string accessToken)
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen);
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = accessToken,
        };

        var sent = new ConcurrentQueue<string>();
        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(BuildServiceProvider(db, config, sent), logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message, Exception? Exception)>(e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("cannot be sent in a header")
            && e.Message.Contains("test-tenant"));
        logger.Text.Should().NotContain(text => text.Contains(accessToken));
        seen.Should().BeEmpty();
        sent.Should().BeEmpty();
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// A control character, a line break and a character outside ASCII are each more than a header
    /// carries, and a space is not.
    /// </summary>
    [Theory]
    [InlineData("test\rtoken", false)]
    [InlineData("test\ntoken", false)]
    [InlineData("test\ttoken", false)]
    [InlineData("test\0token", false)]
    [InlineData("test\u007ftoken", false)]
    [InlineData("test-t\u00f6ken", false)]
    [InlineData("test token~", true)]
    public void ConfiguredOriginToken_For_MakesATokenOnlyOfWhatAHeaderCarries(string accessToken, bool carried) =>
        (NocturneRemoteConnectorBackgroundService.ConfiguredOriginToken
            .For(new Uri("http://remote.example"), accessToken) is not null).Should().Be(carried);

    /// <summary>
    /// The factory hands a name nobody registered a default handler, and client defaults, such as the
    /// service defaults set, give that name handler actions too, so its options read like a registered
    /// client's. The listener reads the handler it is handed, and sends nothing through one that is
    /// not a connector client's.
    /// </summary>
    [Fact]
    public async Task StartRealtimeListenersAsync_RealtimeClientNotRegistered_SendsNothing()
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen);
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = "test-token",
        };

        var sent = new ConcurrentQueue<string>();
        var serviceProvider = BuildServiceProvider(db, config, sent, connectorClient: false);
        serviceProvider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>()
            .Get(NocturneRemoteConnectorInstaller.RealtimeHttpClientName)
            .HttpMessageHandlerBuilderActions.Should().NotBeEmpty(
                "client defaults configure every name, whether or not a client is registered under it");

        var logger = new ListLogger<NocturneRemoteConnectorBackgroundService>();
        var sut = NewService(serviceProvider, logger);

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        logger.Entries.Should().Contain(e =>
            e.Message.Contains("Failed to connect SignalR")
            && e.Exception is InvalidOperationException
            && e.Exception.Message.Contains(NocturneRemoteConnectorInstaller.RealtimeHttpClientName));
        seen.Should().BeEmpty();
        sent.Should().BeEmpty();
        HubConnections(sut).Should().BeEmpty();
    }

    /// <summary>
    /// The API registers its clients under the service defaults, which add handlers of their own to
    /// every client. The realtime client still reads as a connector client there, and a name nobody
    /// registered still does not.
    /// </summary>
    [Fact]
    public void Guarded_UnderTheServiceDefaults_AcceptsTheRealtimeClientAndRefusesAnUnregisteredName()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            EnvironmentName = Environments.Production,
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "",
            ["Connectors:NocturneRemote:Enabled"] = "true",
        });
        builder.AddServiceDefaults();
        new NocturneRemoteConnectorInstaller().Install(builder.Services, builder.Configuration);
        using var host = builder.Build();
        var handlers = host.Services.GetRequiredService<IHttpMessageHandlerFactory>();

        var registered = () => ConnectorClientHandler.Guarded(
            handlers, NocturneRemoteConnectorInstaller.RealtimeHttpClientName);
        var unregistered = () => ConnectorClientHandler.Guarded(handlers, "a-name-nobody-registered");

        registered.Should().NotThrow();
        unregistered.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Guarded_AcceptsAClientOnlyWithTheHeaderValueGuardBeneathTheLinkLocalGuard(
        bool headerGuard, bool headerGuardAbove)
    {
        const string name = "pinned-client";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new CachedAddressResolver(OutboundDestination.SystemResolver, TimeProvider.System));
        services.AddSingleton<IPrivateAddressRule, EveryPrivateAddress>();
        services.AddTransient<Nocturne.Connectors.Core.Services.LinkLocalGuardHandler>();
        var client = services.AddHttpClient(name);
        if (headerGuard && headerGuardAbove)
            client.AddHttpMessageHandler(() => new Nocturne.Connectors.Core.Services.HeaderValueGuardHandler());
        client.AddHttpMessageHandler<Nocturne.Connectors.Core.Services.LinkLocalGuardHandler>();
        if (headerGuard && !headerGuardAbove)
            client.AddHttpMessageHandler(() => new Nocturne.Connectors.Core.Services.HeaderValueGuardHandler());
        client.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = new PinnedConnector(OutboundAddressPolicy.NotLinkLocal).ConnectAsync,
        });
        using var provider = services.BuildServiceProvider();

        var guarded = () => ConnectorClientHandler.Guarded(
            provider.GetRequiredService<IHttpMessageHandlerFactory>(), name);

        if (headerGuard && !headerGuardAbove)
            guarded.Should().NotThrow();
        else
            guarded.Should().Throw<InvalidOperationException>();
    }

    /// <summary>
    /// A remote behind a load balancer that pins a client by cookie refuses a transport request that
    /// does not carry the cookie its negotiate response set.
    /// </summary>
    [Theory]
    [InlineData(HttpTransportType.WebSockets)]
    [InlineData(HttpTransportType.ServerSentEvents)]
    [InlineData(HttpTransportType.LongPolling)]
    public async Task StartRealtimeListenersAsync_RemotePinningClientsByCookie_ConnectsOnEachTransport(
        HttpTransportType transport)
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen, transport, affinity: "node-a");
        using var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");

        var config = new NocturneRemoteConnectorConfiguration
        {
            Enabled = true,
            Url = remote.Urls.Single(),
            AccessToken = "test-token",
        };

        var sut = NewService(
            BuildServiceProvider(db, config),
            new ListLogger<NocturneRemoteConnectorBackgroundService>());

        await InvokeStartRealtimeListenersAsync(sut, CancellationToken.None);

        try
        {
            HubConnections(sut).Values.Should().ContainSingle()
                .Which.State.Should().Be(HubConnectionState.Connected);

            var received = seen.ToList();
            received.Should().Contain(r => r.Transport == transport);
            received.Where(r => !r.PathAndQuery.StartsWith("/hubs/data/negotiate"))
                .Should().OnlyContain(r => r.Cookie.Contains("affinity=node-a"));
            received.Should().NotContain(r => r.Cookie.Contains("elsewhere"));
        }
        finally
        {
            await InvokeStopRealtimeListenersAsync(sut);
        }
    }

    /// <summary>
    /// Both connections send through the one pooled connector client, to two sites a cookie jar would
    /// not tell apart: the same host on two ports. Each carries only the cookies its own site set,
    /// the WebSocket handshake's among them.
    /// </summary>
    [Fact]
    public async Task SendThroughConnectorClient_TwoRemotes_EachConnectionKeepsItsOwnCookies()
    {
        var seenA = new ConcurrentQueue<SeenRequest>();
        var seenB = new ConcurrentQueue<SeenRequest>();
        await using var remoteA = await StartRemoteAsync(seenA, affinity: "node-a");
        await using var remoteB = await StartRemoteAsync(seenB, affinity: "node-b");
        using var db = TestDbContextFactory.CreateSqlite();
        var serviceProvider = BuildServiceProvider(db);

        var cookies = new ConcurrentDictionary<WebApplication, CookieContainer>();
        HubConnection ConnectionTo(WebApplication remote) => new HubConnectionBuilder()
            .WithUrl($"{remote.Urls.Single()}/hubs/data", options =>
            {
                NocturneRemoteConnectorBackgroundService.SendThroughConnectorClient(
                    options,
                    serviceProvider.GetRequiredService<IHttpClientFactory>(),
                    serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>(),
                    StoredToken(options.Url!),
                    Eventually.DefaultPatience,
                    TimeProvider.System);
                cookies[remote] = options.Cookies;
            })
            .Build();

        await using var a = ConnectionTo(remoteA);
        await using var b = ConnectionTo(remoteB);
        await a.StartAsync();
        await b.StartAsync();

        seenA.Should().Contain(r => r.Transport == HttpTransportType.WebSockets && r.Cookie.Contains("affinity=node-a"));
        seenB.Should().Contain(r => r.Transport == HttpTransportType.WebSockets && r.Cookie.Contains("affinity=node-b"));
        seenA.Should().NotContain(r => r.Cookie.Contains("node-b"));
        seenB.Should().NotContain(r => r.Cookie.Contains("node-a"));
        cookies[remoteA].GetCookies(new Uri(remoteA.Urls.Single()))
            .Select(cookie => $"{cookie.Name}={cookie.Value}")
            .Should().BeEquivalentTo("affinity=node-a", "socket=opened");
    }

    /// <summary>
    /// A cookie jar keeps a value that no header can carry: one with a control character, or one
    /// outside ASCII. The negotiate request and the WebSocket handshake both send the connection's
    /// other cookies without it.
    /// </summary>
    [Fact]
    public async Task SendThroughConnectorClient_CookieNoHeaderCanCarry_IsLeftOutAndTheOthersAreSent()
    {
        var seen = new ConcurrentQueue<SeenRequest>();
        await using var remote = await StartRemoteAsync(seen);
        using var db = TestDbContextFactory.CreateSqlite();
        var serviceProvider = BuildServiceProvider(db);

        await using var connection = new HubConnectionBuilder()
            .WithUrl($"{remote.Urls.Single()}/hubs/data", options =>
            {
                NocturneRemoteConnectorBackgroundService.SendThroughConnectorClient(
                    options,
                    serviceProvider.GetRequiredService<IHttpClientFactory>(),
                    serviceProvider.GetRequiredService<IHttpMessageHandlerFactory>(),
                    StoredToken(options.Url!),
                    Eventually.DefaultPatience,
                    TimeProvider.System);
                var address = new Uri(remote.Urls.Single());
                options.Cookies.SetCookies(address, "control=node\u0001a; path=/");
                options.Cookies.SetCookies(address, "affinity=node-a; path=/");
                options.Cookies.SetCookies(address, "accent=caf\u00e9; path=/");
            })
            .Build();

        await connection.StartAsync();

        connection.State.Should().Be(HubConnectionState.Connected);
        seen.Should().Contain(r => r.Method == "POST" && r.PathAndQuery.StartsWith("/hubs/data/negotiate"));
        seen.Should().Contain(r => r.Transport == HttpTransportType.WebSockets);
        seen.Should().OnlyContain(r => r.Cookie == "affinity=node-a");
    }

    #region Helpers

    private static Task InvokeStartRealtimeListenersAsync(
        NocturneRemoteConnectorBackgroundService sut,
        CancellationToken cancellationToken) => sut.StartRealtimeListenersAsync(cancellationToken);

    private static Task InvokeStopRealtimeListenersAsync(NocturneRemoteConnectorBackgroundService sut) =>
        sut.StopRealtimeListenersAsync();

    private static NocturneRemoteConnectorBackgroundService NewService(
        IServiceProvider serviceProvider,
        ILogger<NocturneRemoteConnectorBackgroundService> logger,
        TimeProvider? clock = null) =>
        new(
            serviceProvider,
            new ConnectorSyncBudget(),
            Mock.Of<IJobLedger>(),
            serviceProvider.GetRequiredService<ActiveTenantSnapshot>(),
            logger,
            clock ?? TimeProvider.System);

    /// <summary>A service whose one tenant has a connected listener, and the settings its next pass reads.</summary>
    private static async Task<Listening> ListeningAsync(string url)
    {
        var db = TestDbContextFactory.CreateSqlite().SeedTenant(Guid.NewGuid(), "test-tenant");
        var loader = new ChangingConfigLoader(
            new NocturneRemoteConnectorConfiguration { Enabled = true, Url = url, AccessToken = "test-token" });
        var service = NewService(
            BuildServiceProvider(db, loader: loader), new ListLogger<NocturneRemoteConnectorBackgroundService>());
        await InvokeStartRealtimeListenersAsync(service, CancellationToken.None);
        return new Listening(db, service, loader, HubConnections(service).Values.Should().ContainSingle().Subject);
    }

    private sealed record Listening(
        SqliteTestDatabase Db,
        NocturneRemoteConnectorBackgroundService Service,
        ChangingConfigLoader Loader,
        HubConnection First) : IAsyncDisposable
    {
        public NocturneRemoteConnectorConfiguration Config => Loader.Config;

        public ICollection<HubConnection> Current => HubConnections(Service).Values;

        public Task PassAsync() => InvokeStartRealtimeListenersAsync(Service, CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await InvokeStopRealtimeListenersAsync(Service);
            Db.Dispose();
        }
    }

    /// <summary>Gives each tenant the address stored for its slug.</summary>
    private sealed class PerTenantConfigLoader(ITenantAccessor tenant, IReadOnlyDictionary<string, string> urls)
        : IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>
    {
        public Task<NocturneRemoteConnectorConfiguration> LoadForTenantAsync(CancellationToken ct) =>
            Task.FromResult(new NocturneRemoteConnectorConfiguration
            {
                Enabled = true,
                Url = urls[tenant.Context!.Slug],
                AccessToken = "test-token",
            });
    }

    /// <summary>Holds a request open until the client gives it up, as a remote that never answers it.</summary>
    private static async Task<bool> NeverAnsweredAsync(HttpContext context)
    {
        var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = context.RequestAborted.Register(() => givenUp.TrySetResult());
        await givenUp.Task;
        return true;
    }

    private sealed class ChangingConfigLoader(NocturneRemoteConnectorConfiguration config)
        : IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>
    {
        public NocturneRemoteConnectorConfiguration Config => config;

        public Exception? Failure { get; set; }

        public Task<NocturneRemoteConnectorConfiguration> LoadForTenantAsync(CancellationToken ct) =>
            Failure is null ? Task.FromResult(config) : Task.FromException<NocturneRemoteConnectorConfiguration>(Failure);
    }

    private static NocturneRemoteConnectorBackgroundService.ConfiguredOriginToken StoredToken(Uri configured) =>
        NocturneRemoteConnectorBackgroundService.ConfiguredOriginToken.For(configured, "test-token")!;

    private static ConcurrentDictionary<Guid, HubConnection> HubConnections(NocturneRemoteConnectorBackgroundService sut)
        => (ConcurrentDictionary<Guid, HubConnection>)typeof(NocturneRemoteConnectorBackgroundService)
            .GetField("_hubConnections", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(sut)!;

    /// <summary>
    /// Builds a service provider wired up for the NocturneRemoteConnectorBackgroundService, with the
    /// HTTP clients the connector's installer registers. When <paramref name="config"/> is null, no
    /// config loader is registered (used for the "no tenants" scenario where it's never resolved).
    /// </summary>
    /// <param name="loader">Replaces the loader <paramref name="config"/> would register.</param>
    /// <param name="urls">The address of each tenant's remote by slug, in place of one <paramref name="config"/> for all.</param>
    /// <param name="sent">
    /// Takes the method and path of each request the realtime client sends, a WebSocket handshake
    /// included. It is recorded beneath the guard, so each hop of a redirect is one.
    /// </param>
    /// <param name="connectorClient">
    /// False leaves the installer out, so no client is registered under the realtime client's name,
    /// and records to <paramref name="sent"/> from a default every client name gets.
    /// </param>
    private static IServiceProvider BuildServiceProvider(
        SqliteTestDatabase db,
        NocturneRemoteConnectorConfiguration? config = null,
        ConcurrentQueue<string>? sent = null,
        bool connectorClient = true,
        IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>? loader = null,
        StoredSignInHolds? holds = null,
        Func<DelegatingHandler>? network = null,
        IReadOnlyDictionary<string, string>? urls = null)
    {
        var services = new ServiceCollection();

        db.AddToServices(services);
        services.AddActiveTenantSnapshot();
        services.AddLogging();

        if (connectorClient)
        {
            new NocturneRemoteConnectorInstaller().Install(
                services,
                new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Connectors:NocturneRemote:Enabled"] = "true",
                    })
                    .Build());

            if (sent != null)
            {
                services.AddHttpClient(NocturneRemoteConnectorInstaller.RealtimeHttpClientName)
                    .AddHttpMessageHandler(() => new RecordingHandler(sent));
            }

            if (network != null)
                services.AddHttpClient(NocturneRemoteConnectorInstaller.RealtimeHttpClientName).AddHttpMessageHandler(network);
        }
        else
        {
            services.ConfigureHttpClientDefaults(http =>
                http.AddHttpMessageHandler(() => new RecordingHandler(sent!)));
        }

        services.AddScoped<ITenantAccessor, Nocturne.API.Multitenancy.HttpContextTenantAccessor>();
        services.AddScoped(_ => (holds ?? new StoredSignInHolds()).Open());
        services.AddSingleton<IConnectorSignInNotices>(new RecordingSignInNotices());

        // After the installer, whose own loader reads the tenant's stored configuration.
        if (urls != null)
        {
            services.AddScoped<IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>>(
                provider => new PerTenantConfigLoader(provider.GetRequiredService<ITenantAccessor>(), urls));
        }
        else if (loader != null)
        {
            services.AddScoped(_ => loader);
        }
        else if (config != null)
        {
            services.AddScoped<IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>>(
                _ => new StaticConfigLoader(config));
        }
        else
        {
            // Register a loader that throws — it should never be called for empty tenant lists
            services.AddScoped<IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>>(
                _ => throw new InvalidOperationException("Config loader should not be called when there are no tenants"));
        }

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// A remote Nocturne as far as its data hub, offering <paramref name="transports"/> and adding
    /// each request it receives to <paramref name="seen"/>.
    /// </summary>
    /// <param name="affinity">
    /// When given, the remote answers as behind a load balancer that pins a client by cookie. A
    /// negotiate response sets <c>affinity</c> to this value, and a cookie for another domain, which no
    /// client keeps. Any other request without <c>affinity</c> is refused, and a WebSocket handshake
    /// that carries it sets <c>socket</c>.
    /// </param>
    /// <param name="intercept">
    /// Answers a transport request itself when it returns true, in place of the hub.
    /// </param>
    /// <param name="silent">Which requests are never answered. The negotiation always is.</param>
    private static async Task<WebApplication> StartRemoteAsync(
        ConcurrentQueue<SeenRequest> seen,
        HttpTransportType transports =
            HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
        Action<WebApplication>? routes = null,
        string? affinity = null,
        Func<HttpContext, Task<bool>>? intercept = null,
        Func<SeenRequest, bool>? silent = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        var remote = builder.Build();
        if (intercept is not null)
            remote.UseWebSockets();
        remote.Use((context, next) =>
        {
            var request = new SeenRequest(
                context.Request.Method,
                $"{context.Request.Path}{context.Request.QueryString}",
                context.Request.Headers.Authorization.ToString(),
                context.Request.Headers.UserAgent.ToString(),
                context.Request.Headers.Upgrade.ToString(),
                context.Request.Headers.Accept.ToString(),
                context.Request.Headers.Cookie.ToString());
            seen.Enqueue(request);

            if (silent?.Invoke(request) == true && !context.Request.Path.Value!.EndsWith("/negotiate", StringComparison.Ordinal))
                return NeverAnsweredAsync(context);

            if (intercept is not null && request.Transport is not null)
            {
                return InterceptedAsync(context, next, intercept);
            }

            if (affinity is null)
                return next(context);

            if (context.Request.Path.Value!.EndsWith("/negotiate", StringComparison.Ordinal))
            {
                context.Response.Headers.Append("Set-Cookie", $"affinity={affinity}; path=/");
                context.Response.Headers.Append("Set-Cookie", "elsewhere=1; domain=other.example; path=/");
            }
            else if (!request.Cookie.Contains($"affinity={affinity}", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }
            else if (request.Transport == HttpTransportType.WebSockets)
            {
                context.Response.Headers.Append("Set-Cookie", "socket=opened; path=/");
            }

            return next(context);
        });
        remote.MapHub<RemoteHub>("/hubs/data", options => options.Transports = transports);
        routes?.Invoke(remote);
        await remote.StartAsync();
        return remote;
    }

    private static async Task InterceptedAsync(HttpContext context, RequestDelegate next, Func<HttpContext, Task<bool>> intercept)
    {
        if (!await intercept(context))
            await next(context);
    }

    public sealed class RemoteHub : Hub;

    private sealed record SeenRequest(
        string Method,
        string PathAndQuery,
        string Authorization,
        string UserAgent,
        string Upgrade,
        string Accept,
        string Cookie)
    {
        public string Line => $"{Method} {PathAndQuery}";

        /// <summary>The transport this request opens or polls, or null for a negotiate request or a send.</summary>
        public HttpTransportType? Transport =>
            Method != "GET" ? null
            : Upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase) ? HttpTransportType.WebSockets
            : Accept.Contains("text/event-stream", StringComparison.Ordinal) ? HttpTransportType.ServerSentEvents
            : HttpTransportType.LongPolling;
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

    private sealed class RecordingHandler(ConcurrentQueue<string> sent) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sent.Enqueue($"{request.Method} {request.RequestUri!.PathAndQuery}");
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class FailingConfigLoader(Func<Exception> failure)
        : IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>
    {
        public Task<NocturneRemoteConnectorConfiguration> LoadForTenantAsync(CancellationToken ct)
            => Task.FromException<NocturneRemoteConnectorConfiguration>(failure());
    }

    private sealed class StaticConfigLoader(NocturneRemoteConnectorConfiguration config)
        : IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>
    {
        public Task<NocturneRemoteConnectorConfiguration> LoadForTenantAsync(CancellationToken ct)
            => Task.FromResult(config);
    }

    private sealed class CancellingConfigLoader(
        NocturneRemoteConnectorConfiguration config, CancellationTokenSource cancel)
        : IConnectorConfigurationLoader<NocturneRemoteConnectorConfiguration>
    {
        public Task<NocturneRemoteConnectorConfiguration> LoadForTenantAsync(CancellationToken ct)
        {
            cancel.Cancel();
            return Task.FromResult(config);
        }
    }

    #endregion
}
