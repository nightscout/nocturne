using FluentAssertions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Configurations;

public class GlookoConnectorConfigurationTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 3, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void AlwaysReadsTheTimelineFromAFullWalk(double offset)
    {
        new GlookoConnectorConfiguration { TimezoneOffset = offset }.TimelineReadFrom(Now)
            .Should().Be(GlookoConnectorService.FullWalkStart(Now));
    }
}
