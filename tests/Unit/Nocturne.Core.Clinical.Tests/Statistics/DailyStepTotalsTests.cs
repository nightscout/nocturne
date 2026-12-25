using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class DailyStepTotalsTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static StepCount Record(string utc, string? source = "HealthAutoExport", int steps = 9_000, string? device = "Apple Health") =>
        new()
        {
            Mills = DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds(),
            Metric = steps,
            DataSource = source,
            Device = device,
        };

    private static bool[] DayTotals(params StepCount[] records)
    {
        var totals = DailyStepTotals.Of(records, Berlin);
        return [.. records.Select(totals.Contains)];
    }

    [Fact]
    public void A_lone_record_at_local_midnight_is_a_day_total_on_each_side_of_a_clock_change()
    {
        DayTotals(
            Record("2026-10-23T22:00:00Z"),
            Record("2026-10-24T22:00:00Z"),
            Record("2026-10-25T23:00:00Z"),
            Record("2026-10-26T23:00:00Z")).Should().Equal(true, true, true, true);
    }

    [Theory]
    [InlineData("2026-11-10T00:00:00Z", "midnight in UTC is 01:00 for the patient")]
    [InlineData("2026-11-10T22:59:59Z", "it is the last second of the day before")]
    [InlineData("2026-11-10T23:00:01Z", "it is after midnight")]
    [InlineData("2026-11-10T11:00:00Z", "it is noon")]
    public void A_lone_record_at_another_time_is_not(string utc, string because) =>
        DayTotals(Record(utc)).Should().Equal([false], because);

    [Fact]
    public void A_midnight_record_of_a_source_that_sends_more_that_day_is_not()
    {
        DayTotals(
            Record("2026-11-09T23:00:00Z", steps: 40),
            Record("2026-11-10T07:00:00Z", steps: 0),
            Record("2026-11-10T23:00:00Z")).Should().Equal(false, false, true);
    }

    [Fact]
    public void A_total_that_is_sent_again_is_a_day_total_each_time()
    {
        DayTotals(
            Record("2026-11-09T23:00:00Z", steps: 4_000),
            Record("2026-11-09T23:00:00Z", steps: 9_000)).Should().Equal(true, true);
    }

    [Fact]
    public void Apps_read_through_one_connector_are_told_apart_by_their_device()
    {
        DayTotals(
            Record("2026-11-09T23:00:00Z", source: DataSources.NightscoutConnector),
            Record("2026-11-10T07:00:00Z", source: DataSources.NightscoutConnector, device: "xDrip"),
            Record("2026-11-10T11:30:00Z", source: DataSources.NightscoutConnector, device: DataSources.GlookoConnector))
            .Should().Equal(true, false, true);
    }

    [Fact]
    public void Two_devices_of_one_app_are_one_source()
    {
        DayTotals(
            Record("2026-11-09T23:00:00Z", steps: 40, device: "phone"),
            Record("2026-11-10T07:00:00Z", steps: 700, device: "watch")).Should().Equal(false, false);
    }

    [Fact]
    public void Another_source_that_day_does_not_change_what_a_record_is()
    {
        DayTotals(
            Record("2026-11-09T23:00:00Z"),
            Record("2026-11-10T07:00:00Z", source: DataSources.GoogleHealthConnector)).Should().Equal(true, false);
    }

    [Fact]
    public void Records_with_no_data_source_are_told_apart_by_their_device()
    {
        DayTotals(
            Record("2026-11-09T23:00:00Z", source: null, device: "a"),
            Record("2026-11-10T07:00:00Z", source: null, device: "b"),
            Record("2026-11-10T23:00:00Z", source: "", device: "b"),
            Record("2026-11-11T07:00:00Z", source: null, device: "b")).Should().Equal(true, false, false, false);
    }

    [Fact]
    public void Oura_and_Glooko_send_day_totals_at_any_time_and_beside_each_other()
    {
        DayTotals(
            Record("2026-11-10T03:00:00Z", source: DataSources.OuraConnector, device: "Oura"),
            Record("2026-11-10T11:30:00Z", source: DataSources.GlookoConnector, device: null),
            Record("2026-11-10T15:00:00Z", source: null, device: DataSources.GlookoConnector)).Should().Equal(true, true, true);
    }

    [Fact]
    public void Two_equal_records_are_told_apart()
    {
        var total = Record("2026-11-09T23:00:00Z");

        DailyStepTotals.Of([total], Berlin).Contains(Record("2026-11-09T23:00:00Z")).Should().BeFalse();
    }
}
