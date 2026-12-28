using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Extensions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class RepresentableInstantTests
{
    private const long Earliest = -62_135_596_800_000;
    private const long Latest = 253_402_300_799_999;

    /// <summary>A time in microseconds, sent as if it were in milliseconds.</summary>
    private const long Microseconds = 1_767_268_800_000_000;

    [Theory]
    [InlineData(Earliest, true)]
    [InlineData(Earliest - 1, false)]
    [InlineData(Latest, true)]
    [InlineData(Latest + 1, false)]
    [InlineData(long.MinValue, false)]
    [InlineData(long.MaxValue, false)]
    [InlineData(0, true)]
    public void A_date_holds_the_years_1_to_9999(long mills, bool held)
    {
        RepresentableInstant.Holds(mills).Should().Be(held);
        RepresentableInstant.RefusalOf(mills).Should().Be(held ? null : RepresentableInstant.Message);
        RepresentableInstant.Of(mills).Should().Be(held ? DateTime.UnixEpoch.AddTicks(mills * TimeSpan.TicksPerMillisecond) : null);
        RepresentableInstant.Clamp(mills).Should().Be(held ? mills : mills > 0 ? Latest : Earliest);
    }

    [Theory]
    [InlineData(Microseconds)]
    [InlineData(-Microseconds)]
    public void A_record_with_a_time_no_date_can_hold_is_served_with_the_time_as_sent(long mills)
    {
        var entry = new Entry { Id = "e", Mills = mills, Sgv = 120 };
        var treatment = new Treatment { Id = "t", Date = mills };

        entry.Date.Should().BeNull();
        entry.DateString.Should().BeNullOrEmpty();
        JsonSerializer.SerializeToElement(entry.ToV1Response()).GetProperty("date").GetInt64().Should().Be(mills);
        treatment.Mills.Should().Be(mills);
        treatment.Created_at.Should().BeNull();
        JsonSerializer.SerializeToElement(treatment).GetProperty("date").GetInt64().Should().Be(mills);
    }

    [Theory]
    [InlineData("1e30", long.MaxValue)]
    [InlineData("-1e30", long.MinValue)]
    [InlineData("\"1e30\"", long.MaxValue)]
    [InlineData("99999999999999999999", long.MaxValue)]
    [InlineData("1767268800000", 1_767_268_800_000)]
    [InlineData("\"soon\"", 0)]
    [InlineData("\"NaN\"", 0)]
    public void A_date_too_large_for_a_whole_number_does_not_read_as_none(string date, long mills) =>
        JsonSerializer.Deserialize<Entry>($$"""{"date":{{date}}}""")!.Mills.Should().Be(mills);

    [Fact]
    public void A_meal_with_a_time_no_date_can_hold_is_not_split() =>
        PreBolusSplit.CarbsAt("Meal Bolus", -60, Latest + 1).Should().BeNull();
}
