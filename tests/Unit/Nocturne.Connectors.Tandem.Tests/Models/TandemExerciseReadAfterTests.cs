using FluentAssertions;
using Nocturne.Connectors.Tandem.Models;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Models;

public class TandemExerciseReadAfterTests
{
    private static readonly DateTime Start = new(2026, 5, 16, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1, "tandem_usermode_1010", true)]
    [InlineData(0, "tandem_usermode_1030", true)]
    [InlineData(0, "tandem_usermode_1020", false)]
    [InlineData(-1, "tandem_usermode_1030", false)]
    public void An_exercise_is_read_after_another_by_its_start_and_then_by_its_id(int daysLater, string id, bool after) =>
        new TandemExerciseReadAfter(Start, "tandem_usermode_1020").Precedes(Start.AddDays(daysLater), id).Should().Be(after);
}
