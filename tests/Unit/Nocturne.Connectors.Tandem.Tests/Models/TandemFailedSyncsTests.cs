using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.Connectors.Tandem.Models;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Models;

public class TandemFailedSyncsTests
{
    private static readonly DateTime First = new(2026, 3, 29, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 3, 30, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_failed_sync_of_the_same_window_counts_on_and_keeps_when_the_first_failed() =>
        TandemFailedSyncs.After(new TandemFailedSyncs("2026-03-29", 2, First), "2026-03-29", Now)
            .Should().Be(new TandemFailedSyncs("2026-03-29", 3, First));

    [Fact]
    public void A_failed_sync_of_another_window_counts_from_one_now() =>
        TandemFailedSyncs.After(new TandemFailedSyncs("2026-03-01", TandemFailedSyncs.Limit - 1, First), "2026-03-29", Now)
            .Should().Be(new TandemFailedSyncs("2026-03-29", 1, Now));

    [Fact]
    public void A_first_failed_sync_counts_one_now() =>
        TandemFailedSyncs.After(null, "2026-03-29", Now).Should().Be(new TandemFailedSyncs("2026-03-29", 1, Now));

    [Fact]
    public void A_count_stored_with_no_first_failure_starts_its_span_at_the_next_failure() =>
        TandemFailedSyncs.After(new TandemFailedSyncs("2026-03-29", 2), "2026-03-29", Now)
            .Should().Be(new TandemFailedSyncs("2026-03-29", 3, Now));

    [Theory]
    [InlineData(4, 25, false)]
    [InlineData(5, 25, true)]
    [InlineData(6, 25, true)]
    [InlineData(5, 24, true)]
    [InlineData(5, 23, false)]
    [InlineData(50, 1, false)]
    public void The_read_gives_a_window_up_from_the_fifth_failed_sync_in_a_row_a_day_after_the_first(
        int count, int hours, bool givesUp) =>
        new TandemFailedSyncs("2026-03-29", count, First).GivesUpAt(First.AddHours(hours)).Should().Be(givesUp);

    [Fact]
    public void A_count_with_no_first_failure_is_not_given_up() =>
        new TandemFailedSyncs("2026-03-29", TandemFailedSyncs.Limit).GivesUpAt(Now).Should().BeFalse();

    [Fact]
    public void A_count_is_stored_as_its_window_count_and_first_failure() =>
        JsonSerializer.SerializeToNode(new TandemFailedSyncs("tandem_usermode_1100", 2, First))!.ToJsonString()
            .Should().Be("""{"Id":"tandem_usermode_1100","Count":2,"FirstAt":"2026-03-29T08:00:00Z"}""");

    [Fact]
    public void A_read_again_state_stored_with_a_failed_exercise_and_no_first_failure_loads_its_count()
    {
        var stored = JsonNode.Parse(
            """{"Done":false,"After":null,"On":null,"Failed":{"Id":"tandem_usermode_1100","Count":2}}""")!;

        stored.Deserialize<TandemExerciseReadAgain>()!.Failed
            .Should().Be(new TandemFailedSyncs("tandem_usermode_1100", 2));
    }
}
