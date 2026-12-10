using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.AidDetection;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Reports;

/// <summary>The AID use figures as a dataset: the AID system metrics endpoint's read and calculation, as flag facts.</summary>
[Trait("Category", "Unit")]
public class AidUseDatasetTests
{
    private static readonly DateTime From = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddDays(2);

    /// <summary>A ControlIQ pump from the middle of the range, under the algorithm's temp basals for half its time and a manual one for a quarter.</summary>
    private sealed class Store
    {
        public Mock<IPatientDeviceRepository> Devices { get; } = new();
        public Mock<IApsSnapshotRepository> Snapshots { get; } = new();
        public Mock<ITempBasalRepository> TempBasals { get; } = new();
        public Mock<IDeviceEventRepository> Events { get; } = new();
        public Mock<ISensorGlucoseRepository> Glucose { get; } = new();

        public Store()
        {
            var pumpFrom = From.AddDays(1);
            Devices.Setup(r => r.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([new PatientDevice
                {
                    Id = Guid.CreateVersion7(),
                    DeviceCategory = DeviceCategory.InsulinPump,
                    AidAlgorithm = AidAlgorithm.ControlIQ,
                    StartDate = DateOnly.FromDateTime(pumpFrom),
                }]);
            Snapshots.Setup(r => r.GetLoopCyclesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            TempBasals.Setup(r => r.GetAsync(
                    It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([
                    new TempBasal { StartTimestamp = pumpFrom, EndTimestamp = pumpFrom.AddHours(12), Origin = TempBasalOrigin.Algorithm, Rate = 0.5 },
                    new TempBasal { StartTimestamp = pumpFrom.AddHours(12), EndTimestamp = pumpFrom.AddHours(18), Origin = TempBasalOrigin.Manual, Rate = 0.5 },
                ]);
            Events.Setup(r => r.GetAsync(
                    It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            Glucose.Setup(r => r.GetForAnalyticsAsync(
                    It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                    It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
                .ReturnsAsync([]);
        }

        public AidSystemMetricsReader Reader() => new(
            Devices.Object,
            Snapshots.Object,
            TempBasals.Object,
            Events.Object,
            Glucose.Object,
            Mock.Of<ITargetRangeScheduleRepository>(),
            Mock.Of<IActiveProfileResolver>(),
            Mock.Of<IStatisticsService>(),
            new AidMetricsService([new TbrBasedStrategy(), new ApsSnapshotStrategy()]),
            DeviceDateClockDoubles.Utc(),
            TimeProvider.System);
    }

    private static ReportDatasetRequest Request(Store store, ReportReadLog log, params string[] granted) =>
        new(new AidUseParameters(), ReportPanelKind.StatTiles, new DateTimeOffset(From), new DateTimeOffset(To), false,
            new HashSet<string>(granted), new ServiceCollection().AddSingleton(store.Reader()).BuildServiceProvider(), log, Zone: TimeZoneInfo.Utc);

    [Fact]
    public async Task The_figures_are_the_endpoints_over_the_pump_time_and_the_coverage_is_that_time()
    {
        var store = new Store();
        var log = new ReportReadLog();

        var output = await new AidUseDataset().RunAsync(Request(store, log, Scope.DevicesRead, Scope.TreatmentsRead), CancellationToken.None);
        var endpoint = await store.Reader().ReadAsync(From, To, CancellationToken.None);

        var row = output.Rows.Should().ContainSingle().Subject;
        row["aidActivePercent"].Should().Be(endpoint.AidActivePercent).And.Be(50.0);
        row["aidRunningPercent"].Should().Be(endpoint.PumpUsePercent).And.Be(75.0);
        row[AidUseDataset.CoverageField].Should().Be(50.0, "the pump started halfway through the range");
        log.Datasets.Should().Equal(ReportReadCategory.Treatments);
        output.Facts.Select(f => f.Label).Should().Equal("AID active", "AID running");
    }

    [Fact]
    public async Task It_reads_no_glucose_and_no_device_events()
    {
        var store = new Store();

        await new AidUseDataset().RunAsync(Request(store, new ReportReadLog(), Scope.DevicesRead, Scope.TreatmentsRead), CancellationToken.None);

        store.Glucose.VerifyNoOtherCalls();
        store.Events.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Without_treatments_read_it_reads_nothing_and_names_every_figure_omitted()
    {
        var store = new Store();
        var log = new ReportReadLog();

        var output = await new AidUseDataset().RunAsync(Request(store, log, Scope.DevicesRead), CancellationToken.None);

        store.TempBasals.VerifyNoOtherCalls();
        store.Snapshots.VerifyNoOtherCalls();
        log.Datasets.Should().BeEmpty();
        output.Rows.Single().Values.Should().AllSatisfy(v => v.Should().BeNull());
        output.Omitted.Select(o => o.Field).Should().Equal("aidActivePercent", "aidRunningPercent", AidUseDataset.CoverageField);
    }

    [Fact]
    public async Task With_no_aid_pump_there_is_no_figure_and_no_coverage()
    {
        var store = new Store();
        store.Devices.Setup(r => r.GetByDateRangeAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var output = await new AidUseDataset().RunAsync(Request(store, new ReportReadLog(), Scope.DevicesRead, Scope.TreatmentsRead), CancellationToken.None);

        output.Rows.Single().Values.Should().AllSatisfy(v => v.Should().BeNull());
        output.Sentence.Should().Be("No AID pump with records in this period.");
    }

    [Fact]
    public void Its_figures_are_period_facts_judged_on_the_pump_time_and_need_treatments_read()
    {
        var dataset = new AidUseDataset();

        var facts = FlagFacts.Of(dataset).ToList();

        facts.Select(f => f.Name).Should().Equal("aidActivePercent", "aidRunningPercent", AidUseDataset.CoverageField);
        facts.Should().AllSatisfy(f => f.FlagFact!.Kind.Should().Be(ReportFlagFactKind.Period));
        facts.Take(2).Should().AllSatisfy(f => f.FlagFact!.CoverageField.Should().Be(AidUseDataset.CoverageField));
        FlagFacts.Scopes(dataset, facts[0]).Should().BeEquivalentTo(Scope.DevicesRead, Scope.TreatmentsRead, Scope.ReportsRead);
    }
}
