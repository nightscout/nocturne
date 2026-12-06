using System.Globalization;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class IsoTimestampTests
{
    [Fact]
    public void A_utc_date_time_is_written_with_milliseconds_and_a_Z()
    {
        IsoTimestamp.Format(new DateTime(2026, 12, 3, 4, 5, 6, 7, DateTimeKind.Utc))
            .Should().Be("2026-12-03T04:05:06.007Z");
    }

    [Fact]
    public void A_local_date_time_is_converted_to_utc()
    {
        var utc = new DateTime(2026, 12, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        IsoTimestamp.Format(utc.ToLocalTime()).Should().Be("2026-12-03T04:05:06.007Z");
    }

    [Fact]
    public void An_unspecified_date_time_is_read_as_utc()
    {
        IsoTimestamp.Format(new DateTime(2026, 12, 3, 4, 5, 6, 7, DateTimeKind.Unspecified))
            .Should().Be("2026-12-03T04:05:06.007Z");
    }

    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void The_text_names_the_instant_its_mills_do(DateTimeKind kind)
    {
        var at = DateTime.SpecifyKind(new DateTime(2026, 7, 3, 4, 5, 6, 7), kind);

        IsoTimestamp.Format(at).Should().Be(IsoTimestamp.FromUnixMilliseconds(at.ToMills()));
    }

    [Fact]
    public void An_offset_is_converted_to_utc()
    {
        IsoTimestamp.Format(new DateTimeOffset(2026, 12, 3, 14, 5, 6, 700, TimeSpan.FromHours(10)))
            .Should().Be("2026-12-03T04:05:06.700Z");
    }

    [Fact]
    public void Unix_milliseconds_are_written_as_their_utc_instant()
    {
        IsoTimestamp.FromUnixMilliseconds(DateTimeOffset.Parse("2026-12-03T04:05:06.789Z").ToUnixTimeMilliseconds())
            .Should().Be("2026-12-03T04:05:06.789Z");
        IsoTimestamp.FromUnixMilliseconds(0).Should().Be("1970-01-01T00:00:00.000Z");
    }

    [Fact]
    public void The_text_does_not_depend_on_the_current_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            IsoTimestamp.Format(new DateTime(2026, 12, 3, 4, 5, 6, DateTimeKind.Utc))
                .Should().Be("2026-12-03T04:05:06.000Z");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
