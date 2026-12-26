using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Reports;

/// <summary>The fluid figures of the <c>current_status</c> dataset.</summary>
[Trait("Category", "Unit")]
public class CurrentStatusFluidTests
{
    /// <summary>12:00 UTC, which is 22:00 in Brisbane (UTC+10, no daylight saving).</summary>
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeZoneInfo Brisbane = TimeZoneInfo.FindSystemTimeZoneById("Australia/Brisbane");

    private static readonly IReadOnlySet<string> Food = new HashSet<string> { Scope.GlucoseRead, Scope.FoodRead };

    private static readonly IReadOnlySet<string> NoFood = new HashSet<string> { Scope.GlucoseRead };

    private static FluidIntake Drink(DateTimeOffset at, decimal ml) => new() { Timestamp = at.UtcDateTime, VolumeMl = ml };

    [Fact]
    public async Task The_row_gives_the_hours_since_the_last_drink_and_the_fluid_since_local_midnight()
    {
        var fluid = Fluid(
            latest: [Drink(Now.AddMinutes(-90), 250), Drink(Now.AddHours(-5), 300)],
            today: [Drink(Now.AddHours(-5), 300), Drink(Now.AddMinutes(-90), 250)]);

        var output = await RunAsync(fluid, Food);

        var row = output.Rows.Should().ContainSingle().Subject;
        row[CurrentStatusDataset.HoursSinceFluid].Should().Be(1.5);
        row[CurrentStatusDataset.FluidToday].Should().Be(550d);
        output.Facts.Should().Contain(f => f.Label == "Fluid today" && f.Value == "550" && f.Unit == "mL");
        output.Summary.Should().Contain("Last fluid record: 1.5 hours ago.").And.Contain("Fluid today: 550 mL.");
    }

    [Fact]
    public async Task Today_starts_at_local_midnight_in_the_persons_zone()
    {
        var fluid = Fluid(latest: [], today: []);

        await RunAsync(fluid, Food, Brisbane);

        // 22:00 in Brisbane: the local day began at 14:00 UTC the day before.
        var midnight = new DateTime(2026, 11, 19, 14, 0, 0, DateTimeKind.Utc);
        fluid.Verify(f => f.GetFluidIntakesByDateRangeAsync(midnight, Now.UtcDateTime, null, 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task On_a_day_the_clocks_go_forward_today_starts_at_midnight_under_the_offset_it_had_then()
    {
        var sydney = TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney");
        var fluid = Fluid(latest: [], today: []);

        await RunAsync(fluid, Food, sydney, at: new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero));

        // 23:00 on 4 October in Sydney (UTC+11 since 02:00): the day began at midnight UTC+10, 14:00 UTC on 3 October.
        var midnight = new DateTime(2026, 10, 3, 14, 0, 0, DateTimeKind.Utc);
        fluid.Verify(f => f.GetFluidIntakesByDateRangeAsync(midnight, It.IsAny<DateTime>(), null, 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_record_of_no_volume_is_not_a_drink()
    {
        var fluid = Fluid(
            latest: [Drink(Now.AddMinutes(-10), 0), Drink(Now.AddHours(-3), 200)],
            today: [Drink(Now.AddHours(-3), 200), Drink(Now.AddMinutes(-10), 0)]);

        var row = (await RunAsync(fluid, Food)).Rows.Single();

        row[CurrentStatusDataset.HoursSinceFluid].Should().Be(3d);
        row[CurrentStatusDataset.FluidToday].Should().Be(200d);
    }

    [Fact]
    public async Task With_no_record_the_time_since_is_no_data_and_today_is_zero()
    {
        var output = await RunAsync(Fluid(latest: [], today: []), Food);

        var row = output.Rows.Single();
        row.Should().ContainKey(CurrentStatusDataset.HoursSinceFluid).WhoseValue.Should().BeNull();
        row[CurrentStatusDataset.FluidToday].Should().Be(0d);
        output.Summary.Should().Contain("Last fluid record: none.");
    }

    [Fact]
    public async Task Without_food_read_the_fields_are_omitted_and_nothing_is_read()
    {
        var fluid = Fluid(latest: [Drink(Now.AddHours(-1), 250)], today: [Drink(Now.AddHours(-1), 250)]);

        var output = await RunAsync(fluid, NoFood);

        output.Rows.Single().Should().NotContainKeys(CurrentStatusDataset.FluidFields);
        output.Omitted.Should().Contain(CurrentStatusDataset.FluidFields.Select(f => new ReportOmittedField(f, Scope.FoodRead)));
        fluid.VerifyNoOtherCalls();
    }

    [Fact]
    public void Both_figures_are_live_flag_facts_under_food_read_judged_on_a_kept_read()
    {
        var dataset = new CurrentStatusDataset();
        var fields = dataset.Fields.Where(f => CurrentStatusDataset.FluidFields.Contains(f.Name)).ToList();

        fields.Select(f => (f.Name, f.Unit, f.Scope, f.FlagFact?.Kind)).Should().Equal(
            (CurrentStatusDataset.HoursSinceFluid, "h", Scope.FoodRead, ReportFlagFactKind.Live),
            (CurrentStatusDataset.FluidToday, "mL", Scope.FoodRead, ReportFlagFactKind.Live));
        fields.Should().OnlyContain(f => !dataset.JudgedOnLiveReads(f));
    }

    private static Mock<IFluidIntakeService> Fluid(IReadOnlyList<FluidIntake> latest, IReadOnlyList<FluidIntake> today)
    {
        var fluid = new Mock<IFluidIntakeService>();
        fluid.Setup(f => f.GetFluidIntakesAsync(It.IsAny<int>(), 0, null, It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(latest);
        fluid.Setup(f => f.GetFluidIntakesByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), null, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(today);
        return fluid;
    }

    private static async Task<ReportDatasetOutput> RunAsync(
        Mock<IFluidIntakeService> fluid, IReadOnlySet<string> scopes, TimeZoneInfo? zone = null, DateTimeOffset? at = null)
    {
        var now = at ?? Now;
        var canonical = new Mock<ICanonicalGlucoseService>();
        canonical.Setup(c => c.GetLatestUsableAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync((SensorGlucose?)null);
        var services = new ServiceCollection()
            .AddSingleton(fluid.Object)
            .AddSingleton(canonical.Object)
            .AddSingleton(Mock.Of<ITrackerRepository>())
            .AddSingleton<TimeProvider>(new FakeTimeProvider(now))
            .BuildServiceProvider();

        return await new CurrentStatusDataset().RunAsync(
            new ReportDatasetRequest(
                new CurrentStatusParameters(), ReportPanelKind.StatTiles, now.AddHours(-24), now, UseMmol: false, scopes,
                services, new ReportReadLog(), Now: now, Zone: zone ?? TimeZoneInfo.Utc),
            CancellationToken.None);
    }
}
