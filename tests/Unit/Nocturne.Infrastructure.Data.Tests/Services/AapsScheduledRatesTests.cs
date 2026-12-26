using Nocturne.Infrastructure.Data.Services;
using Report = Nocturne.Infrastructure.Data.Services.AapsScheduledRates.Report;

namespace Nocturne.Infrastructure.Data.Tests.Services;

/// <summary>Which pump status gives a temp basal its scheduled rate (<see cref="AapsScheduledRates.RateFor"/>).</summary>
[Trait("Category", "Unit")]
public class AapsScheduledRatesTests
{
    private const string Phone = "openaps://phone";
    private static readonly DateTime Start = new(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);

    private static (string? Device, Report Report) Status(double seconds, double? rate, string? device = Phone, bool fromAaps = true) =>
        (device, new Report(Start.AddSeconds(seconds), rate, fromAaps));

    [Theory]
    [InlineData(300, 0.8)]
    [InlineData(-300, 0.8)]
    [InlineData(300.001, null)]
    [InlineData(-300.001, null)]
    public void A_status_counts_up_to_5_minutes_from_the_start(double seconds, double? expected)
    {
        AapsScheduledRates.RateFor(Phone, Start, [Status(seconds, 0.8)]).Should().Be(expected);
    }

    [Fact]
    public void The_nearest_status_gives_the_rate_on_either_side_of_the_start()
    {
        AapsScheduledRates.RateFor(Phone, Start, [Status(-120, 0.6), Status(60, 0.8), Status(180, 1.0)]).Should().Be(0.8);
        AapsScheduledRates.RateFor(Phone, Start, [Status(120, 1.0), Status(-60, 0.8), Status(-180, 0.6)]).Should().Be(0.8);
    }

    [Fact]
    public void Of_two_equally_near_the_later_one_gives_the_rate()
    {
        AapsScheduledRates.RateFor(Phone, Start, [Status(-60, 0.6), Status(60, 0.8)]).Should().Be(0.8);
        AapsScheduledRates.RateFor(Phone, Start, [Status(60, 0.8), Status(-60, 0.6)]).Should().Be(0.8);
    }

    [Fact]
    public void A_status_that_knows_no_rate_leaves_it_to_the_next_nearest()
    {
        AapsScheduledRates.RateFor(Phone, Start, [Status(10, null), Status(120, 0.8)]).Should().Be(0.8);
        AapsScheduledRates.RateFor(Phone, Start, [Status(10, null)]).Should().BeNull();
    }

    [Fact]
    public void A_status_of_its_own_device_counts_before_a_nearer_one_of_another()
    {
        AapsScheduledRates.RateFor(Phone, Start, [Status(10, 0.6, "openaps://other"), Status(200, 0.8)]).Should().Be(0.8);
        AapsScheduledRates.RateFor(Phone, Start, [Status(10, 0.6, "openaps://other"), Status(200, null)])
            .Should().BeNull("its own pump does not know the rate, and the other one is not its pump");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("openaps://AndroidAPS")]
    public void A_temp_basal_with_no_status_of_its_own_takes_the_rate_of_the_one_device_there(string? device)
    {
        AapsScheduledRates.RateFor(device, Start, [Status(10, 0.8), Status(20, 0.9)]).Should().Be(0.8);
        AapsScheduledRates.RateFor(device, Start, [Status(10, 0.8), Status(20, 0.8, "openaps://other")]).Should().BeNull();
        AapsScheduledRates.RateFor(device, Start, [Status(10, 0.8), Status(20, null, "openaps://other")]).Should().BeNull();
    }

    [Fact]
    public void A_status_that_is_not_of_aaps_counts_only_for_the_temp_basals_of_its_own_device()
    {
        AapsScheduledRates.RateFor("openaps://rig", Start, [Status(10, null, "openaps://rig", fromAaps: false), Status(20, 0.8)])
            .Should().BeNull("the temp basal is the rig's, not the phone's");
        AapsScheduledRates.RateFor(null, Start, [Status(10, null, "carelink", fromAaps: false), Status(20, 0.8)]).Should().Be(0.8);
    }

    [Fact]
    public void Another_device_past_the_5_minutes_does_not_make_two()
    {
        AapsScheduledRates.RateFor(null, Start, [Status(10, 0.8), Status(301, 0.6, "openaps://other")]).Should().Be(0.8);
    }
}
