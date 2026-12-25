using FluentAssertions;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Core.Models.Tests.Connectors;

[Trait("Category", "Unit")]
public class ConnectorSourceEndsTests
{
    private static readonly DateTimeOffset LastDay = new(2026, 12, 31, 23, 59, 59, TimeSpan.Zero);
    private static readonly DateTimeOffset NewYear = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly ConnectorSyncReason[] NotTried =
    [
        ConnectorSyncReason.TurnedOff, ConnectorSyncReason.NotSetUp, ConnectorSyncReason.ConnectorUnavailable,
        ConnectorSyncReason.AlreadyRunning, ConnectorSyncReason.InvalidRange,
    ];

    [Fact]
    public void From_1_January_every_failed_mylife_sync_can_come_from_the_end_of_mylife_Cloud()
    {
        foreach (var reason in Enum.GetValues<ConnectorSyncReason>().Except(NotTried))
        {
            ConnectorSourceEnds.Behind("mylife", reason, LastDay).Should().BeNull($"{reason} is before the end");
            ConnectorSourceEnds.Behind("mylife", reason, NewYear).Should().Be(ConnectorSourceEnd.MyLifeCloud, $"{reason} is a failure");
        }

        ConnectorSourceEnds.Behind("MyLife", null, NewYear).Should().Be(ConnectorSourceEnd.MyLifeCloud);
    }

    [Fact]
    public void A_sync_that_Nocturne_did_not_try_does_not_name_the_end()
    {
        foreach (var reason in NotTried)
            ConnectorSourceEnds.Behind("mylife", reason, NewYear).Should().BeNull(reason.ToString());
    }

    [Theory]
    [InlineData("glooko")]
    [InlineData("libre")]
    public void Another_connector_has_no_end(string connector)
    {
        ConnectorSourceEnds.Behind(connector, ConnectorSyncReason.SignInFailed, NewYear).Should().BeNull();
    }
}
