using FluentAssertions;
using Nocturne.Connectors.Tandem.Models;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Models;

public class TandemPositionTests
{
    private static readonly DateTime At = new(2026, 5, 16, 3, 50, 59, DateTimeKind.Utc);

    [Theory]
    [InlineData(0, 448075u, true)]
    [InlineData(1, 0u, true)]
    [InlineData(0, 448074u, false)]
    [InlineData(0, 448073u, false)]
    public void A_position_is_after_another_by_group_then_number(long group, uint number, bool after) =>
        new TandemPosition(group, number, At).IsAfter(new TandemPosition(0, 448074, At)).Should().Be(after);

    [Fact]
    public void Any_position_is_after_none() =>
        new TandemPosition(0, 0, At).IsAfter(null).Should().BeTrue();
}
