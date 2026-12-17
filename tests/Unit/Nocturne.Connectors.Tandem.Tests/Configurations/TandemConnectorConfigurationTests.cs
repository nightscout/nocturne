using FluentAssertions;
using Nocturne.Connectors.Core.Constants;
using Nocturne.Connectors.Tandem.Configurations;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Configurations;

public class TandemConnectorConfigurationTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void WithNeitherZoneNorOffset_ReadsTheTimelineFromTheFirstSyncStart()
    {
        new TandemConnectorConfiguration().TimelineReadFrom(Now)
            .Should().Be(ConnectorRunLimits.InitialSyncFloor(Now));
    }

    [Fact]
    public void WithAnUnknownZoneAndNoOffset_ReadsTheTimeline()
    {
        new TandemConnectorConfiguration { TimeZoneId = "Not/AZone" }.TimelineReadFrom(Now)
            .Should().NotBeNull();
    }

    [Fact]
    public void WithAZone_DoesNotReadTheTimeline()
    {
        new TandemConnectorConfiguration { TimeZoneId = "Australia/Sydney" }.TimelineReadFrom(Now)
            .Should().BeNull();
    }

    [Fact]
    public void WithAnOffset_DoesNotReadTheTimeline()
    {
        new TandemConnectorConfiguration { TimezoneOffset = 10 }.TimelineReadFrom(Now)
            .Should().BeNull();
    }
}
