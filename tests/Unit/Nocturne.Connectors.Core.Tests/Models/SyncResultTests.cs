using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Models;

/// <summary>The date a re-import got back to is given only for one that was cut short, whatever ended the run last.</summary>
[Trait("Category", "Unit")]
public class SyncResultTests
{
    private static readonly DateTimeOffset Reached = new(2025, 3, 4, 5, 6, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(ConnectorSyncReason.ReimportCutShort, true)]
    [InlineData(ConnectorSyncReason.RequestRefused, false)]
    [InlineData(null, false)]
    public void UnreadBefore_IsGivenOnlyWithAReimportCutShort(ConnectorSyncReason? reason, bool given)
    {
        var result = new SyncResult { UnreadBefore = Reached, Reason = ConnectorSyncReason.ReimportCutShort };

        result.Reason = reason;

        result.UnreadBefore.Should().Be(given ? Reached : null);
    }
}
