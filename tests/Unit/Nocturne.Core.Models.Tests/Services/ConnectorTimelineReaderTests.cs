using FluentAssertions;
using Nocturne.Core.Models.Services;
using Xunit;

namespace Nocturne.Core.Models.Tests.Services;

/// <summary>A re-correction from the Unix epoch covers all stored data; one from any later time leaves some as it is.</summary>
[Trait("Category", "Unit")]
public class ConnectorTimelineReaderTests
{
    [Fact]
    public void LeavesDataBefore_IsTheStartOfAReCorrectionThatDoesNotCoverAllStoredData()
    {
        var start = DateTime.UnixEpoch.AddTicks(1);

        new ConnectorTimelineReader("tandem", "Tandem Source", start).LeavesDataBefore.Should().Be(start);
        new ConnectorTimelineReader("myfitnesspal", "MyFitnessPal", DateTime.UnixEpoch).LeavesDataBefore.Should().BeNull();
    }
}
