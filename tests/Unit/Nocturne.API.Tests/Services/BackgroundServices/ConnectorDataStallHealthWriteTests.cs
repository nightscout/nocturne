using Nocturne.API.Services.Connectors;
using Nocturne.API.Tests.Services.Connectors;
using Nocturne.Tests.Shared.Connectors;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.API.Tests.Services.BackgroundServices;

/// <summary>
/// What a successful sync of a CGM connector records as its health: a sync that brings no reading for too long is
/// recorded unhealthy, so the site-trouble notices and support diagnostics that read the stored health see it too.
/// </summary>
public class ConnectorDataStallHealthWriteTests
{
    private const string Source = "stall-test-source";
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 6, 0, 0, TimeSpan.Zero);

    [ConnectorRegistration("StallTest", "stall-test", "STALLTEST", "StallTest", Source,
        displayName: "Stall Test", SensorReadingIntervalSeconds = 300, Manufacturer = null, Relay = false)]
    private sealed class CgmConfig : BaseConnectorConfiguration;

    [ConnectorRegistration("QuietTest", "quiet-test", "QUIETTEST", "QuietTest", "quiet-test-source", Manufacturer = null, Relay = false)]
    private sealed class PlainConfig : BaseConnectorConfiguration;

    private sealed class Poller<TConfig>(TimeProvider time)
        : ConnectorBackgroundService<TConfig>(new ConnectorSyncBudget(), Mock.Of<IJobLedger>(), NullLogger.Instance, time)
        where TConfig : BaseConnectorConfiguration, new()
    {
        protected override Task<SyncResult> PerformSyncAsync(
            IServiceProvider scopeProvider,
            TConfig config,
            CancellationToken cancellationToken,
            ISyncProgressReporter? progressReporter = null) =>
            Task.FromResult(new SyncResult { Success = true });
    }

    private sealed class EnabledLoader<TConfig>(int intervalMinutes) : IConnectorConfigurationLoader<TConfig>
        where TConfig : BaseConnectorConfiguration, new()
    {
        public Task<TConfig> LoadForTenantAsync(CancellationToken ct) =>
            Task.FromResult(new TConfig { Enabled = true, SyncIntervalMinutes = intervalMinutes });
    }

    private sealed record Recorded(
        DateTime? LastSuccessfulSync, string? Message, ConnectorSyncReason? Reason, DateTime? ErrorAt, bool? Healthy)
    {
        public JobOutcome? Outcome { get; init; }
    }

    [Fact]
    public async Task ASuccessfulSyncWithNoReadingForADay_IsRecordedUnhealthy_WithTheLastReadingInTheMessage()
    {
        var recorded = await SyncAsync<CgmConfig>(newestReading: Now.UtcDateTime.AddDays(-1));

        recorded.Healthy.Should().BeFalse();
        recorded.Reason.Should().Be(ConnectorSyncReason.Stalled);
        recorded.ErrorAt.Should().Be(Now.UtcDateTime);
        recorded.LastSuccessfulSync.Should().Be(Now.UtcDateTime, "the fetch itself worked");
        recorded.Message.Should().Contain("Stall Test").And.Contain("2026-12-07 06:00 UTC");
    }

    [Fact]
    public async Task StalledSyncsInARow_EachComeDueAfterTheInterval_NotAfterABackoff()
    {
        var recorded = await SyncAsync<CgmConfig>(
            newestReading: Now.UtcDateTime.AddDays(-1), intervalMinutes: 1, runs: 3);

        recorded.Reason.Should().Be(ConnectorSyncReason.Stalled);
        var due = recorded.Outcome.Should().BeOfType<JobOutcome.Resumed>().Subject.NextDueAt;
        due.Should().BeOnOrBefore(Now.AddMinutes(2), "a stalled sync is a success, so it does not back off");
    }

    [Fact]
    public async Task ASuccessfulSyncWithARecentReading_IsRecordedHealthy()
    {
        var recorded = await SyncAsync<CgmConfig>(newestReading: Now.UtcDateTime.AddMinutes(-6));

        recorded.Healthy.Should().BeTrue();
        recorded.Reason.Should().BeNull();
        recorded.ErrorAt.Should().Be(DateTime.MinValue, "MinValue clears the stored error time");
    }

    [Fact]
    public async Task ANewlyAddedConnectorWithNoReadingYet_IsRecordedHealthy()
    {
        var recorded = await SyncAsync<CgmConfig>(newestReading: null, configuredAt: Now.AddMinutes(-3));

        recorded.Healthy.Should().BeTrue();
    }

    [Fact]
    public async Task AConnectorThatHasStoredNoReadingSinceItWasSetUp_IsRecordedUnhealthyOnceItPassesTheThreshold()
    {
        var recorded = await SyncAsync<CgmConfig>(newestReading: null, configuredAt: Now.AddHours(-13));

        recorded.Healthy.Should().BeFalse();
        recorded.Message.Should().Contain("since the connector was set up");
    }

    [Fact]
    public async Task AConnectorWithNoSensorCadence_IsRecordedHealthyWhateverItsData()
    {
        var recorded = await SyncAsync<PlainConfig>(newestReading: null);

        recorded.Healthy.Should().BeTrue();
    }

    private static async Task<Recorded> SyncAsync<TConfig>(
        DateTime? newestReading, DateTimeOffset? configuredAt = null, int intervalMinutes = 5, int runs = 1)
        where TConfig : BaseConnectorConfiguration, new()
    {
        var connectorName = ConnectorRegistrationAttribute.DeclaredOn(typeof(TConfig)).ConnectorName;
        Recorded? recorded = null;

        var configurations = new Mock<IConnectorConfigurationService>();
        configurations
            .Setup(c => c.GetConfigurationAsync(connectorName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = connectorName,
                IsActive = true,
                LastModified = configuredAt ?? Now.AddDays(-400),
            });
        configurations
            .Setup(c => c.UpdateHealthStateAsync(
                connectorName, It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(),
                It.IsAny<ConnectorSyncReason?>(), It.IsAny<ConnectorFailedRead?>(), It.IsAny<DateTime?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, DateTime? _, DateTime? success, string? message, ConnectorSyncReason? reason,
                ConnectorFailedRead? _, DateTime? errorAt, bool? healthy, CancellationToken _) =>
            {
                if (healthy is not null)
                    recorded = new Recorded(success, message, reason, errorAt, healthy);
            })
            .Returns(Task.CompletedTask);

        var publisher = new Mock<IGlucosePublisher>();
        publisher
            .Setup(p => p.GetLatestSensorGlucoseTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(newestReading);

        await using var services = new ServiceCollection()
            .AddSingleton<IConnectorTokenCache>(new ConnectorTokenCache(TimeProvider.System))
            .AddSingleton(new SourcePace(TimeProvider.System))
            .AddSingleton(configurations.Object)
            .AddSingleton(new StoredSignInHolds().Open())
            .AddSingleton<IConnectorSignInNotices>(new RecordingSignInNotices())
            .AddSingleton(publisher.Object)
            .AddSingleton<IConnectorConfigurationLoader<TConfig>>(new EnabledLoader<TConfig>(intervalMinutes))
            .BuildServiceProvider();

        var time = new FakeTimeProvider(Now);
        var tenant = new TenantContext(Guid.NewGuid(), "stall-tenant", "Stall", true, false);
        var poller = new Poller<TConfig>(time);
        JobOutcome? outcome = null;
        for (var run = 0; run < runs; run++)
            outcome = await poller.RunAsync(new JobRun(tenant, null, 0, services, Now), CancellationToken.None);

        return (recorded ?? throw new InvalidOperationException("The sync recorded no health.")) with { Outcome = outcome };
    }
}
