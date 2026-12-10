using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class StepCountRunningTotalTests
{
    private const int DeviceNumberWithBit2 = 585775070;

    private static StepCount Record(int source, string? type = null, string? syncIdentifier = null) => new()
    {
        Metric = 100,
        Source = source,
        Type = type,
        SyncIdentifier = syncIdentifier,
    };

    [Theory]
    [InlineData("steps-total")]
    [InlineData("Steps-Total")]
    public void An_xdrip_steps_total_record_with_bit_2_is_a_running_total(string type)
    {
        Record(StepCount.PossibleRunningTotalFlag, type).IsPossibleRunningTotal().Should().BeTrue();
        Record(StepCount.PossibleRunningTotalFlag | 1, type).IsPossibleRunningTotal().Should().BeTrue();
    }

    [Fact]
    public void A_record_stored_before_type_existed_is_known_by_its_steps_total_sync_key()
    {
        Record(StepCount.PossibleRunningTotalFlag, syncIdentifier: "steps-total:1780000000123")
            .IsPossibleRunningTotal().Should().BeTrue();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("hr-bpm", null)]
    [InlineData(null, "apple-health:1780000000123")]
    [InlineData(null, "steps-totals:1")]
    public void Bit_2_on_any_other_record_is_a_device_number_and_the_record_counts(string? type, string? syncIdentifier)
    {
        Record(StepCount.PossibleRunningTotalFlag, type, syncIdentifier).IsPossibleRunningTotal().Should().BeFalse();
        Record(DeviceNumberWithBit2, type, syncIdentifier).IsPossibleRunningTotal().Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void An_xdrip_steps_total_record_without_bit_2_counts(int source)
    {
        Record(source, "steps-total", "steps-total:1780000000123").IsPossibleRunningTotal().Should().BeFalse();
    }
}
