namespace Nocturne.Infrastructure.Data.Tests;

public class StampGroupsTests
{
    private static readonly DateTime At = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Groups_of_the_group_size_take_successive_milliseconds()
    {
        var size = NocturneDbContext.SystemTimestampGroupSize;

        var groups = NocturneDbContext.StampGroups(Enumerable.Range(0, 2 * size + 5), At).ToList();

        groups.Select(g => g.Items.Length).Should().Equal(size, size, 5);
        groups.Select(g => g.Stamp).Should().Equal(At, At.AddMilliseconds(1), At.AddMilliseconds(2));
    }

    [Fact]
    public void A_later_part_of_a_write_continues_from_the_group_it_is_given()
    {
        var groups = NocturneDbContext.StampGroups([1, 2, 3], At, firstGroup: 3).ToList();

        groups.Should().ContainSingle().Which.Stamp.Should().Be(At.AddMilliseconds(3));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(999, 0)]
    [InlineData(1000, 1)]
    [InlineData(2500, 2)]
    public void A_row_takes_the_millisecond_of_its_group(int index, int milliseconds) =>
        NocturneDbContext.StampAt(At, index).Should().Be(At.AddMilliseconds(milliseconds));
}
