using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Reports;

/// <summary>The glucose rate of change of the <c>current_status</c> dataset.</summary>
[Trait("Category", "Unit")]
public class CurrentStatusGlucoseRateTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private static SensorGlucose Reading(int minutesAgo, double mgdl, double? trendRate = null) => new()
    {
        Id = Guid.CreateVersion7(),
        Timestamp = Now.UtcDateTime.AddMinutes(-minutesAgo),
        Mgdl = mgdl,
        DataSource = "demo",
        TrendRate = trendRate,
    };

    [Fact]
    public async Task The_rate_is_the_climb_since_the_reading_before_it_in_mg_dl_per_minute()
    {
        var output = await RunAsync(Reading(0, 215), previous: Reading(5, 200));

        output.Rows.Single()[CurrentStatusDataset.GlucoseRate].Should().Be(3d);
        output.Facts.Should().Contain(f => f.Label == "Glucose rate" && f.Value == "3" && f.Unit == "mg/dL/min");
        output.Summary.Should().Contain("Glucose rate of change: 3 mg/dL per minute.");
    }

    [Fact]
    public async Task A_fall_is_a_negative_rate_rounded_to_hundredths()
    {
        var output = await RunAsync(Reading(0, 199), previous: Reading(3, 200));

        output.Rows.Single()[CurrentStatusDataset.GlucoseRate].Should().Be(-0.33);
    }

    [Fact]
    public async Task A_rate_the_device_stored_is_used_as_it_is()
    {
        var output = await RunAsync(Reading(0, 215, trendRate: 1.5), previous: Reading(5, 200));

        output.Rows.Single()[CurrentStatusDataset.GlucoseRate].Should().Be(1.5);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2.5)]
    public async Task A_reading_older_than_the_longest_gap_has_no_rate_even_one_the_device_stored(double? stored)
    {
        var output = await RunAsync(Reading(20, 215, trendRate: stored), previous: Reading(25, 200));

        output.Rows.Single()[CurrentStatusDataset.GlucoseRate].Should().BeNull("the rate is of now, not of a sensor that stopped");
        output.Facts.Should().NotContain(f => f.Label == "Glucose rate");
    }

    [Fact]
    public async Task A_reading_exactly_the_longest_gap_old_keeps_its_rate()
    {
        var output = await RunAsync(Reading(15, 215, trendRate: 2.5), previous: null);

        output.Rows.Single()[CurrentStatusDataset.GlucoseRate].Should().Be(2.5);
    }

    [Fact]
    public async Task A_reader_in_mmol_is_given_the_rate_in_mmol()
    {
        var output = await RunAsync(Reading(0, 215), previous: Reading(5, 200), useMmol: true);

        output.Rows.Single()[CurrentStatusDataset.GlucoseRate].Should().Be(0.17);
        output.Summary.Should().Contain("Glucose rate of change: 0.17 mmol/L per minute.");
        output.Facts.Should().Contain(f => f.Label == "Glucose rate" && f.Value == "0.17" && f.Unit == "mmol/L/min");
    }

    [Fact]
    public async Task A_reading_with_no_reading_before_it_has_no_rate_and_the_row_still_holds_the_field()
    {
        var output = await RunAsync(Reading(0, 215), previous: null);

        output.Rows.Single().Should().ContainKey(CurrentStatusDataset.GlucoseRate).WhoseValue.Should().BeNull();
        output.Facts.Should().NotContain(f => f.Label == "Glucose rate");
        output.Summary.Should().NotContain("Glucose rate");
    }

    [Fact]
    public async Task With_no_reading_there_is_no_rate_and_nothing_is_asked_of_the_stream()
    {
        var output = await RunAsync(latest: null, previous: null);

        output.Rows.Single()[CurrentStatusDataset.GlucoseRate].Should().BeNull();
        output.Facts.Should().NotContain(f => f.Label == "Glucose rate");
    }

    [Fact]
    public void The_rate_is_a_live_flag_fact_in_the_glucose_rate_unit_under_glucose_read()
    {
        var field = new CurrentStatusDataset().Fields.Single(f => f.Name == CurrentStatusDataset.GlucoseRate);

        (field.Unit, field.Scope, field.FlagFact?.Kind).Should().Be((ReportField.GlucoseRateUnit, null, ReportFlagFactKind.Live));
        field.ResolveUnit(useMmol: true).Unit.Should().Be("mmol/L/min");
        field.ResolveUnit(useMmol: false).Unit.Should().Be("mg/dL/min");
        field.Label.Should().NotBeNullOrWhiteSpace("the rule editor lists the fact by it");
        field.Description.Should().NotBeNullOrWhiteSpace("the rule editor explains the fact with it");
    }

    [Fact]
    public void A_live_row_takes_the_rate_the_overview_derived()
    {
        var live = new FlagLiveReads(Reading(0, 215), null, null, null, 2.5m);
        var facts = new CurrentStatusDataset().Fields.Where(f => f.Name == CurrentStatusDataset.GlucoseRate).ToList();

        var row = new CurrentStatusDataset().LiveRowOf(live, facts, Now.AddHours(-24), Now, new ReportReadLog());

        row![CurrentStatusDataset.GlucoseRate].Should().Be(2.5);
    }

    [Fact]
    public async Task While_the_primary_cgm_sends_the_row_is_of_its_reading()
    {
        var output = await RunAsync(Reading(0, 215, trendRate: 1), previous: null, primary: Reading(6, 66, trendRate: -2));

        output.Rows.Single()[CurrentStatusDataset.GlucoseRate].Should().Be(-2);
    }

    internal static async Task<ReportDatasetOutput> RunAsync(
        SensorGlucose? latest, SensorGlucose? previous, bool useMmol = false, SensorGlucose? primary = null)
    {
        var canonical = new Mock<ICanonicalGlucoseService>();
        canonical.Setup(c => c.GetLatestUsableAsync(
            It.IsAny<DateTime>(), DeviceClockSkew.LatestCredible(Now.UtcDateTime), It.IsAny<CancellationToken>())).ReturnsAsync(latest);
        canonical.Setup(c => c.GetPrimaryAsync(Now.UtcDateTime, It.IsAny<CancellationToken>())).ReturnsAsync(primary);
        canonical.Setup(c => c.GetStreamPredecessorAsync(It.IsAny<SensorGlucose>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(previous);
        var services = new ServiceCollection()
            .AddSingleton(canonical.Object)
            .AddSingleton(Mock.Of<ITrackerRepository>())
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now))
            .BuildServiceProvider();

        return await new CurrentStatusDataset().RunAsync(
            new ReportDatasetRequest(
                new CurrentStatusParameters(), ReportPanelKind.StatTiles, Now.AddHours(-24), Now, useMmol,
                new HashSet<string> { Scope.GlucoseRead }, services, new ReportReadLog(), Now: Now),
            CancellationToken.None);
    }

    [Fact]
    public async Task The_hours_count_from_the_last_reading_with_a_value()
    {
        var output = await RunAsync(Reading(360, 118), previous: null);

        output.Rows.Single()[CurrentStatusDataset.HoursSinceReading].Should().Be(6d);
    }
}
