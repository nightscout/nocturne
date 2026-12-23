using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Models;
using Nocturne.API.Services.Connectors;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// A CGM connector whose fetches succeed but bring no readings has stopped delivering glucose. Dexcom Share answers
/// an account that shares nothing with an empty list, which the sync records as a success, so the connector stayed
/// "Healthy" for a month while no reading arrived. Share serves only the last day, so a stall has to show while the
/// missing readings can still be fetched once the person fixes it.
/// </summary>
public class ConnectorDataStallTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 6, 0, 0, DateTimeKind.Utc);

    /// <summary>Long before any reading in these tests, so the clock starts at the reading.</summary>
    private static readonly DateTimeOffset SetUpLongAgo = new(Now.AddDays(-400), TimeSpan.Zero);

    [Fact]
    public async Task ACgmConnectorThatSyncsButHasStoredNoReadingForAMonth_IsStalled()
    {
        var status = await StatusOf("dexcom", lastReading: Now.AddDays(-32));

        status.IsHealthy.Should().BeFalse();
        status.State.Should().Be("Stalled");
    }

    [Fact]
    public async Task ACgmConnectorThatSyncsButHasStoredNoReadingForHalfShareDay_IsStalled()
    {
        var status = await StatusOf("dexcom", lastReading: Now.AddHours(-13));

        status.IsHealthy.Should().BeFalse();
        status.State.Should().Be("Stalled");
    }

    /// <summary>A sensor warm-up or a phone out of range overnight is not a stall.</summary>
    [Fact]
    public async Task ACgmConnectorWhoseLastReadingIsAFewHoursOld_IsStillHealthy()
    {
        var status = await StatusOf("dexcom", lastReading: Now.AddHours(-3));

        status.IsHealthy.Should().BeTrue();
        status.State.Should().Be("Running");
    }

    [Fact]
    public async Task ANewlyAddedConnectorWithNoReadingYet_IsHealthyWhileItIsInsideTheThreshold()
    {
        var status = await StatusOf("dexcom", lastReading: null, configuredAt: new DateTimeOffset(Now.AddHours(-2), TimeSpan.Zero));

        status.IsHealthy.Should().BeTrue();
        status.State.Should().Be("Running");
    }

    [Fact]
    public async Task AConnectorThatHasStoredNoReadingSinceItWasSetUpADayAgo_IsStalled()
    {
        var status = await StatusOf("dexcom", lastReading: null, configuredAt: new DateTimeOffset(Now.AddDays(-1), TimeSpan.Zero));

        status.IsHealthy.Should().BeFalse();
        status.State.Should().Be("Stalled");
    }

    [Fact]
    public async Task ANewlyAddedConnectorThatHasNotSyncedYet_IsConfiguredNotStalled()
    {
        var status = await StatusOf(
            "dexcom", lastReading: null, configuredAt: new DateTimeOffset(Now.AddDays(-1), TimeSpan.Zero), hasSynced: false);

        status.State.Should().Be("Configured");
    }

    /// <summary>New credentials or turning the connector back on give it the whole threshold to bring a reading.</summary>
    [Fact]
    public async Task AConnectorChangedAnHourAgo_IsNotStalledByAReadingFromBeforeTheChange()
    {
        var status = await StatusOf("dexcom", lastReading: Now.AddDays(-32), configuredAt: new DateTimeOffset(Now.AddHours(-1), TimeSpan.Zero));

        status.IsHealthy.Should().BeTrue();
        status.State.Should().Be("Running");
    }

    /// <summary>A sync that fails names its reason, which is worth more than the stall it causes.</summary>
    [Fact]
    public async Task AFailedSyncStaysAnError_EvenWhenTheConnectorIsAlsoStalled()
    {
        var status = await StatusOf(
            "dexcom", lastReading: Now.AddDays(-32), lastSuccessfulSync: Now.AddHours(-1),
            health: c =>
            {
                c.IsHealthy = false;
                c.LastErrorAt = Now.AddMinutes(-2);
                c.LastErrorMessage = "Dexcom did not accept this sign-in";
                c.LastErrorReason = ConnectorSyncReason.SignInFailed;
            });

        status.State.Should().Be("Error");
        status.StateReason.Should().Be(ConnectorSyncReason.SignInFailed);
    }

    /// <summary>
    /// The poller records a stall with its error time equal to the sync that found it. When a reading has arrived
    /// since, the stored stall is out of date and the reading wins.
    /// </summary>
    [Fact]
    public async Task AStoredStallIsNotAnError_AndClearsOnceAReadingArrives()
    {
        var syncedAt = Now.AddMinutes(-5);
        var status = await StatusOf(
            "dexcom", lastReading: Now.AddMinutes(-1), lastSuccessfulSync: syncedAt,
            health: c =>
            {
                c.IsHealthy = false;
                c.LastErrorAt = syncedAt;
                c.LastErrorMessage = "The sync works, but Dexcom has sent no new readings";
            });

        status.IsHealthy.Should().BeTrue();
        status.State.Should().Be("Running");
    }

    [Fact]
    public async Task AConnectorWithNoSensorCadence_IsNeverStalled()
    {
        var status = await StatusOf("glooko", lastReading: Now.AddDays(-32));

        status.IsHealthy.Should().BeTrue();
        status.State.Should().Be("Running");
    }

    [ConnectorRegistration("ShortReach", "short-reach", "SHORTREACH", "ShortReach", "short-reach-source",
        HistoryReachUnit = HistoryReachUnit.Hours, HistoryReachAmount = 8, SensorReadingIntervalSeconds = 300, Manufacturer = null, Relay = false)]
    private sealed class ShortReachCgm;

    [ConnectorRegistration("WholeHistory", "whole-history", "WHOLEHISTORY", "WholeHistory", "whole-history-source",
        SensorReadingIntervalSeconds = 60, Manufacturer = null, Relay = false)]
    private sealed class WholeHistoryCgm;

    [ConnectorRegistration("NoCadence", "no-cadence", "NOCADENCE", "NoCadence", "no-cadence-source", Manufacturer = null, Relay = false)]
    private sealed class NoCadence;

    [Fact]
    public void TheThresholdIsTwelveHours_ForDexcomShareAndForASourceThatServesItsWholeHistory()
    {
        ConnectorDataStall.ThresholdFor(ConnectorMetadataService.GetRegistrationByConnectorId("dexcom"), Now)
            .Should().Be(TimeSpan.FromHours(12));
        ConnectorDataStall.ThresholdFor(RegistrationOf<WholeHistoryCgm>(), Now)
            .Should().Be(TimeSpan.FromHours(12));
    }

    /// <summary>Half the reach leaves the other half to fix the source and still fetch every missed reading.</summary>
    [Fact]
    public void TheThresholdIsHalfTheHistoryReach_WhenThatIsShorter()
    {
        ConnectorDataStall.ThresholdFor(RegistrationOf<ShortReachCgm>(), Now).Should().Be(TimeSpan.FromHours(4));
    }

    [Fact]
    public void AConnectorWithNoSensorCadence_HasNoThreshold()
    {
        ConnectorDataStall.ThresholdFor(RegistrationOf<NoCadence>(), Now).Should().BeNull();
        ConnectorDataStall.IsStalled(RegistrationOf<NoCadence>(), null, DateTimeOffset.MinValue, Now).Should().BeFalse();
    }

    private static ConnectorRegistrationAttribute RegistrationOf<T>() => ConnectorRegistrationAttribute.DeclaredOn(typeof(T));

    private static async Task<ConnectorStatusDto> StatusOf(
        string connectorId,
        DateTime? lastReading,
        DateTimeOffset? configuredAt = null,
        DateTime? lastSuccessfulSync = null,
        bool hasSynced = true,
        Action<ConnectorConfigurationResponse>? health = null)
    {
        var syncedAt = hasSynced ? lastSuccessfulSync ?? Now.AddMinutes(-2) : (DateTime?)null;

        var dataSources = new Mock<IDataSourceService>();
        dataSources
            .Setup(s => s.GetDataSourceStatsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<string> asked, CancellationToken _) => asked.ToDictionary(
                dataSource => dataSource,
                dataSource => new DataSourceStats(
                    dataSource, lastReading is null ? 0 : 57_000, 0, lastReading, lastReading?.AddDays(-200),
                    0, 0, null, null, 0, 0, null, null, [], [])));

        var connectorConfig = new Mock<IConnectorConfigurationService>();
        connectorConfig
            .Setup(s => s.GetAllConnectorStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        connectorConfig
            .Setup(s => s.GetConfigurationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, CancellationToken _) =>
            {
                if (!name.Equals(connectorId, StringComparison.OrdinalIgnoreCase))
                    return null;

                var response = new ConnectorConfigurationResponse
                {
                    ConnectorName = name,
                    IsActive = true,
                    LastModified = configuredAt ?? SetUpLongAgo,
                    LastSyncAttempt = syncedAt,
                    LastSuccessfulSync = syncedAt,
                    IsHealthy = true,
                };
                health?.Invoke(response);
                return response;
            });

        var service = new ConnectorHealthService(
            new ConfigurationBuilder().Build(),
            dataSources.Object,
            connectorConfig.Object,
            [],
            Mock.Of<ITenantAccessor>(),
            NullLogger<ConnectorHealthService>.Instance,
            new FakeTimeProvider(new DateTimeOffset(Now)));

        var statuses = await service.GetConnectorStatusesAsync();
        return statuses.Single(s => s.Id.Equals(connectorId, StringComparison.OrdinalIgnoreCase));
    }
}
