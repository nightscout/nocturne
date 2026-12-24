using System.Text.Json;
using System.Text.Json.Nodes;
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

    [Theory]
    [InlineData(-1, -1)]
    [InlineData(1, 0)]
    public void A_position_held_before_a_window_is_never_after_the_start_of_it(int daysAfterStart, int heldAfterStart) =>
        TandemPosition.HeldAt(new TandemPosition(0, 1, At.AddDays(daysAfterStart)), At, null)
            .Should().Be(new TandemPosition(0, 1, At.AddDays(heldAfterStart)));

    private static readonly TandemRunningExercise Running = new("tandem_usermode_1100", At);

    [Fact]
    public void Positions_are_equal_when_every_part_is_and_a_missing_list_is_an_empty_one()
    {
        new TandemPosition(0, 1, At, [Running]).Should().Be(new TandemPosition(0, 1, At, [Running]));
        new TandemPosition(0, 1, At).Should().Be(new TandemPosition(0, 1, At, []));
    }

    [Fact]
    public void Positions_differing_in_any_part_are_not_equal()
    {
        var position = new TandemPosition(0, 1, At, [Running]);

        position.Equals(new TandemPosition(1, 1, At, [Running])).Should().BeFalse();
        position.Equals(new TandemPosition(0, 2, At, [Running])).Should().BeFalse();
        position.Equals(new TandemPosition(0, 1, At.AddSeconds(1), [Running])).Should().BeFalse();
        position.Equals(new TandemPosition(0, 1, At)).Should().BeFalse();
        position.Equals(new TandemPosition(0, 1, At, [Running, Running])).Should().BeFalse();
        position.Equals(position with { Unanswered = new TandemFailedSyncs("2026-03-29", 1) }).Should().BeFalse();
        position.Equals(position with { NotBefore = At }).Should().BeFalse();
        position.Equals(null).Should().BeFalse();
    }

    [Fact]
    public void A_position_stored_with_no_count_and_no_floor_loads_with_neither() =>
        JsonNode.Parse("""{"SequenceGroup":0,"SequenceNumber":1,"At":"2026-05-16T03:50:59Z"}""")!
            .Deserialize<TandemPosition>().Should().Be(new TandemPosition(0, 1, At));

    [Fact]
    public void A_position_stored_with_a_count_and_no_first_failure_loads_the_count() =>
        JsonNode.Parse("""{"SequenceGroup":0,"SequenceNumber":1,"At":"2026-05-16T03:50:59Z","Unanswered":{"Id":"2026-03-29","Count":2}}""")!
            .Deserialize<TandemPosition>().Should().Be(new TandemPosition(0, 1, At, Unanswered: new TandemFailedSyncs("2026-03-29", 2)));
}
