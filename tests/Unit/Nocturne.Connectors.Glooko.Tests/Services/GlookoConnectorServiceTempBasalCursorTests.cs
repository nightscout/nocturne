using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>An SSV2 pass moves a basal feed's cursor past its records only once their temp basals are stored.</summary>
public class GlookoConnectorServiceTempBasalCursorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_basal_feed_cursor_is_committed_only_when_its_temp_basals_land(bool lands)
    {
        var state = new InMemoryConnectorStateStore();
        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.State).Returns(state);
        publisher.Setup(p => p.Treatments.PublishTempBasalsAsync(
                It.IsAny<IEnumerable<TempBasal>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlySet<string>?>(), It.IsAny<bool>(),
                It.IsAny<Func<string, SourcePosition?>?>(), It.IsAny<bool>()))
            .ReturnsAsync(lands);
        var glooko = new FakeHttpHandler().On(GlookoConstants.TemporaryBasalsPath, FakeHttpHandler.Json(
            """
            {"temporaryBasals":[{"timestamp":"2026-12-03T10:00:00Z","rate":1,"duration":600}],
             "lastPage":true,"lastUpdatedAt":"2026-12-04T00:00:00.000Z","lastGuid":"t1"}
            """));
        var service = new GlookoConnectorService(
            new HttpClient(glooko), new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            NullLogger<GlookoConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(), new StaticGlookoTokenProvider(),
            TimeProvider.System, publisher.Object, endpointPause: TimeSpan.Zero);
        var config = GlookoSyncHarness.Config(false);
        config.UseSsv2Sync = true;

        await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.TempBasals] }, config, CancellationToken.None);

        state.Vendor.ContainsKey(GlookoConstants.Ssv2CursorKey(GlookoConstants.TemporaryBasalsPath, SyncDataType.TempBasals)).Should().Be(lands);
    }
}
