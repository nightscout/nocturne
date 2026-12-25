using Nocturne.API.Services.Analytics;
using Nocturne.Core.Models;

namespace Nocturne.API.Tests.Services.Analytics;

public class LocalDayGroupingTests
{
    [Theory]
    [InlineData("UTC", 2024)]
    [InlineData("America/New_York", 2024)]
    [InlineData("Australia/Sydney", 2024)]
    [InlineData("Asia/Kathmandu", 2024)]
    [InlineData("America/New_York", 1883)]
    public void Partition_matches_timezone_dates_throughout_the_year(string timezone, int year)
    {
        var zone = TimeZoneHelper.GetTimeZoneInfoFromId(timezone);
        var grouping = LocalDayGrouping.Create(year, zone);
        grouping.Should().NotBeNull();
        var classify = grouping!.Compile();
        var start = TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, 1, 1), zone);
        var end = TimeZoneInfo.ConvertTimeToUtc(new DateTime(year + 1, 1, 1), zone);
        for (var timestamp = start; timestamp < end; timestamp = timestamp.AddMinutes(15))
        {
            classify(timestamp).Date.Should().Be(TimeZoneInfo.ConvertTimeFromUtc(timestamp, zone).Date);
        }
    }

    [Theory]
    [InlineData("Africa/Casablanca", 2025)]
    [InlineData("America/Grand_Turk", 2017)]
    [InlineData("Europe/Volgograd", 2019)]
    [InlineData("America/New_York", 2024)]
    public void Readings_around_new_year_keep_their_local_day_or_are_not_grouped(string timezone, int year)
    {
        var zone = TimeZoneHelper.GetTimeZoneInfoFromId(timezone);
        var grouping = LocalDayGrouping.Create(new DateTime(year, 12, 1), new DateTime(year + 1, 2, 1), zone);
        if (grouping is null)
            return;

        var classify = grouping.Compile();
        var end = new DateTime(year + 1, 1, 3, 0, 0, 0, DateTimeKind.Utc);
        for (var timestamp = new DateTime(year, 12, 30, 0, 0, 0, DateTimeKind.Utc); timestamp < end; timestamp = timestamp.AddMinutes(5))
            classify(timestamp).Date.Should().Be(TimeZoneInfo.ConvertTimeFromUtc(timestamp, zone).Date);
    }

    [Theory]
    [InlineData("Pacific/Apia", 2011)]
    [InlineData("America/Havana", 2024)]
    public void Midnight_transitions_use_the_existing_timestamp_grouping(string timezone, int year)
    {
        LocalDayGrouping.Create(year, TimeZoneHelper.GetTimeZoneInfoFromId(timezone))
            .Should().BeNull();
    }
}
