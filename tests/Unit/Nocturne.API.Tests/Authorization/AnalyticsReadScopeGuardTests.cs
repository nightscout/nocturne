using Nocturne.Infrastructure.Data.Services;
using Nocturne.API.Services.ChartData;
using Nocturne.API.Tests.Infrastructure;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// Admission and redaction for the V4 analytics controllers whose responses merge several data
/// categories. Modelled on <see cref="ActogramReadScopeGuardTests"/>: each guard is exercised
/// directly, each controller attribute is pinned to its guard's admission list, and each handler is
/// driven once to prove it actually calls the guard.
/// </summary>
[Trait("Category", "Unit")]
public partial class AnalyticsReadScopeGuardTests
{
    private static IReadOnlySet<string> Granted(params string[] scopes) => new HashSet<string>(scopes);

    private static ControllerContext ContextWith(IReadOnlySet<string> scopes)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = scopes;
        return new ControllerContext { HttpContext = httpContext };
    }

    private static RequireScopeAttribute? GateOn<TController>(string action) =>
        typeof(TController).GetMethod(action)!.GetCustomAttribute<RequireScopeAttribute>();

    // ── Chart data ──────────────────────────────────────────────────────────────────────────

    private static DashboardChartData OneRecordPerCategory() => new()
    {
        GlucoseData = [new GlucosePointDto { Time = 1, Sgv = 120 }],
        InvalidGlucoseData = [new GlucosePointDto { Time = 2, Sgv = 40 }],
        Thresholds = new ChartThresholdsDto { Low = 70, High = 180, TargetLow = 100, TargetHigh = 120 },
        BgCheckMarkers = [new BgCheckMarkerDto { Time = 1, Glucose = 110 }],
        DataExclusionSpans = [new ChartStateSpanDto { Id = "dx", Category = StateSpanCategory.DataExclusion }],
        IobSeries = [new TimeSeriesPoint { Timestamp = 1, Value = 2 }],
        IobMissingSettings = [MissingTherapySetting.InsulinActionTime],
        CobMissingSettings = [MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate],
        CobSeries = [new TimeSeriesPoint { Timestamp = 1, Value = 3 }],
        BasalSeries = [new BasalPoint { Timestamp = 1, Rate = 0.5 }],
        BolusMarkers = [new BolusMarkerDto { Time = 1, Insulin = 1 }],
        CarbMarkers = [new CarbMarkerDto { Time = 1, Carbs = 30 }],
        BasalInjectionMarkers = [new BasalInjectionMarkerDto { Id = "i", Time = 1 }],
        Notes = [new ChartNoteDto { Id = "n" }],
        TempBasalSpans = [new ChartStateSpanDto { Id = "tb" }],
        BasalDeliverySpans = [new BasalDeliverySpanDto { Id = "bd" }],
        LastPumpSyncMills = 1,
        DefaultBasalRate = 0.9,
        MaxBasalRate = 1.2,
        MinIob = -0.5,
        MaxIob = 4,
        MaxCob = 40,
        DeviceEventMarkers = [new DeviceEventMarkerDto { Time = 1 }],
        SystemEventMarkers = [new SystemEventMarkerDto { Id = "se", Time = 1 }],
        PumpModeSpans = [new ChartStateSpanDto { Id = "pm", Category = StateSpanCategory.PumpMode }],
        ProfileSpans = [new ChartStateSpanDto { Id = "p", Category = StateSpanCategory.Profile }],
        OverrideSpans = [new ChartStateSpanDto { Id = "o", Category = StateSpanCategory.Override }],
        TemporaryTargetSpans = [new ChartTemporaryTargetDto { Id = "tt", Low = 90, High = 90 }],
        ActivitySpans =
        [
            new ChartStateSpanDto { Id = "ex", Kind = ChartSpanKind.StateSpan, Category = StateSpanCategory.Exercise },
            new ChartStateSpanDto { Id = "sl", Kind = ChartSpanKind.Sleep },
        ],
        HeartRateSeries = [new HeartRatePointDto { Time = 1, Bpm = 60 }],
        StepSeries = [new StepBubbleDto { Time = 1, Steps = 500 }],
    };

    [Theory]
    [InlineData(new[] { Scope.DevicesRead }, new[] { "pm" })]
    [InlineData(new[] { Scope.TreatmentsRead }, new string[0])]
    [InlineData(new[] { Scope.DevicesRead, Scope.TreatmentsRead }, new[] { "pm", "ls" })]
    public void ChartData_ALoopSuspensionNeedsTheTreatmentsScopeBesideTheLanes(string[] scopes, string[] kept)
    {
        var data = OneRecordPerCategory();
        data.PumpModeSpans.Add(new ChartStateSpanDto { Id = "ls", Category = StateSpanCategory.LoopSuspension });

        ChartDataReadScopeGuard.Redact(data, Granted(scopes)).PumpModeSpans.Select(s => s.Id).Should().Equal(kept);
    }

    [Fact]
    public void ChartData_GlucoseOnlyGrant_KeepsGlucoseAndItsBand()
    {
        var data = ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.GlucoseRead));

        data.GlucoseData.Should().HaveCount(1);
        data.InvalidGlucoseData.Should().HaveCount(1);
        data.BgCheckMarkers.Should().HaveCount(1);
        data.DataExclusionSpans.Should().HaveCount(1);
        data.Thresholds.Low.Should().Be(70);
        data.IobSeries.Should().BeEmpty();
        data.CobSeries.Should().BeEmpty();
        data.BasalSeries.Should().BeEmpty();
        data.BolusMarkers.Should().BeEmpty();
        data.CarbMarkers.Should().BeEmpty();
        data.BasalInjectionMarkers.Should().BeEmpty();
        data.Notes.Should().BeEmpty();
        data.TempBasalSpans.Should().BeEmpty();
        data.BasalDeliverySpans.Should().BeEmpty();
        data.OverrideSpans.Should().BeEmpty();
        data.TemporaryTargetSpans.Should().BeEmpty();
        data.DeviceEventMarkers.Should().BeEmpty();
        data.SystemEventMarkers.Should().BeEmpty();
        data.PumpModeSpans.Should().BeEmpty();
        data.ProfileSpans.Should().BeEmpty();
        data.HeartRateSeries.Should().BeEmpty();
        data.StepSeries.Should().BeEmpty();
        data.ActivitySpans.Should().BeEmpty();
    }

    [Fact]
    public void ChartData_WithoutTherapy_ClearsTheProfileTargetButKeepsTheRangeBand()
    {
        var glucoseOnly = ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.GlucoseRead));
        var withTherapy = ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.GlucoseRead, Scope.TherapyRead));

        glucoseOnly.Thresholds.Should().BeEquivalentTo(new ChartThresholdsDto { Low = 70, High = 180 });
        withTherapy.Thresholds.TargetLow.Should().Be(100);
        withTherapy.Thresholds.TargetHigh.Should().Be(120);
    }

    [Fact]
    public void ChartData_WithoutTreatments_ClearsTheAxisMaximaDerivedFromThem()
    {
        // The scaling maxima are computed from the series they scale, so leaving them behind would
        // publish the peak IOB, COB and basal rate of a window the caller may not read.
        var data = ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.GlucoseRead));

        data.IobMissingSettings.Should().BeNull();
        data.CobMissingSettings.Should().BeNull();
        data.DefaultBasalRate.Should().BeNull();
        data.MaxBasalRate.Should().Be(0);
        data.MinIob.Should().Be(0);
        data.MaxIob.Should().Be(0);
        data.MaxCob.Should().Be(0);
    }

    [Fact]
    public void ChartData_WithoutGlucose_ClearsTheThresholds()
    {
        var data = ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.DevicesRead));

        data.Thresholds.Should().BeEquivalentTo(new ChartThresholdsDto());
        data.DataExclusionSpans.Should().BeEmpty("the spans are glucose data");
        data.DeviceEventMarkers.Should().HaveCount(1);
        data.SystemEventMarkers.Should().HaveCount(1);
        data.PumpModeSpans.Should().HaveCount(1);
    }

    /// <summary>
    /// The activity track is the one field carrying two categories, so it is filtered per span:
    /// a treatments grant keeps the exercise/illness/travel annotations and drops the sleep
    /// sessions projected in beside them, and a sleep grant does the reverse.
    /// </summary>
    [Fact]
    public void ChartData_ActivitySpans_AreFilteredPerSpanNotPerField()
    {
        var treatments = ChartDataReadScopeGuard.Redact(
            OneRecordPerCategory(), Granted(Scope.TreatmentsRead));
        treatments.ActivitySpans.Should().ContainSingle().Which.Id.Should().Be("ex");

        var sleep = ChartDataReadScopeGuard.Redact(
            OneRecordPerCategory(), Granted(Scope.SleepRead));
        sleep.ActivitySpans.Should().ContainSingle().Which.Id.Should().Be("sl");
    }

    [Theory]
    [InlineData(null, false, 0)]
    [InlineData(null, true, 1)]
    [InlineData(0.8, false, 1)]
    public void ChartData_ABasalSeriesWithNoKnownRate_NeedsTheDevicesScopeToo(double? rate, bool devices, int points)
    {
        var data = OneRecordPerCategory();
        data.BasalSeries = [new BasalPoint { Timestamp = 1, Rate = rate }];

        ChartDataReadScopeGuard.Redact(
                data, devices ? Granted(Scope.TreatmentsRead, Scope.DevicesRead) : Granted(Scope.TreatmentsRead))
            .BasalSeries.Should().HaveCount(points);
    }

    [Fact]
    public void ChartData_LastPumpSync_NeedsBothTheBasalAndThePumpStatusScopes()
    {
        ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.TreatmentsRead))
            .LastPumpSyncMills.Should().BeNull();
        ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.DevicesRead))
            .LastPumpSyncMills.Should().BeNull();
        ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.TreatmentsRead, Scope.DevicesRead))
            .LastPumpSyncMills.Should().Be(1);
    }

    [Fact]
    public void ChartData_TherapyOnlyGrant_KeepsOnlyTheProfileSwitches()
    {
        var data = ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.TherapyRead));

        data.ProfileSpans.Should().HaveCount(1);
        data.GlucoseData.Should().BeEmpty();
        data.PumpModeSpans.Should().BeEmpty();
        data.OverrideSpans.Should().BeEmpty();
    }

    [Fact]
    public void ChartData_FullAccess_KeepsEveryCategory()
    {
        var data = ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.FullAccess));

        data.GlucoseData.Should().HaveCount(1);
        data.DataExclusionSpans.Should().HaveCount(1);
        data.IobSeries.Should().HaveCount(1);
        data.DeviceEventMarkers.Should().HaveCount(1);
        data.ProfileSpans.Should().HaveCount(1);
        data.TemporaryTargetSpans.Should().HaveCount(1);
        data.HeartRateSeries.Should().HaveCount(1);
        data.StepSeries.Should().HaveCount(1);
        data.ActivitySpans.Should().HaveCount(2);
        data.MinIob.Should().Be(-0.5);
        data.MaxIob.Should().Be(4);
        data.IobMissingSettings.Should().Equal(MissingTherapySetting.InsulinActionTime);
        data.CobMissingSettings.Should().Equal([MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate]);
    }

    [Fact]
    public void ChartData_ReadWriteGrant_SatisfiesTheReadCategory()
    {
        var data = ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted(Scope.HeartRateReadWrite));

        data.HeartRateSeries.Should().HaveCount(1);
        data.GlucoseData.Should().BeEmpty();
    }

    [Fact]
    public void ChartData_NamesTheCategoriesItLeavesOut()
    {
        List<string> Withheld(params string[] scopes) =>
            ChartDataReadScopeGuard.Redact(new DashboardChartData(), Granted(scopes)).WithheldCategories;

        Withheld(Scope.FullAccess).Should().BeEmpty();
        Withheld().Should().Equal(ChartDataReadScopeGuard.AdmissionScopes);
        Withheld(Scope.GlucoseReadWrite, Scope.DevicesRead).Should().Equal(
            Scope.TreatmentsRead, Scope.TherapyRead, Scope.HeartRateRead, Scope.StepCountRead, Scope.SleepRead, Scope.FoodRead);
    }

    [Fact]
    public void ChartData_NoScopes_EmptiesEveryCategory()
    {
        var data = ChartDataReadScopeGuard.Redact(OneRecordPerCategory(), Granted());

        data.GlucoseData.Should().BeEmpty();
        data.InvalidGlucoseData.Should().BeEmpty();
        data.GlucoseMax.Should().BeNull("the highest reading is a reading");
        data.DataExclusionSpans.Should().BeEmpty();
        data.IobSeries.Should().BeEmpty();
        data.DeviceEventMarkers.Should().BeEmpty();
        data.ProfileSpans.Should().BeEmpty();
        data.HeartRateSeries.Should().BeEmpty();
        data.StepSeries.Should().BeEmpty();
        data.ActivitySpans.Should().BeEmpty();
    }

    // ── Erroneous readings ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(new[] { Scope.GlucoseRead }, true, false)]
    [InlineData(new[] { Scope.TreatmentsRead }, false, true)]
    [InlineData(new[] { Scope.GlucoseRead, Scope.TreatmentsRead }, true, true)]
    [InlineData(new[] { Scope.ReportsRead }, false, false)]
    public void ErroneousReadings_BuildsFromTheCategoriesTheCallerHolds(string[] granted, bool glucose, bool notes)
    {
        ErroneousReadingsReadScopeGuard.Categories(Granted(granted))
            .Should().Be(new ErroneousReadingsCategories(glucose, notes));
    }

    [Fact]
    public async Task ErroneousReadings_Handler_BuildsTheReportFromTheCategoriesTheCallerHolds()
    {
        var service = new Mock<IErroneousReadingsService>();
        service
            .Setup(s => s.GetAsync(
                It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<ErroneousReadingsCategories>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ErroneousReadingsReport());
        var controller = new ErroneousReadingsController(service.Object, Mock.Of<Nocturne.Core.Contracts.Glucose.IDataExclusionService>(), TimeProvider.System)
        {
            ControllerContext = ContextWith(Granted(Scope.TreatmentsRead)),
        };
        var from = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await controller.GetErroneousReadings(from, from.AddDays(1));

        service.Verify(s => s.GetAsync(
            from, from.AddDays(1), new ErroneousReadingsCategories(Glucose: false, Notes: true), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public void ErroneousReadings_GateMatchesItsGuard()
    {
        var gate = typeof(ErroneousReadingsController).GetCustomAttribute<RequireScopeAttribute>();

        gate.Should().NotBeNull();
        gate!.RequiresAll.Should().BeFalse("holding one category must admit the caller");
        gate.RequiredScopes.Should().BeEquivalentTo(ErroneousReadingsReadScopeGuard.AdmissionScopes);
    }

    [Fact]
    public void ChartData_AdmissionScopes_CoverEveryMergedCategory()
    {
        ChartDataReadScopeGuard.AdmissionScopes.Should().BeEquivalentTo(new[]
        {
            Scope.GlucoseRead,
            Scope.TreatmentsRead,
            Scope.DevicesRead,
            Scope.TherapyRead,
            Scope.HeartRateRead,
            Scope.StepCountRead,
            Scope.SleepRead,
            Scope.FoodRead,
        });
    }

    [Fact]
    public void ChartData_GateMatchesItsGuard()
    {
        var gate = GateOn<ChartDataController>(nameof(ChartDataController.GetDashboardChartData));

        gate.Should().NotBeNull();
        gate!.RequiresAll.Should().BeFalse("holding one category must admit the caller");
        gate.RequiredScopes.Should().BeEquivalentTo(ChartDataReadScopeGuard.AdmissionScopes);

        GateOn<ChartDataController>(nameof(ChartDataController.GetBasalSeries))!
            .RequiredScopes.Should().Equal(Scope.TreatmentsRead);
    }

    [Fact]
    public async Task ChartData_Handler_RedactsTheCategoriesTheCallerLacks()
    {
        var service = new Mock<IChartDataService>();
        service
            .Setup(s => s.GetDashboardChartDataAsync(
                It.IsAny<long>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OneRecordPerCategory());

        var controller = new ChartDataController(service.Object, Mock.Of<IChartNotes>())
        {
            ControllerContext = ContextWith(Granted(Scope.GlucoseRead)),
        };

        var result = await controller.GetDashboardChartData(startTime: 0, endTime: 1);

        var data = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<DashboardChartData>().Subject;
        data.WithheldCategories.Should().Contain(Scope.TreatmentsRead);
        data.GlucoseData.Should().HaveCount(1);
        data.IobSeries.Should().BeEmpty();
        data.HeartRateSeries.Should().BeEmpty();
    }

    // ── Retrospective ───────────────────────────────────────────────────────────────────────

    private static RetrospectiveDataResponse BothCategories() => new()
    {
        Time = 1,
        Glucose = new GlucoseData { Value = 120 },
        IobMissingSettings = [MissingTherapySetting.InsulinActionTime],
        CobMissingSettings = [MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate],
        Iob = new IobData { Total = 2 },
        Cob = new CobData { Total = 20 },
        Basal = new BasalData { Rate = 0.8 },
        RecentTreatments = [new TreatmentSummaryData { Id = "b", Mills = 1 }],
    };

    [Fact]
    public void Retrospective_GlucoseOnlyGrant_DropsTheDosingState()
    {
        var data = RetrospectiveReadScopeGuard.Redact(BothCategories(), Granted(Scope.GlucoseRead));

        data.Glucose.Should().NotBeNull();
        data.IobMissingSettings.Should().BeNull();
        data.CobMissingSettings.Should().BeNull();
        data.Iob.Should().BeNull();
        data.Cob.Should().BeNull();
        data.Basal.Should().BeNull();
        data.RecentTreatments.Should().BeEmpty();
    }

    [Fact]
    public void Retrospective_TreatmentsOnlyGrant_DropsTheGlucose()
    {
        var data = RetrospectiveReadScopeGuard.Redact(BothCategories(), Granted(Scope.TreatmentsRead));

        data.Glucose.Should().BeNull();
        data.Iob.Should().NotBeNull();
        data.IobMissingSettings.Should().Equal(MissingTherapySetting.InsulinActionTime);
        data.CobMissingSettings.Should().Equal([MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate]);
        data.RecentTreatments.Should().HaveCount(1);
    }

    /// <summary>
    /// The timeline interleaves both categories in every point, so redaction has to reach inside
    /// the points rather than empty a collection.
    /// </summary>
    [Fact]
    public void Retrospective_Timeline_RedactsPerFieldWithinEachPoint()
    {
        var timeline = new RetrospectiveTimelineResponse
        {
            Data = [new RetrospectiveDataPoint
            {
                Glucose = 120, GlucoseDirection = "Flat",
                Iob = 2, BolusIob = 1, BasalIob = 1, Cob = 20, BasalRate = 0.8, IsTemp = true,
            }],
        };

        var point = RetrospectiveReadScopeGuard
            .Redact(timeline, Granted(Scope.GlucoseRead)).Data!.Single();

        point.Glucose.Should().Be(120);
        point.GlucoseDirection.Should().Be("Flat");
        point.Iob.Should().BeNull();
        point.BolusIob.Should().BeNull();
        point.BasalIob.Should().BeNull();
        point.Cob.Should().BeNull();
        point.BasalRate.Should().BeNull();
        point.IsTemp.Should().BeFalse();
    }

    [Fact]
    public void Retrospective_Timeline_TreatmentsOnlyGrant_DropsTheGlucose()
    {
        var timeline = new RetrospectiveTimelineResponse
        {
            Data = [new RetrospectiveDataPoint { Glucose = 120, GlucoseDirection = "Flat", Iob = 2 }],
        };

        var point = RetrospectiveReadScopeGuard
            .Redact(timeline, Granted(Scope.TreatmentsRead)).Data!.Single();

        point.Glucose.Should().BeNull();
        point.GlucoseDirection.Should().BeNull();
        point.Iob.Should().Be(2);
    }

    [Fact]
    public void Retrospective_GatesMatchTheirGuard()
    {
        foreach (var action in new[]
                 {
                     nameof(RetrospectiveController.GetRetrospectiveData),
                     nameof(RetrospectiveController.GetRetrospectiveTimeline),
                 })
        {
            var gate = GateOn<RetrospectiveController>(action)!;

            gate.RequiredScopes.Should().BeEquivalentTo(RetrospectiveReadScopeGuard.AdmissionScopes);
            gate.RequiresAll.Should().BeFalse("holding one category must admit the caller");
        }

        // The basal timeline is wholly the treatment category, so it is not broadened to the OR.
        GateOn<RetrospectiveController>(nameof(RetrospectiveController.GetBasalTimeline))!
            .RequiredScopes.Should().Equal(Scope.TreatmentsRead);
    }

    [Fact]
    public async Task Retrospective_Handler_RedactsTheCategoriesTheCallerLacks()
    {
        var entries = new Mock<IEntryService>();
        entries
            .Setup(s => s.QueryEntriesAsync(It.IsAny<EntryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Entry { Mills = 1_000, Sgv = 120, Direction = "Flat" }]);

        var boluses = new Mock<IBolusRepository>();
        boluses
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                It.IsAny<BolusKind?>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var carbs = new Mock<ICarbIntakeRepository>();
        carbs
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var tempBasals = new Mock<ITempBasalRepository>();
        tempBasals
            .Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var iob = new Mock<IIobCalculator>();
        iob
            .Setup(c => c.CalculateTotalAsync(
                It.IsAny<List<Bolus>>(), It.IsAny<List<TempBasal>?>(),
                It.IsAny<PumpSuspensions>(),
                It.IsAny<long>(), It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IobResult { Iob = 0 });

        var cob = new Mock<ICobCalculator>();
        cob
            .Setup(c => c.CalculateTotalAsync(
                It.IsAny<List<CarbIntake>>(), It.IsAny<List<Bolus>?>(),
                It.IsAny<List<TempBasal>?>(), It.IsAny<PumpSuspensions>(), It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<Action<IReadOnlyList<MissingTherapySetting>>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CobResult());

        var timelines = new Mock<ITherapyTimelineResolver>();
        timelines
            .Setup(r => r.BuildAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long from, long to, string? _, CancellationToken _) =>
                new TherapyTimeline([new TherapySegment(from, to, new TherapySnapshot(3.0, 30.0, null, null, 0, null, null))]));

        var stateSpans = MockStateSpans.Empty().Object;
        var reader = new IobCobReader(
            iob.Object, cob.Object, boluses.Object, tempBasals.Object, carbs.Object, timelines.Object, MockBasalSegments.None().Object, ExtendedBolusSchedules.Of(MockBasalSegments.None().Object), stateSpans,
            Mock.Of<IApsSnapshotRepository>(), Mock.Of<IPumpSnapshotRepository>(),
            TestTenantCache.Create(partition: null), new ScheduleConvention(), new CategoryReadContext(), TimeProvider.System, NullLogger<IobCobReader>.Instance);
        var controller = new RetrospectiveController(
            entries.Object, tempBasals.Object, boluses.Object, Mock.Of<IPumpSnapshotRepository>(), MockBasalSegments.None().Object, ExtendedBolusSchedules.Of(MockBasalSegments.None().Object), stateSpans, reader, reader, new CategoryReadContext(), TimeProvider.System,
            NullLogger<RetrospectiveController>.Instance)
        {
            ControllerContext = ContextWith(Granted(Scope.GlucoseRead)),
        };

        var result = await controller.GetRetrospectiveData(time: 1_000);

        var data = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<RetrospectiveDataResponse>().Subject;
        data.Glucose.Should().NotBeNull();
        data.Iob.Should().BeNull();
        data.Cob.Should().BeNull();
        data.Basal.Should().BeNull();
    }

    // ── Predictions ─────────────────────────────────────────────────────────────────────────

    private static GlucosePredictionResponse Forecast() => new()
    {
        CurrentBg = 120,
        Delta = 3,
        EventualBg = 140,
        Iob = 2,
        Cob = 20,
        CarbsNotCounted = true,
        IsEstimate = true,
        SensitivityRatio = 1.1,
        Predictions = new PredictionCurves { Default = [120, 125] },
    };

    [Fact]
    public void Prediction_GlucoseOnlyGrant_DropsTheDosingScalars()
    {
        var data = PredictionReadScopeGuard.Redact(Forecast(), Granted(Scope.GlucoseRead));

        data.CurrentBg.Should().Be(120);
        data.Delta.Should().Be(3);
        data.EventualBg.Should().Be(140);
        data.IsEstimate.Should().BeTrue();
        data.Predictions.Default.Should().HaveCount(2);
        data.Iob.Should().BeNull();
        data.Cob.Should().BeNull();
        data.CarbsNotCounted.Should().BeFalse();
        data.SensitivityRatio.Should().BeNull();
    }

    [Fact]
    public void Prediction_TreatmentsOnlyGrant_DropsTheCurves()
    {
        var data = PredictionReadScopeGuard.Redact(Forecast(), Granted(Scope.TreatmentsRead));

        data.CurrentBg.Should().BeNull();
        data.Delta.Should().BeNull();
        data.EventualBg.Should().BeNull();
        data.IsEstimate.Should().BeFalse("it says what the glucose was");
        data.Predictions.Default.Should().BeNull();
        data.Iob.Should().Be(2);
        data.CarbsNotCounted.Should().BeTrue();
        data.Cob.Should().Be(20);
        data.SensitivityRatio.Should().Be(1.1);
    }

    [Fact]
    public void Prediction_FullGrant_KeepsEveryScalar()
    {
        var data = PredictionReadScopeGuard.Redact(Forecast(), Granted(Scope.GlucoseRead, Scope.TreatmentsRead));

        data.CurrentBg.Should().Be(120);
        data.Delta.Should().Be(3);
        data.EventualBg.Should().Be(140);
        data.Iob.Should().Be(2);
        data.Cob.Should().Be(20);
    }

    /// <summary>
    /// The profile snapshot is the resolved therapy profile — basal schedule, ISF, carb ratio,
    /// targets — so it is the therapy category alone, not the forecast's OR.
    /// </summary>
    [Fact]
    public void Prediction_GatesMatchTheirCategories()
    {
        foreach (var action in new[]
                 {
                     nameof(PredictionController.GetPredictions),
                     nameof(PredictionController.GetStatus),
                 })
        {
            var gate = GateOn<PredictionController>(action)!;

            gate.RequiredScopes.Should().BeEquivalentTo(PredictionReadScopeGuard.AdmissionScopes);
            gate.RequiresAll.Should().BeFalse("holding one category must admit the caller");
        }

        GateOn<PredictionController>(nameof(PredictionController.GetProfileSnapshot))!
            .RequiredScopes.Should().Equal(Scope.TherapyRead);
    }

    [Fact]
    public async Task Prediction_Handler_RedactsTheCategoriesTheCallerLacks()
    {
        var predictions = new Mock<IPredictionService>();
        predictions
            .Setup(s => s.GetPredictionsAsync(
                It.IsAny<string?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<Nocturne.Core.Models.V4.SensorGlucose?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Forecast());

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Predictions:Source"] = "DeviceStatus" })
            .Build();

        var controller = new PredictionController(
            NullLogger<PredictionController>.Instance,
            configuration,
            Mock.Of<IProfileSnapshotService>(),
            Mock.Of<ICategoryReadContext>(),
            predictions.Object)
        {
            ControllerContext = ContextWith(Granted(Scope.GlucoseRead)),
        };

        var result = await controller.GetPredictions();

        var data = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<GlucosePredictionResponse>().Subject;
        data.CurrentBg.Should().Be(120);
        data.Iob.Should().BeNull();
        data.SensitivityRatio.Should().BeNull();
    }

    // ── Correlation ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Correlation_GateMatchesItsGuard()
    {
        var gate = GateOn<CorrelationController>(nameof(CorrelationController.GetCorrelated))!;

        gate.RequiredScopes.Should().BeEquivalentTo(CorrelationReadScopeGuard.AdmissionScopes);
        gate.RequiresAll.Should().BeFalse("holding one category must admit the caller");
    }

    /// <summary>
    /// A glucose-only caller must not learn that a bolus, carb intake, note or calculation shares
    /// the correlation id, so the treatment repositories are not queried at all.
    /// </summary>
    [Fact]
    public async Task Correlation_Handler_SkipsTheRepositoriesTheCallerCannotRead()
    {
        var sensor = new Mock<ISensorGlucoseRepository>();
        var bolus = new Mock<IBolusRepository>();
        sensor.Setup(r => r.GetByCorrelationIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var controller = new CorrelationController(
            sensor.Object,
            Mock.Of<IMeterGlucoseRepository>(),
            Mock.Of<ICalibrationRepository>(),
            bolus.Object,
            Mock.Of<IBolusCalculationRepository>(),
            Mock.Of<ICarbIntakeRepository>(),
            Mock.Of<IBGCheckRepository>(),
            Mock.Of<INoteRepository>(),
            Mock.Of<ITreatmentFoodService>())
        {
            ControllerContext = ContextWith(Granted(Scope.GlucoseRead)),
        };

        await controller.GetCorrelated(Guid.NewGuid());

        sensor.Verify(r => r.GetByCorrelationIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        bolus.Verify(r => r.GetByCorrelationIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Widget summary ──────────────────────────────────────────────────────────────────────

    private static V4SummaryResponse Summary() => new()
    {
        Current = new V4GlucoseReading { Sgv = 120 },
        History = [new V4GlucoseReading { Sgv = 118 }],
        Iob = 2,
        IobKnown = true,
        Cob = 20,
        CobKnown = true,
        Alarm = new V4AlarmState(),
        Predictions = new V4Predictions(),
        Thresholds = new V4GlucoseThresholds { UrgentLow = 55, Low = 70, High = 180, UrgentHigh = 250 },
        BasalInjection = new V4BasalInjectionStatus { Units = 18, EstimatedRate = 0.75 },
        IobDetail = new V4OnBoardDetail { Source = OnBoardSource.Algorithm, Algorithm = AidAlgorithm.Loop, BasalIob = 0.4, Device = "an-uploader" },
        CobDetail = new V4OnBoardDetail { Source = OnBoardSource.Algorithm, Algorithm = AidAlgorithm.Loop, Device = "an-uploader" },
        Basal = new V4BasalStatus { Rate = 1.4, Origin = BasalDeliveryOrigin.Algorithm, ScheduledRate = 0.9, ProfileName = "Weekday" },
        Loop = new V4LoopStatus
        {
            Algorithm = AidAlgorithm.Loop,
            FailureReason = "pump did not answer",
            EventualBg = 110,
            EventualBgIsEstimate = true,
            Iob = 2,
            Cob = 20,
            Enacted = new V4LoopEnacted { Rate = 1.4, Duration = 30, BolusVolume = 0.3 },
        },
        Trackers = [new V4TrackerStatus()],
    };

    [Fact]
    public void WidgetSummary_GlucoseOnlyGrant_DropsDosingAndAlarm()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(Summary(), Granted(Scope.GlucoseRead));

        data.Current.Should().NotBeNull();
        data.History.Should().HaveCount(1);
        data.Predictions.Should().NotBeNull();
        data.Thresholds.Should().NotBeNull();
        data.Iob.Should().Be(0);
        data.Cob.Should().Be(0);
        data.IobKnown.Should().BeFalse();
        data.CobKnown.Should().BeFalse();
        data.BasalInjection.Should().BeNull();
        data.Alarm.Should().BeNull();
        data.AlarmKnown.Should().BeFalse();
    }

    [Fact]
    public void WidgetSummary_AlertsOnlyGrant_KeepsOnlyTheAlarm()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(Summary(), Granted(Scope.AlertsRead));

        data.Alarm.Should().NotBeNull();
        data.AlarmKnown.Should().BeTrue();
        data.Current.Should().BeNull();
        data.History.Should().BeEmpty();
        data.Predictions.Should().BeNull();
        data.Thresholds.Should().BeNull("the threshold band belongs to the glucose category");
        data.Iob.Should().Be(0);
        data.BasalInjection.Should().BeNull();
    }

    [Fact]
    public void WidgetSummary_GlucoseOnlyGrant_DropsTheReasonForAnUnknownIob()
    {
        var summary = Summary();
        summary.IobKnown = false;
        summary.IobMissingSettings = [MissingTherapySetting.InsulinActionTime];
        summary.CobKnown = false;
        summary.CobMissingSettings = [MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate];

        var data = WidgetSummaryReadScopeGuard.Redact(summary, Granted(Scope.GlucoseRead));

        data.IobMissingSettings.Should().BeNull();
        data.CobMissingSettings.Should().BeNull();
    }

    [Fact]
    public void WidgetSummary_TreatmentsGrant_KeepsTheCobMissingSettings()
    {
        var summary = Summary();
        summary.CobKnown = false;
        summary.CobMissingSettings = [MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate];

        var data = WidgetSummaryReadScopeGuard.Redact(summary, Granted(Scope.TreatmentsRead));

        data.CobMissingSettings.Should().Equal([MissingTherapySetting.InsulinActionTime, MissingTherapySetting.CarbRatio, MissingTherapySetting.AbsorptionRate]);
    }

    [Fact]
    public void WidgetSummary_TreatmentsGrant_KeepsTheBasalInjection()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(Summary(), Granted(Scope.TreatmentsRead));

        data.BasalInjection.Should().NotBeNull();
        data.IobKnown.Should().BeTrue();
        data.CobKnown.Should().BeTrue();
        data.BasalInjection!.EstimatedRate.Should().Be(0.75);
    }

    [Fact]
    public void WidgetSummary_GlucoseOnlyGrant_DropsTheSourcesTheBasalAndTheLoop()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(Summary(), Granted(Scope.GlucoseRead));

        data.IobDetail.Should().BeNull();
        data.CobDetail.Should().BeNull();
        data.Basal.Should().BeNull();
        data.Loop.Should().BeNull();
    }

    [Fact]
    public void WidgetSummary_TreatmentsGrant_KeepsTheBasalWithoutTheScheduleAndDropsTheLoop()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(Summary(), Granted(Scope.TreatmentsRead));

        data.IobDetail.Should().NotBeNull();
        data.CobDetail.Should().NotBeNull();
        data.Basal!.Rate.Should().Be(1.4);
        data.Basal.ScheduledRate.Should().BeNull();
        data.Basal.ProfileName.Should().BeNull();
        data.Loop.Should().BeNull("the loop and the reason it gives for a failure are device data");
    }

    [Fact]
    public void WidgetSummary_TreatmentsGrant_DropsARateThatIsOnlyTheSchedules()
    {
        var summary = Summary();
        summary.Basal!.Origin = BasalDeliveryOrigin.Inferred;

        WidgetSummaryReadScopeGuard.Redact(summary, Granted(Scope.TreatmentsRead)).Basal.Should().BeNull();
    }

    [Fact]
    public void WidgetSummary_TreatmentsAndTherapyGrant_KeepsARateThatIsOnlyTheSchedules()
    {
        var summary = Summary();
        summary.Basal!.Origin = BasalDeliveryOrigin.Inferred;

        WidgetSummaryReadScopeGuard.Redact(summary, Granted(Scope.TreatmentsRead, Scope.TherapyRead))
            .Basal!.Rate.Should().Be(1.4);
    }

    [Fact]
    public void WidgetSummary_TreatmentsAndTherapyGrant_KeepsTheSchedule()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(Summary(), Granted(Scope.TreatmentsRead, Scope.TherapyRead));

        data.Basal!.ScheduledRate.Should().Be(0.9);
        data.Basal.ProfileName.Should().Be("Weekday");
    }

    [Fact]
    public void WidgetSummary_DevicesOnlyGrant_KeepsTheLoopAndItsCommandWithoutTheInsulinAndCarbsOnBoardAndTheGlucose()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(Summary(), Granted(Scope.DevicesRead));

        data.Loop!.FailureReason.Should().Be("pump did not answer");
        data.Loop.Enacted!.Rate.Should().Be(1.4);
        data.Loop.Enacted.BolusVolume.Should().BeNull("the automatic bolus is a treatment");
        data.Loop.Iob.Should().BeNull();
        data.Loop.Cob.Should().BeNull();
        data.Loop.EventualBg.Should().BeNull();
        data.Loop.EventualBgIsEstimate.Should().BeFalse("it says what the glucose was");
        data.IobDetail.Should().BeNull();
        data.CobDetail.Should().BeNull();
        data.IobKnown.Should().BeFalse();
        data.CobKnown.Should().BeFalse();
        data.Basal.Should().BeNull();
        data.BasalInjection.Should().BeNull();
        data.Current.Should().BeNull();
        data.History.Should().BeEmpty();
        data.Thresholds.Should().BeNull();
        data.Predictions.Should().BeNull();
        data.Alarm.Should().BeNull();
    }

    [Fact]
    public void WidgetSummary_TherapyOnlyGrant_DropsTheBasalAndTheLoop()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(Summary(), Granted(Scope.TherapyRead));

        data.Basal.Should().BeNull();
        data.Loop.Should().BeNull();
    }

    [Fact]
    public void WidgetSummary_GlucoseTreatmentsAndDevicesGrant_KeepsTheWholeLoop()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(
            Summary(), Granted(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead));

        data.Loop!.Iob.Should().Be(2);
        data.Loop.Cob.Should().Be(20);
        data.Loop.EventualBg.Should().Be(110);
        data.Loop.EventualBgIsEstimate.Should().BeTrue();
        data.Loop.Enacted!.BolusVolume.Should().Be(0.3);
        data.IobDetail!.Device.Should().Be("an-uploader");
        data.CobDetail!.Device.Should().Be("an-uploader");
    }

    /// <summary>
    /// Tracker statuses carry no share data category and are served by the fallback policy
    /// everywhere else, so they are not part of the redaction.
    /// </summary>
    [Fact]
    public void WidgetSummary_NoScopes_LeavesTheTrackersAlone()
    {
        var data = WidgetSummaryReadScopeGuard.Redact(Summary(), Granted());

        data.Trackers.Should().HaveCount(1);
        data.Current.Should().BeNull();
        data.Alarm.Should().BeNull();
    }

    [Fact]
    public void WidgetSummary_GateMatchesItsGuard()
    {
        var gate = GateOn<SummaryController>(nameof(SummaryController.GetSummary));

        gate!.RequiresAll.Should().BeFalse("holding one category must admit the caller");
        gate.RequiredScopes.Should().BeEquivalentTo(WidgetSummaryReadScopeGuard.AdmissionScopes);
    }

    [Theory]
    [InlineData(AuthType.SessionCookie)]
    [InlineData(AuthType.Guest)]
    public async Task WidgetSummary_Handler_KeepsTheFiguresAndDropsTheDeviceNameWithoutTheDevices(AuthType caller)
    {
        var service = new Mock<IWidgetSummaryService>();
        service
            .Setup(s => s.GetSummaryAsync(
                It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<SummaryAlarmViewer?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Summary());

        var context = ContextWith(Granted(Scope.TreatmentsRead));
        context.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = caller,
            SubjectId = caller == AuthType.Guest ? null : Guid.NewGuid(),
            ActingAsSubjectId = caller == AuthType.Guest ? Guid.NewGuid() : null,
        };

        var controller = new SummaryController(service.Object, NullLogger<SummaryController>.Instance)
        {
            ControllerContext = context,
        };

        var result = await controller.GetSummary();

        var data = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<V4SummaryResponse>().Subject;
        data.Iob.Should().Be(2);
        data.Cob.Should().Be(20);
        data.Trackers.Should().BeEmpty();
        foreach (var detail in new[] { data.IobDetail!, data.CobDetail! })
        {
            detail.Source.Should().Be(OnBoardSource.Algorithm);
            detail.Algorithm.Should().Be(AidAlgorithm.Loop);
            detail.Device.Should().BeNull();
        }
    }

    [Fact]
    public async Task WidgetSummary_Handler_RedactsTheCategoriesTheCallerLacks()
    {
        var service = new Mock<IWidgetSummaryService>();
        service
            .Setup(s => s.GetSummaryAsync(
                It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<SummaryAlarmViewer?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Summary());

        var context = ContextWith(Granted(Scope.GlucoseRead));
        context.HttpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            SubjectId = Guid.NewGuid(),
        };

        var controller = new SummaryController(service.Object, NullLogger<SummaryController>.Instance)
        {
            ControllerContext = context,
        };

        var result = await controller.GetSummary();

        var data = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<V4SummaryResponse>().Subject;
        data.Current.Should().NotBeNull();
        data.Iob.Should().Be(0);
        data.Alarm.Should().BeNull();
    }

    // ── Current therapy state ───────────────────────────────────────────────────────────────

    private static CurrentTherapyStateResponse TherapyState() => new()
    {
        CurrentPumpMode = PumpModeState.Manual,
        PumpModeStartMills = 1_000,
        PumpValuesMills = 3_000,
        PumpLastReportedMills = 2_000,
        SensitivityPercent = 90,
        Reservoir = 42,
        PumpBatteryPercent = 80,
        PumpBatteryVoltage = 1.4,
        LinkBatteryVoltage = 2.9,
        TransmitterBatteryPercent = 71,
        TransmitterBatteryMills = 4_000,
        SensorLifeLeftMinutes = 6_240,
        SensorLifeLeftMills = 5_000,
        Thresholds = new ChartThresholdsDto { Low = 70, High = 180, TargetLow = 90, TargetHigh = 140 },
    };

    [Fact]
    public void CurrentTherapyState_DevicesOnlyGrant_DropsTheSensitivity()
    {
        var data = CurrentTherapyStateReadScopeGuard.Redact(TherapyState(), Granted(Scope.DevicesRead));

        data.CurrentPumpMode.Should().Be(PumpModeState.Manual);
        data.PumpModeStartMills.Should().Be(1_000);
        data.PumpValuesMills.Should().Be(3_000);
        data.PumpLastReportedMills.Should().Be(2_000);
        data.Reservoir.Should().Be(42);
        data.PumpBatteryPercent.Should().Be(80);
        data.PumpBatteryVoltage.Should().Be(1.4);
        data.LinkBatteryVoltage.Should().Be(2.9);
        data.TransmitterBatteryPercent.Should().Be(71);
        data.TransmitterBatteryMills.Should().Be(4_000);
        data.SensorLifeLeftMinutes.Should().Be(6_240);
        data.SensorLifeLeftMills.Should().Be(5_000);
        data.SensitivityPercent.Should().BeNull();
    }

    [Fact]
    public void CurrentTherapyState_TherapyOnlyGrant_DropsThePumpReadings()
    {
        var data = CurrentTherapyStateReadScopeGuard.Redact(TherapyState(), Granted(Scope.TherapyRead));

        data.SensitivityPercent.Should().Be(90);
        data.CurrentPumpMode.Should().BeNull();
        data.PumpModeStartMills.Should().BeNull();
        data.PumpValuesMills.Should().BeNull();
        data.PumpLastReportedMills.Should().BeNull();
        data.Reservoir.Should().BeNull();
        data.PumpBatteryPercent.Should().BeNull();
        data.ReservoirMills.Should().BeNull();
        data.PumpBatteryPercentMills.Should().BeNull();
        data.PumpBatteryVoltage.Should().BeNull();
        data.LinkBatteryVoltage.Should().BeNull();
        data.TransmitterBatteryPercent.Should().BeNull();
        data.TransmitterBatteryMills.Should().BeNull();
        data.SensorLifeLeftMinutes.Should().BeNull();
        data.SensorLifeLeftMills.Should().BeNull();
    }

    [Fact]
    public void CurrentTherapyState_Thresholds_FollowGlucose()
    {
        var withGlucose = CurrentTherapyStateReadScopeGuard.Redact(
            TherapyState(), Granted(Scope.GlucoseRead));
        withGlucose.Thresholds.Should().Be(new ChartThresholdsDto { Low = 70, High = 180 }, "the target lines are the profile's");

        var withTherapy = CurrentTherapyStateReadScopeGuard.Redact(
            TherapyState(), Granted(Scope.GlucoseRead, Scope.TherapyRead));
        withTherapy.Thresholds.Should().Be(TherapyState().Thresholds);

        var withoutGlucose = CurrentTherapyStateReadScopeGuard.Redact(
            TherapyState(), Granted(Scope.TherapyRead, Scope.DevicesRead));
        withoutGlucose.Thresholds.Should().Be(new ChartThresholdsDto());
    }

    [Fact]
    public void CurrentTherapyState_GlucoseOnlyGrant_KeepsOnlyTheThresholds()
    {
        var data = CurrentTherapyStateReadScopeGuard.Redact(TherapyState(), Granted(Scope.GlucoseRead));

        data.Thresholds.Should().Be(new ChartThresholdsDto { Low = 70, High = 180 });
        data.CurrentPumpMode.Should().BeNull();
        data.Reservoir.Should().BeNull();
        data.PumpBatteryPercent.Should().BeNull();
        data.ReservoirMills.Should().BeNull();
        data.PumpBatteryPercentMills.Should().BeNull();
        data.PumpBatteryVoltage.Should().BeNull();
        data.SensitivityPercent.Should().BeNull();
    }

    /// <summary>
    /// The sidebar sparkline takes its thresholds from this endpoint, so a caller who can read the
    /// glucose series (a share link, a guest, the Viewer role) must be admitted to read them.
    /// </summary>
    [Fact]
    public void CurrentTherapyState_AdmitsAGlucoseOnlyCaller()
    {
        CurrentTherapyStateReadScopeGuard.AdmissionScopes.Should().BeEquivalentTo(new[]
        {
            Scope.GlucoseRead,
            Scope.DevicesRead,
            Scope.TherapyRead,
        });
    }

    /// <summary>
    /// The Viewer role holds glucose and reports only, so it is admitted for the thresholds but the therapy target, and
    /// reaches neither the device nor the therapy fields.
    /// </summary>
    [Fact]
    public void CurrentTherapyState_ViewerScopes_SeeOnlyTheGlucoseThresholds()
    {
        var viewer = Scope.NormalizeMemberPermissions(
            RoleSeeds.Permissions[RoleSeeds.Viewer]);

        CurrentTherapyStateReadScopeGuard.AdmissionScopes
            .Should().Contain(s => Scope.Satisfies(viewer, s));

        var data = CurrentTherapyStateReadScopeGuard.Redact(TherapyState(), viewer);
        data.Thresholds.Should().Be(TherapyState().Thresholds with { TargetLow = null, TargetHigh = null });
        data.CurrentPumpMode.Should().BeNull();
        data.Reservoir.Should().BeNull();
        data.SensitivityPercent.Should().BeNull();
    }

    [Fact]
    public void CurrentTherapyState_GateMatchesItsGuard()
    {
        var gate = GateOn<CurrentTherapyStateController>(
            nameof(CurrentTherapyStateController.GetCurrentTherapyState));

        gate!.RequiresAll.Should().BeFalse("holding one category must admit the caller");
        gate.RequiredScopes.Should().BeEquivalentTo(CurrentTherapyStateReadScopeGuard.AdmissionScopes);
    }

    [Fact]
    public async Task CurrentTherapyState_Handler_RedactsTheCategoriesTheCallerLacks()
    {
        var stateSpans = new Mock<IStateSpanService>();
        stateSpans.Setup(s => s.GetStateSpansAsync(
                StateSpanCategory.PumpMode, It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), true, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = nameof(PumpModeState.Manual),
                StartTimestamp = DateTime.UtcNow.AddHours(-1),
            }]);

        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity.Setup(s => s.GetCurrentSensitivityPercentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(90);

        var pumps = new Mock<IPumpSnapshotRepository>();
        pumps.Setup(r => r.GetLatestAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 42 });

        var sensorReports = new Mock<ISensorStateReportRepository>(MockBehavior.Strict);

        var controller = new CurrentTherapyStateController(
            stateSpans.Object, sensitivity.Object, pumps.Object, sensorReports.Object,
            Mock.Of<ITargetRangeResolver>(), InsulinDeliveryReaders.Over())
        {
            ControllerContext = ContextWith(Granted(Scope.TherapyRead)),
        };

        var result = await controller.GetCurrentTherapyState();

        var data = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CurrentTherapyStateResponse>().Subject;
        data.SensitivityPercent.Should().Be(90);
        data.CurrentPumpMode.Should().BeNull();
        data.PumpModeStartMills.Should().BeNull();
        data.PumpValuesMills.Should().BeNull();
        data.PumpLastReportedMills.Should().BeNull();
        data.Reservoir.Should().BeNull();
        stateSpans.Verify(s => s.GetStateSpansAsync(
            It.IsAny<StateSpanCategory?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
            It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CurrentTherapyState_Handler_GlucoseOnlyCaller_GetsTheThresholdsAlone()
    {
        var stateSpans = new Mock<IStateSpanService>();
        stateSpans.Setup(s => s.GetStateSpansAsync(
                StateSpanCategory.PumpMode, It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), true, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StateSpan
            {
                Category = StateSpanCategory.PumpMode,
                State = nameof(PumpModeState.Manual),
                StartTimestamp = DateTime.UtcNow.AddHours(-1),
            }]);

        var sensitivity = new Mock<ISensitivityResolver>();
        sensitivity.Setup(s => s.GetCurrentSensitivityPercentAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(90);

        var pumps = new Mock<IPumpSnapshotRepository>();
        pumps.Setup(r => r.GetLatestAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PumpSnapshot { Reservoir = 42, BatteryPercent = 80, BatteryVoltage = 1.4, Timestamp = DateTime.UtcNow });

        var sensorReports = new Mock<ISensorStateReportRepository>(MockBehavior.Strict);

        var controller = new CurrentTherapyStateController(
            stateSpans.Object, sensitivity.Object, pumps.Object, sensorReports.Object,
            Mock.Of<ITargetRangeResolver>(), InsulinDeliveryReaders.Over())
        {
            ControllerContext = ContextWith(Granted(Scope.GlucoseRead)),
        };

        var result = await controller.GetCurrentTherapyState();

        var data = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<CurrentTherapyStateResponse>().Subject;
        data.Thresholds.Should().NotBe(new ChartThresholdsDto());
        data.CurrentPumpMode.Should().BeNull();
        data.SensitivityPercent.Should().BeNull();
        data.Reservoir.Should().BeNull();
        data.PumpBatteryPercent.Should().BeNull();
        data.ReservoirMills.Should().BeNull();
        data.PumpBatteryPercentMills.Should().BeNull();
        data.PumpBatteryVoltage.Should().BeNull();
    }

    // ── Multi-period statistics ─────────────────────────────────────────────────────────────

    private static PeriodStatistics PeriodWithTreatments(int days) => new()
    {
        PeriodDays = days,
        Analytics = new GlucoseAnalytics
        {
            BasicStats = new BasicGlucoseStats { Count = 500, Mean = 7.4, Median = 7.1 },
            TimeInRange = new TimeInRangeMetrics { Percentages = new TimeInRangePercentages { Low = 4.5 } },
            GlycemicVariability = new GlycemicVariability { CoefficientOfVariation = 31.5, StandardDeviation = 2.3 },
            DataQuality = new DataQuality
            {
                TotalReadings = 500,
                MissingReadings = 12,
                DataCompleteness = 97.5,
                CgmActivePercent = 95.5,
                GapAnalysis = new GapAnalysis { LongestGap = 45, AverageGap = 20 },
                NoiseLevel = 0.25,
                CalibrationEvents = 4,
                SensorWarmups = 3,
            },
            Reliability = new StatisticReliability { MeetsReliabilityCriteria = true, DaysOfData = days, ReadingCount = 500 },
            Time = new AnalysisTime { Start = 1_000, End = 2_000, TimeOfAnalysis = 3_000 },
            ClinicalAssessment = new ClinicalTargetAssessment { TargetsMet = 2, TotalTargets = 5 },
        },
        TreatmentSummary = new TreatmentSummary(),
        InsulinDelivery = new InsulinDeliveryStatistics(),
        HasSufficientData = true,
        EntryCount = 12,
        TreatmentCount = 2,
    };

    private static MultiPeriodStatistics AllPeriodsWithTreatments() => new()
    {
        LastDay = PeriodWithTreatments(1),
        Last3Days = PeriodWithTreatments(3),
        LastWeek = PeriodWithTreatments(7),
        Last14Days = PeriodWithTreatments(14),
        LastMonth = PeriodWithTreatments(30),
        Last90Days = PeriodWithTreatments(90),
    };

    [Fact]
    public void MultiPeriod_GlucoseOnlyGrant_DropsTreatmentFieldsFromACopy()
    {
        var cached = AllPeriodsWithTreatments();

        var redacted = StatisticsReadScopeGuard.Redact(cached, Granted(Scope.GlucoseRead), isShare: false);

        var periods = new[] { redacted.LastDay, redacted.Last3Days, redacted.LastWeek, redacted.Last14Days, redacted.LastMonth, redacted.Last90Days };
        periods.Should().OnlyContain(p =>
            p.TreatmentSummary == null && p.InsulinDelivery == null && p.TreatmentCount == null
            && p.Analytics != null && p.EntryCount == 12 && p.HasSufficientData);
        cached.LastDay.TreatmentSummary.Should().NotBeNull("the cached instance is shared by every reader");
        cached.Last90Days.InsulinDelivery.Should().NotBeNull();
        cached.LastWeek.TreatmentCount.Should().Be(2);
    }

    [Fact]
    public void MultiPeriod_TreatmentsGrant_KeepsTreatmentFields()
    {
        var cached = AllPeriodsWithTreatments();

        var result = StatisticsReadScopeGuard.Redact(cached, Granted(Scope.GlucoseRead, Scope.TreatmentsReadWrite), isShare: false);

        result.LastDay.TreatmentSummary.Should().NotBeNull();
        result.LastDay.InsulinDelivery.Should().NotBeNull();
        result.LastDay.TreatmentCount.Should().Be(2);
    }

    [Fact]
    public void MultiPeriod_GlucoseOnlyGrant_KeepsTheTimeZoneReasonOfEachPeriod()
    {
        var cached = AllPeriodsWithTreatments();
        foreach (var period in Periods(cached))
            period.Analytics!.TimeZoneUnavailableReason = TimeZoneUnavailableReason.NotConfigured;

        var redacted = StatisticsReadScopeGuard.Redact(cached, Granted(Scope.GlucoseRead), isShare: false);

        Periods(redacted).Should().OnlyContain(p =>
            p.Analytics!.TimeZoneUnavailableReason == TimeZoneUnavailableReason.NotConfigured);
    }

    [Fact]
    public void MultiPeriod_ReportsReadGrant_KeepsTreatmentAggregates()
    {
        var cached = AllPeriodsWithTreatments();

        var result = StatisticsReadScopeGuard.Redact(cached, Granted(Scope.ReportsRead), isShare: false);

        Periods(result).Should().OnlyContain(p =>
            p.TreatmentSummary != null && p.InsulinDelivery != null && p.TreatmentCount == 2);
    }

    [Theory]
    [InlineData(Scope.GlucoseRead, false)]
    [InlineData(Scope.ReportsRead, true)]
    [InlineData(Scope.TreatmentsRead, true)]
    [InlineData(Scope.TreatmentsReadWrite, true)]
    public void AllowsTreatmentAggregates_NeedsReportsOrTreatmentsRead(string scope, bool expected)
    {
        StatisticsReadScopeGuard.AllowsTreatmentAggregates(Granted(scope)).Should().Be(expected);
    }

    [Fact]
    public void Statistics_PeriodsAndPunchCardAdmitGlucoseOrReportsRead()
    {
        StatisticsReadScopeGuard.AdmissionScopes.Should().BeEquivalentTo([Scope.GlucoseRead, Scope.ReportsRead]);

        foreach (var action in new[] { nameof(StatisticsController.GetMultiPeriodStatistics), nameof(StatisticsController.GetPunchCardData) })
        {
            var gate = GateOn<StatisticsController>(action)!;
            gate.RequiredScopes.Should().BeEquivalentTo(StatisticsReadScopeGuard.AdmissionScopes);
            gate.RequiresAll.Should().BeFalse("holding either scope must admit the caller");
        }
    }

    private static PeriodStatistics[] Periods(MultiPeriodStatistics data) =>
        [data.LastDay, data.Last3Days, data.LastWeek, data.Last14Days, data.LastMonth, data.Last90Days];

    [Fact]
    public void MultiPeriod_GlucoseOnlyGrant_NarrowsTreatmentsAndWarmupsTogetherFromACopy()
    {
        var cached = AllPeriodsWithTreatments();

        var redacted = StatisticsReadScopeGuard.Redact(cached, Granted(Scope.GlucoseRead), isShare: false);

        Periods(redacted).Should().OnlyContain(p =>
            p.Analytics!.DataQuality.SensorWarmups == null
            && p.TreatmentSummary == null && p.InsulinDelivery == null && p.TreatmentCount == null);
        foreach (var (narrowed, original) in Periods(redacted).Zip(Periods(cached)))
        {
            narrowed.Analytics.Should().BeEquivalentTo(
                original.Analytics, o => o.Excluding(a => a!.DataQuality.SensorWarmups));
        }
        Periods(cached).Should().OnlyContain(p =>
            p.Analytics!.DataQuality.SensorWarmups == 3 && p.TreatmentSummary != null && p.TreatmentCount == 2);
    }

    [Fact]
    public void GlucoseAnalytics_CarriesOnlyThePropertiesTheGuardCopies()
    {
        PropertyNames<GlucoseAnalytics>().Should().BeEquivalentTo(
        [
            nameof(GlucoseAnalytics.BasicStats),
            nameof(GlucoseAnalytics.TimeInRange),
            nameof(GlucoseAnalytics.GlycemicVariability),
            nameof(GlucoseAnalytics.DataQuality),
            nameof(GlucoseAnalytics.Reliability),
            nameof(GlucoseAnalytics.Time),
            nameof(GlucoseAnalytics.ClinicalAssessment),
            nameof(GlucoseAnalytics.TimeZoneUnavailableReason),
        ]);
    }

    [Fact]
    public void DataQuality_CarriesOnlyThePropertiesTheGuardCopies()
    {
        PropertyNames<DataQuality>().Should().BeEquivalentTo(
        [
            nameof(DataQuality.TotalReadings),
            nameof(DataQuality.MissingReadings),
            nameof(DataQuality.DataCompleteness),
            nameof(DataQuality.CgmActivePercent),
            nameof(DataQuality.GapAnalysis),
            nameof(DataQuality.NoiseLevel),
            nameof(DataQuality.CalibrationEvents),
            nameof(DataQuality.SensorWarmups),
        ]);
    }

    [Fact]
    public void PeriodStatistics_CarriesOnlyThePropertiesTheGuardCopies()
    {
        PropertyNames<PeriodStatistics>().Should().BeEquivalentTo(
        [
            nameof(PeriodStatistics.PeriodDays),
            nameof(PeriodStatistics.StartDate),
            nameof(PeriodStatistics.EndDate),
            nameof(PeriodStatistics.Analytics),
            nameof(PeriodStatistics.TreatmentSummary),
            nameof(PeriodStatistics.InsulinDelivery),
            nameof(PeriodStatistics.HasSufficientData),
            nameof(PeriodStatistics.Gmi),
            nameof(PeriodStatistics.Reliability),
            nameof(PeriodStatistics.EntryCount),
            nameof(PeriodStatistics.TreatmentCount),
            nameof(PeriodStatistics.WithheldParts),
        ]);
    }

    [Theory]
    [InlineData(Scope.GlucoseRead, new[] { StatisticsPart.Treatments, StatisticsPart.SensorWarmups })]
    [InlineData(Scope.ReportsRead, new[] { StatisticsPart.SensorWarmups })]
    [InlineData(Scope.FullAccess, new StatisticsPart[0])]
    public void MultiPeriod_AMembersPeriods_NameWhatTheirScopesLeaveOut(string scope, StatisticsPart[] withheld)
    {
        var cached = AllPeriodsWithTreatments();
        var result = StatisticsReadScopeGuard.Redact(cached, Granted(scope), isShare: false);

        Periods(result).Should().OnlyContain(p => p.WithheldParts.SequenceEqual(withheld));
        Periods(cached).Should().OnlyContain(p => p.WithheldParts.Count == 0, "the cached instance is shared by every reader");
    }

    /// <summary>The periods of a tenant that has no rows in the categories named.</summary>
    private static MultiPeriodStatistics WithoutRowsOf(bool glucose, bool treatments)
    {
        PeriodStatistics Period(int days)
        {
            var period = PeriodWithTreatments(days);
            if (glucose)
            {
                period.Analytics = null;
                period.HasSufficientData = false;
                period.EntryCount = 0;
            }
            if (treatments)
            {
                period.TreatmentSummary = null;
                period.InsulinDelivery = null;
                period.TreatmentCount = 0;
            }
            return period;
        }

        return new MultiPeriodStatistics
        {
            LastDay = Period(1),
            Last3Days = Period(3),
            LastWeek = Period(7),
            Last14Days = Period(14),
            LastMonth = Period(30),
            Last90Days = Period(90),
        };
    }

    [Theory]
    [InlineData(new[] { Scope.GlucoseRead }, new[] { StatisticsPart.Treatments, StatisticsPart.SensorWarmups })]
    [InlineData(new[] { Scope.GlucoseRead, Scope.ReportsRead }, new[] { StatisticsPart.Treatments, StatisticsPart.SensorWarmups })]
    [InlineData(new[] { Scope.ReportsRead }, new[] { StatisticsPart.Glucose, StatisticsPart.Treatments, StatisticsPart.SensorWarmups })]
    [InlineData(new[] { Scope.ReportsRead, Scope.TreatmentsRead }, new[] { StatisticsPart.Glucose, StatisticsPart.SensorWarmups })]
    [InlineData(new[] { Scope.ReportsRead, Scope.DevicesRead }, new[] { StatisticsPart.Glucose, StatisticsPart.Treatments })]
    [InlineData(new[] { Scope.GlucoseRead, Scope.TreatmentsRead }, new[] { StatisticsPart.SensorWarmups })]
    public void MultiPeriod_ASharesPeriods_NameTheCategoriesItDoesNotShow(string[] scopes, StatisticsPart[] withheld)
    {
        var result = StatisticsReadScopeGuard.Redact(AllPeriodsWithTreatments(), Granted(scopes), isShare: true);

        foreach (var period in Periods(result))
        {
            var glucose = !withheld.Contains(StatisticsPart.Glucose);
            var treatments = !withheld.Contains(StatisticsPart.Treatments);

            period.WithheldParts.Should().Equal(withheld);
            period.EntryCount.HasValue.Should().Be(glucose);
            (period.Analytics is not null).Should().Be(glucose);
            period.HasSufficientData.Should().Be(glucose);
            (period.InsulinDelivery is not null).Should().Be(treatments);
            (period.TreatmentSummary is not null).Should().Be(treatments);
            period.TreatmentCount.HasValue.Should().Be(treatments);
        }
    }

    [Theory]
    [InlineData(Scope.GlucoseRead, false, true)]
    [InlineData(Scope.ReportsRead, true, true)]
    public void MultiPeriod_AShare_CannotTellACategoryWithRowsFromOneWithout(string scope, bool glucose, bool treatments)
    {
        var full = StatisticsReadScopeGuard.Redact(AllPeriodsWithTreatments(), Granted(scope), isShare: true);
        var empty = StatisticsReadScopeGuard.Redact(WithoutRowsOf(glucose, treatments), Granted(scope), isShare: true);

        full.Should().BeEquivalentTo(empty);
    }

    private static IEnumerable<string> PropertyNames<T>() => typeof(T).GetProperties().Select(p => p.Name);

    [Fact]
    public void MultiPeriod_DevicesGrant_KeepsSensorWarmupsAndNarrowsTreatments()
    {
        var cached = AllPeriodsWithTreatments();

        var result = StatisticsReadScopeGuard.Redact(cached, Granted(Scope.GlucoseRead, Scope.DevicesRead), isShare: false);

        Periods(result).Should().OnlyContain(p =>
            p.Analytics!.DataQuality.SensorWarmups == 3
            && p.TreatmentSummary == null && p.InsulinDelivery == null && p.TreatmentCount == null);
    }

    [Fact]
    public void MultiPeriod_TreatmentsGrantWithoutDevices_WithholdsOnlySensorWarmups()
    {
        var cached = AllPeriodsWithTreatments();

        var result = StatisticsReadScopeGuard.Redact(cached, Granted(Scope.GlucoseRead, Scope.TreatmentsRead), isShare: false);

        Periods(result).Should().OnlyContain(p =>
            p.Analytics!.DataQuality.SensorWarmups == null
            && p.TreatmentSummary != null && p.InsulinDelivery != null && p.TreatmentCount == 2);
    }

    [Fact]
    public void MultiPeriod_BothGrants_ReturnsTheCachedInstance()
    {
        var cached = AllPeriodsWithTreatments();

        var result = StatisticsReadScopeGuard.Redact(
            cached, Granted(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead), isShare: false);

        result.Should().BeSameAs(cached);
    }

    [Fact]
    public void MultiPeriod_APeriodWithoutAnalytics_StaysWithoutAnalytics()
    {
        var cached = new MultiPeriodStatistics
        {
            LastDay = new PeriodStatistics { PeriodDays = 1, Analytics = null },
            Last3Days = new PeriodStatistics { PeriodDays = 3 },
            LastWeek = new PeriodStatistics { PeriodDays = 7 },
            Last14Days = new PeriodStatistics { PeriodDays = 14 },
            LastMonth = new PeriodStatistics { PeriodDays = 30 },
            Last90Days = new PeriodStatistics { PeriodDays = 90 },
        };

        var redacted = StatisticsReadScopeGuard.Redact(cached, Granted(Scope.GlucoseRead), isShare: false);

        redacted.LastDay.Analytics.Should().BeNull();
    }

    // ── AID system metrics ──────────────────────────────────────────────────────────────────

    private static AidSystemMetrics EveryAidFigure() => new()
    {
        CgmDeviceNames = "Dexcom G7",
        PumpDeviceNames = "Omnipod 5",
        PumpUsePercent = 98,
        AidActivePercent = 91,
        CgmActivePercent = 95,
        TargetLow = 80,
        TargetHigh = 140,
        SiteChangeCount = 3,
        Segments = [new AidTimeSegment { Algorithm = AidAlgorithm.Trio, DurationHours = 24 }],
        TimeZoneUnavailableReason = TimeZoneUnavailableReason.NotConfigured,
    };

    [Fact]
    public void AidSystemMetrics_EveryCategory_KeepsEveryFigure()
    {
        var redacted = AidSystemMetricsReadScopeGuard.Redact(
            EveryAidFigure(),
            Granted(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.TherapyRead));

        redacted.Should().BeEquivalentTo(EveryAidFigure());
    }

    [Fact]
    public void AidSystemMetrics_WithholdingEveryCategory_LeavesNothingButTheAllowlist()
    {
        RedactionCoverage.AssertWithheld(
            AidSystemMetricsReadScopeGuard.Redact(RedactionCoverage.Populated<AidSystemMetrics>(), Granted()),
            [typeof(AidSystemMetrics)],
            ["AidSystemMetrics.TimeZoneUnavailableReason", "AidSystemMetrics.RangeOutsideHistory", "AidSystemMetrics.HistoryWindowHours"]);
    }

    [Theory]
    [InlineData(Scope.GlucoseRead)]
    [InlineData(Scope.TreatmentsRead)]
    [InlineData(Scope.DevicesRead)]
    [InlineData(Scope.TherapyRead)]
    public void AidSystemMetrics_WithoutOneCategory_WithholdsOnlyTheFiguresDrawnFromIt(string missing)
    {
        string[] every = [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.TherapyRead];

        var redacted = AidSystemMetricsReadScopeGuard.Redact(
            EveryAidFigure(), Granted([.. every.Where(s => s != missing)]));

        var loopActivity = missing is Scope.TreatmentsRead or Scope.DevicesRead;
        (redacted.CgmActivePercent is null).Should().Be(missing == Scope.GlucoseRead);
        (redacted.AidActivePercent is null).Should().Be(loopActivity);
        (redacted.PumpUsePercent is null).Should().Be(loopActivity);
        (redacted.Segments.Count == 0).Should().Be(loopActivity);
        (redacted.TargetLow is null && redacted.TargetHigh is null).Should().Be(missing == Scope.TherapyRead);
        (redacted.SiteChangeCount is null && redacted.CgmDeviceNames is null && redacted.PumpDeviceNames is null)
            .Should().Be(missing == Scope.DevicesRead);
    }

    private static ReportAnalysisResult RangeAnalytics() => new()
    {
        PersonalRange = new PersonalRangeTimeInRange
        {
            InRangePercent = 80,
            Entries = [new TargetRangeEntry { Time = "00:00", Low = 80, High = 140 }],
        },
        PersonalTargetSteps = [new PersonalTargetStep { StartSeconds = 0, Low = 80, High = 140 }],
        ContributingDevices = [new ContributingDevice { Name = "Dexcom G7", ReadingCount = 12 }],
    };

    [Fact]
    public void RangeAnalytics_WithTherapyRead_KeepsThePersonalTarget()
    {
        var redacted = RangeAnalyticsReadScopeGuard.Redact(RangeAnalytics(), Granted(Scope.ReportsRead, Scope.TherapyRead));

        redacted.PersonalRange!.Entries.Should().HaveCount(1);
        redacted.PersonalTargetSteps.Should().HaveCount(1);
    }

    [Fact]
    public void RangeAnalytics_WithoutTherapyRead_WithholdsTheTargetScheduleInBothFields()
    {
        var redacted = RangeAnalyticsReadScopeGuard.Redact(
            RangeAnalytics(), Granted(Scope.ReportsRead, Scope.GlucoseRead));

        redacted.PersonalRange.Should().BeNull();
        redacted.PersonalTargetSteps.Should().BeEmpty();
        redacted.ContributingDevices.Should().HaveCount(1, "only the therapy setting is withheld");
    }

    // ── Loop Analysis ───────────────────────────────────────────────────────────────────────

    private static readonly string[] AllLoopAnalysisCategories =
        [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead, Scope.DevicesRead];

    private static LoopAnalysisAggregate Aggregate(double value) => new() { P50 = value, Mean = value, N = 1 };

    private static DailyProfileRange DailyProfileRange() => new()
    {
        Slots =
        [
            new DailyProfileSlot
            {
                Glucose = Aggregate(120),
                ScheduledBasal = Aggregate(1),
                DeliveredBasal = Aggregate(1.5),
                NetLoopCorrection = new NetLoopCorrectionAggregate { Mean = 0.5, Rate = Aggregate(0.5) },
                ManualTemp = Aggregate(0),
                Suspend = Aggregate(0),
                Inferred = Aggregate(0),
                Iob = Aggregate(2),
                IobSource = IobCobSource.Device,
                Cob = Aggregate(10),
                CobSource = IobCobSource.Calculated,
                ManualBoluses = new DailyProfileEventSeries { MeanPerDay = 1, N = 1 },
                Carbs = new DailyProfileEventSeries { MeanPerDay = 10, N = 1 },
                TargetLow = 90,
                TargetHigh = 140,
            },
        ],
        HourlyNetLoopCorrection = [new LoopAnalysisHourlyValue { Hour = 0, Mean = 0.5, N = 1 }],
        Days =
        [
            new DailyProfileDay
            {
                Date = "2024-06-03",
                Coverage = new DailyProfileDayCoverage
                {
                    Analysed = "a", Glucose = "g", ScheduledBasal = "s", DeliveredBasal = "d",
                    NetLoopCorrection = "n", IobCob = "i",
                },
                NetLoopCorrection = 12,
                TotalInsulin = 40,
                DeliveredBasal = 20,
                AutomaticBolus = 5,
                ManualBolus = 15,
            },
        ],
        Summary = new DailyProfileSummary
        {
            DaysWithData = 1,
            DeliveredToScheduledRatio = 1.2,
            NetLoopCorrectionPerDay = 12,
            NetLoopCorrectionTddPercent = 30,
            NetLoopCorrectionDays = 1,
            Insulin = new DailyInsulinSummary { Total = Aggregate(40), DeliveredBasal = 20 },
        },
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoopAnalysis_TheExerciseCounts_NeedTreatments(bool treatments)
    {
        var response = new LoopAnalysisResponse
        {
            AppliedExercise = new AppliedExerciseAdjustments { MarkedTemporaryTargets = 1, MarkedOverrides = 2, ClearedOverrides = 3 },
        };

        var data = LoopAnalysisReadScopeGuard.Redact(
            response, Granted([Scope.ReportsRead, .. treatments ? new[] { Scope.TreatmentsRead } : []]));

        data.AppliedExercise.Should().BeEquivalentTo(treatments
            ? new AppliedExerciseAdjustments { MarkedTemporaryTargets = 1, MarkedOverrides = 2, ClearedOverrides = 3 }
            : new AppliedExerciseAdjustments());
    }

    private static DailyProfileResponse DailyProfile() => new()
    {
        Primary = DailyProfileRange(),
        Comparison = DailyProfileRange(),
        ProfileNames = ["Default"],
    };

    private static readonly LoopAnalysisSeries[] TreatmentSeries =
    [
        LoopAnalysisSeries.DeliveredBasal, LoopAnalysisSeries.NetLoopCorrection,
        LoopAnalysisSeries.NetLoopCorrectionComponents, LoopAnalysisSeries.HourlyNetLoopCorrection,
        LoopAnalysisSeries.Iob, LoopAnalysisSeries.Cob, LoopAnalysisSeries.ManualBoluses, LoopAnalysisSeries.Carbs,
        LoopAnalysisSeries.InsulinSummary, LoopAnalysisSeries.NetLoopCorrectionSummary,
    ];

    private static readonly LoopAnalysisSeries[] ScheduleSeries =
        [LoopAnalysisSeries.ScheduledBasal, LoopAnalysisSeries.Target, LoopAnalysisSeries.DeliveredToScheduledRatio];

    public static TheoryData<string[], LoopAnalysisSeries[]> LoopAnalysisScopeCombinations => new()
    {
        { AllLoopAnalysisCategories, [] },
        { [Scope.GlucoseRead], [.. TreatmentSeries, .. ScheduleSeries, LoopAnalysisSeries.ProfileNames] },
        { [Scope.GlucoseRead, Scope.TreatmentsRead], [.. ScheduleSeries, LoopAnalysisSeries.ProfileNames] },
        { [Scope.GlucoseRead, Scope.TherapyRead], [.. TreatmentSeries, .. ScheduleSeries] },
        { [Scope.TreatmentsRead, Scope.TherapyRead], [LoopAnalysisSeries.Glucose] },
        { [], [LoopAnalysisSeries.Glucose, .. TreatmentSeries, .. ScheduleSeries, LoopAnalysisSeries.ProfileNames] },
    };

    [Theory]
    [MemberData(nameof(LoopAnalysisScopeCombinations))]
    public void LoopAnalysis_WithheldSeries_ListExactlyWhatIsEmptied(string[] scopes, LoopAnalysisSeries[] expected)
    {
        var data = LoopAnalysisReadScopeGuard.Redact(DailyProfile(), Granted(scopes));

        data.WithheldSeries.Should().BeEquivalentTo(expected);
        (data.ProfileNames.Count == 0).Should().Be(expected.Contains(LoopAnalysisSeries.ProfileNames));
        foreach (var range in new[] { data.Primary, data.Comparison! })
        {
            var slot = range.Slots.Single();
            var day = range.Days.Single();
            bool Withheld(LoopAnalysisSeries series) => expected.Contains(series);

            (slot.Glucose is null).Should().Be(Withheld(LoopAnalysisSeries.Glucose));
            (day.Coverage.Glucose is null).Should().Be(Withheld(LoopAnalysisSeries.Glucose));
            (slot.ScheduledBasal is null).Should().Be(Withheld(LoopAnalysisSeries.ScheduledBasal));
            (day.Coverage.ScheduledBasal is null).Should().Be(Withheld(LoopAnalysisSeries.ScheduledBasal));
            (slot.DeliveredBasal is null).Should().Be(Withheld(LoopAnalysisSeries.DeliveredBasal));
            (slot.NetLoopCorrection is null).Should().Be(Withheld(LoopAnalysisSeries.NetLoopCorrection));
            (slot.Inferred is null).Should().Be(Withheld(LoopAnalysisSeries.NetLoopCorrectionComponents));
            (range.HourlyNetLoopCorrection.Count == 0).Should().Be(Withheld(LoopAnalysisSeries.HourlyNetLoopCorrection));
            (slot.Iob is null).Should().Be(Withheld(LoopAnalysisSeries.Iob));
            (slot.Cob is null).Should().Be(Withheld(LoopAnalysisSeries.Cob));
            (slot.ManualBoluses is null).Should().Be(Withheld(LoopAnalysisSeries.ManualBoluses));
            (slot.Carbs is null).Should().Be(Withheld(LoopAnalysisSeries.Carbs));
            (slot.TargetLow is null).Should().Be(Withheld(LoopAnalysisSeries.Target));
            (range.Summary.Insulin is null).Should().Be(Withheld(LoopAnalysisSeries.InsulinSummary));
            (day.TotalInsulin is null).Should().Be(Withheld(LoopAnalysisSeries.InsulinSummary));
            (range.Summary.NetLoopCorrectionPerDay is null).Should().Be(Withheld(LoopAnalysisSeries.NetLoopCorrectionSummary));
            (range.Summary.NetLoopCorrectionDays is null).Should().Be(Withheld(LoopAnalysisSeries.NetLoopCorrectionSummary));
            (range.Summary.DeliveredToScheduledRatio is null).Should().Be(Withheld(LoopAnalysisSeries.DeliveredToScheduledRatio));
            day.Coverage.Analysed.Should().Be("a", "the masks a caller cannot read are dropped from its filter instead");
        }
    }

    [Fact]
    public void LoopAnalysis_WithholdingEveryCategory_LeavesNothingButTheAllowlist()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(RedactionCoverage.Populated<DailyProfileResponse>(), Granted());

        RedactionCoverage.AssertWithheld(
            data,
            [
                typeof(DailyProfileRange), typeof(DailyProfileSlot), typeof(DailyProfileDay),
                typeof(DailyProfileDayCoverage), typeof(DailyProfileSummary),
            ],
            [
                "DailyProfileRange.From", "DailyProfileRange.To", "DailyProfileRange.SlotMinutes",
                "DailyProfileRange.Slots", "DailyProfileRange.Days", "DailyProfileRange.Summary",
                "DailyProfileSlot.Slot", "DailyProfileSlot.MinuteOfDay",
                "DailyProfileDay.Date", "DailyProfileDay.DayOfWeek", "DailyProfileDay.Start", "DailyProfileDay.Complete",
                "DailyProfileDay.Coverage",
                "DailyProfileDayCoverage.Analysed",
                "DailyProfileSummary.DaysWithData",
            ]);
    }

    [Theory]
    [InlineData(new[] { Scope.GlucoseRead }, 1)]
    [InlineData(new[] { Scope.GlucoseRead, Scope.TreatmentsRead }, 2)]
    [InlineData(new[] { Scope.TreatmentsRead }, 1)]
    public void LoopAnalysis_DaysWithData_CountsOnlyTheDataTheCallerCanRead(string[] scopes, int expected)
    {
        var data = DailyProfile();
        var glucoseDay = data.Primary.Days.Single();
        glucoseDay.HasGlucose = true;
        data.Primary.Days.Add(new DailyProfileDay { Date = "2024-06-04", HasTreatments = true });
        data.Primary.Summary.DaysWithData = 2;

        LoopAnalysisReadScopeGuard.Redact(data, Granted([.. scopes, Scope.TherapyRead]))
            .Primary.Summary.DaysWithData.Should().Be(expected);
    }

    [Fact]
    public void LoopAnalysis_EverySeriesCanBeWithheld_ByExactlyOneTabOrTheEnvelope()
    {
        var byOwner = LoopAnalysisReadScopeGuard.PageResponses
            .ToDictionary(t => t.Name, t => LoopAnalysisReadScopeGuard.WithheldFrom(t, Granted()));
        byOwner["envelope"] = LoopAnalysisReadScopeGuard.WithheldEnvelope(Granted());

        foreach (var series in Enum.GetValues<LoopAnalysisSeries>())
            byOwner.Where(t => t.Value.Contains(series)).Select(t => t.Key)
                .Should().ContainSingle($"{series} is withheld by exactly one page or the envelope");
    }

    public static TheoryData<Type> LoopAnalysisPageResponses => [.. LoopAnalysisReadScopeGuard.PageResponses];

    [Theory]
    [MemberData(nameof(LoopAnalysisPageResponses))]
    public void LoopAnalysis_WithholdingEveryCategory_LeavesTheEnvelopeOnlyWhatItSaysOfTheRequest(Type response)
    {
        var populated = typeof(RedactionCoverage).GetMethod(nameof(RedactionCoverage.Populated))!
            .MakeGenericMethod(response).Invoke(null, null)!;
        var redacted = typeof(LoopAnalysisReadScopeGuard).GetMethod(nameof(LoopAnalysisReadScopeGuard.Redact))!
            .MakeGenericMethod(response).Invoke(null, [populated, Granted()])!;

        RedactionCoverage.AssertWithheld(
            redacted,
            [response],
            [
                .. new[]
                {
                    "Primary", "Comparison", "HistoryClamped", "RangeOutsideHistory", "NarrowerThanHistoryWindow", "TimeZoneUnavailableReason", "PrimaryRange",
                    "ComparisonRange", "AppliedFilters", "AppliedExercise", "IgnoredFilters", "WithheldSeries", "UnavailableFilters",
                    "Definition", "SlotMinutes", "BackToStartMgdl", "UnavailableAnchors", "WithheldReason", "Rules",
                    "MealAnnouncementRules",
                    "HistoryWindowHours", "Limits", "LoopGapMinutes", "ContextLookbackMs",
                }.Select(p => $"{response.Name}.{p}"),
            ]);
    }

    [Fact]
    public void LoopAnalysis_EveryModelEnumGoesOutByName()
    {
        var enums = typeof(LoopAnalysisResponse).Assembly.GetTypes()
            .Where(t => t.IsEnum && t.Namespace == typeof(LoopAnalysisResponse).Namespace)
            .ToList();

        enums.Should().NotBeEmpty();
        foreach (var type in enums)
            type.GetCustomAttribute<System.Text.Json.Serialization.JsonConverterAttribute>()?.ConverterType
                .Should().Be(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<>).MakeGenericType(type),
                    $"{type.Name} is read by name on the wire");
    }

    [Fact]
    public void LoopAnalysis_EveryRouteIsARegisteredTab()
    {
        var responses = typeof(LoopAnalysisController).GetMethods()
            .Where(m => m.GetCustomAttribute<HttpGetAttribute>() is not null)
            .Select(m => m.ReturnType.GetGenericArguments().Single().GetGenericArguments().Single());

        LoopAnalysisReadScopeGuard.PageResponses.Should().BeEquivalentTo(responses);
    }

    [Fact]
    public void LoopAnalysis_FullAccess_KeepsEverything()
    {
        var original = DailyProfile();
        var data = LoopAnalysisReadScopeGuard.Redact(original, Granted(AllLoopAnalysisCategories));

        data.Should().BeSameAs(original);
        data.WithheldSeries.Should().BeEmpty();
        data.Primary.Slots.Single().ScheduledBasal.Should().NotBeNull();
    }

    private static LoopAnalysisMasks EveryMask() => new()
    {
        ProfileName = "Default",
        ExcludeOverrides = true,
        ExcludeTemporaryTargets = true,
        ExcludeExercise = true,
        ExcludeIllness = true,
        ExcludeOpenLoop = true,
    };

    [Fact]
    public void LoopAnalysis_Filter_WithoutTherapy_IgnoresTheProfileName()
    {
        var masks = EveryMask();

        var ignored = LoopAnalysisReadScopeGuard.NarrowFilter(
            masks, Granted(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead));

        ignored.Should().Equal("profileName");
        masks.ProfileName.Should().BeNull();
        masks.ExcludeOverrides.Should().BeTrue();
    }

    [Fact]
    public void LoopAnalysis_Filter_WithoutTreatments_IgnoresTheTreatmentMasks()
    {
        var masks = EveryMask();

        var ignored = LoopAnalysisReadScopeGuard.NarrowFilter(
            masks, Granted(Scope.GlucoseRead, Scope.TherapyRead, Scope.DevicesRead));

        ignored.Should().Equal("excludeOverrides", "excludeTemporaryTargets", "excludeExercise", "excludeIllness");
        masks.ExcludeOverrides.Should().BeFalse();
        masks.ExcludeIllness.Should().BeFalse();
        masks.ExcludeOpenLoop.Should().BeTrue();
        masks.ProfileName.Should().Be("Default");
    }

    [Fact]
    public void LoopAnalysis_Filter_WithoutDevices_IgnoresTheOpenLoopMask()
    {
        var masks = EveryMask();

        var ignored = LoopAnalysisReadScopeGuard.NarrowFilter(
            masks, Granted(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead));

        ignored.Should().Equal("excludeOpenLoop");
        masks.ExcludeOpenLoop.Should().BeFalse();
    }

    [Fact]
    public void LoopAnalysis_Filter_WithEveryCategory_IgnoresNothing()
    {
        var masks = EveryMask();

        LoopAnalysisReadScopeGuard.NarrowFilter(masks, Granted(AllLoopAnalysisCategories)).Should().BeEmpty();
        masks.ProfileName.Should().Be("Default");
    }

    public static TheoryData<string[], string[]> LoopAnalysisUnavailableCombinations => new()
    {
        { AllLoopAnalysisCategories, [] },
        { [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead], ["profileName"] },
        { [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead], ["excludeOpenLoop"] },
        {
            [Scope.GlucoseRead],
            ["profileName", "excludeOverrides", "excludeTemporaryTargets", "excludeExercise", "excludeIllness", "excludeOpenLoop"]
        },
    };

    [Theory]
    [MemberData(nameof(LoopAnalysisUnavailableCombinations))]
    public void LoopAnalysis_UnavailableFilters_AreExactlyTheOnesNarrowingDrops(string[] scopes, string[] expected)
    {
        var granted = Granted(scopes);

        var unavailable = LoopAnalysisReadScopeGuard.UnavailableFilters(granted);

        unavailable.Select(f => f.Filter).Should().Equal(expected);
        LoopAnalysisReadScopeGuard.NarrowFilter(EveryMask(), granted).Should().Equal(expected);
    }

    [Fact]
    public void LoopAnalysis_Filter_WithNoCategory_LeavesNoMaskSet()
    {
        var masks = RedactionCoverage.Populated<LoopAnalysisMasks>();

        LoopAnalysisReadScopeGuard.NarrowFilter(masks, Granted());

        RedactionCoverage.AssertWithheld(masks, [typeof(LoopAnalysisMasks)], ["LoopAnalysisMasks.Days"]);
    }

    [Fact]
    public void LoopAnalysis_FilterNames_AreTheQueryParametersTheBinderReads()
    {
        var parameters = typeof(LoopAnalysisQuery).GetProperties()
            .Select(p => p.GetCustomAttribute<FromQueryAttribute>()?.Name)
            .OfType<string>()
            .ToHashSet();

        LoopAnalysisReadScopeGuard.FilterNames.Should().OnlyContain(
            name => parameters.Contains(name), "the response names filters by the parameter a client sends");
    }

    [Fact]
    public void LoopAnalysis_UnavailableFilters_NameTheScopeEachNeeds()
    {
        LoopAnalysisReadScopeGuard.UnavailableFilters(Granted())
            .ToDictionary(f => f.Filter, f => f.RequiredScope)
            .Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["profileName"] = Scope.TherapyRead,
                ["excludeOverrides"] = Scope.TreatmentsRead,
                ["excludeTemporaryTargets"] = Scope.TreatmentsRead,
                ["excludeExercise"] = Scope.TreatmentsRead,
                ["excludeIllness"] = Scope.TreatmentsRead,
                ["excludeOpenLoop"] = Scope.DevicesRead,
            });
    }

    [Fact]
    public void LoopAnalysis_GateIsReportsRead()
    {
        var gate = GateOn<LoopAnalysisController>(nameof(LoopAnalysisController.GetDailyProfile));

        gate!.RequiredScopes.Should().BeEquivalentTo([LoopAnalysisReadScopeGuard.AdmissionScope]);
        LoopAnalysisReadScopeGuard.AdmissionScope.Should().Be(Scope.ReportsRead);
    }

    // Noon in Sydney (UTC+10, no DST in June).
    private static readonly DateTime LoopAnalysisNow = new(2024, 6, 8, 2, 0, 0, DateTimeKind.Utc);

    private static (LoopAnalysisController Controller, Mock<ILoopAnalysisService> Service) LoopAnalysisHandler(
        IReadOnlySet<string> scopes, bool historyClamped = false, string query = "", string? timezone = "Australia/Sydney")
    {
        var service = new Mock<ILoopAnalysisService>();
        service
            .Setup(s => s.GetDailyProfileAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DailyProfile);
        service
            .Setup(s => s.GetPredictionAccuracyAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PredictionAccuracy);
        service
            .Setup(s => s.GetLoopHealthAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(LoopHealth);
        service.Setup(s => s.GetAppliedExerciseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new AppliedExerciseAdjustments());

        var context = ContextWith(scopes);
        context.HttpContext.Request.QueryString = new QueryString(query);
        var readContext = new Nocturne.Infrastructure.Data.Services.CategoryReadContext();
        if (historyClamped)
            readContext.ClampMemberHistory();
        context.HttpContext.RequestServices = new ServiceCollection()
            .AddSingleton<ICategoryReadContext>(readContext)
            .AddMvcCore().Services
            .BuildServiceProvider();

        var settings = new Mock<ITherapySettingsResolver>();
        settings.Setup(s => s.GetTimezoneAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(timezone);
        var clock = new TenantClockResolver(settings.Object, readContext, new ShareClockDouble(settings.Object), NullLogger<TenantClockResolver>.Instance);

        var controller = new LoopAnalysisController(
            service.Object, clock, new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(LoopAnalysisNow)))
        {
            ControllerContext = context,
        };
        return (controller, service);
    }

    private static LoopAnalysisQuery Week(Action<LoopAnalysisQuery>? configure = null)
    {
        var query = new LoopAnalysisQuery { StartDate = new DateOnly(2024, 6, 1), EndDate = new DateOnly(2024, 6, 7) };
        configure?.Invoke(query);
        return query;
    }

    private static DailyProfileResponse Ok(ActionResult<DailyProfileResponse> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<DailyProfileResponse>().Subject;

    [Fact]
    public async Task LoopAnalysis_Handler_RedactsAndReportsWhatItIgnoredAndApplied()
    {
        var (controller, service) = LoopAnalysisHandler(
            Granted(Scope.ReportsRead, Scope.GlucoseRead), query: "?profileName=Default&ExcludeOverrides=true");

        var data = Ok(await controller.GetDailyProfile(
            Week(q => { q.ProfileName = "Default"; q.ExcludeOverrides = true; })));

        data.Primary.Slots.Single().Glucose.Should().NotBeNull();
        data.Primary.Slots.Single().Iob.Should().BeNull();
        data.WithheldSeries.Should().Contain(LoopAnalysisSeries.Iob).And.NotContain(LoopAnalysisSeries.Glucose);
        data.HistoryClamped.Should().BeFalse();
        data.IgnoredFilters.Should().BeEquivalentTo(
            ["profileName", "excludeOverrides"], "the masks on by default are dropped too, but the caller never sent them");
        data.UnavailableFilters.Select(f => f.Filter).Should().BeEquivalentTo(
            ["profileName", "excludeOverrides", "excludeTemporaryTargets", "excludeExercise", "excludeIllness", "excludeOpenLoop"],
            "unavailability does not depend on what was sent");
        data.AppliedFilters.Should().BeEquivalentTo(new LoopAnalysisMasks
        {
            Days = [.. Enum.GetValues<DayOfWeek>()],
            ExcludeOverrides = false,
            ExcludeIllness = false,
            ExcludeOpenLoop = false,
            ProfileName = null,
        });
        data.PrimaryRange!.StartDate.Should().Be(new DateOnly(2024, 6, 1));
        data.PrimaryRange.From.Should().Be(new DateTime(2024, 5, 31, 14, 0, 0, DateTimeKind.Utc));
        data.PrimaryRange.To.Should().Be(new DateTime(2024, 6, 7, 14, 0, 0, DateTimeKind.Utc));
        service.Verify(s => s.GetDailyProfileAsync(
            It.Is<LoopAnalysisFilter>(f => f.Masks.ProfileName == null && !f.Masks.ExcludeOverrides && f.CompareFrom == null),
            It.Is<TimeZoneInfo>(z => z.Id == "Australia/Sydney"),
            It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData(nameof(LoopAnalysisController.GetDailyProfile), true)]
    [InlineData(nameof(LoopAnalysisController.GetDailyProfile), false)]
    [InlineData(nameof(LoopAnalysisController.GetPredictionAccuracy), true)]
    [InlineData(nameof(LoopAnalysisController.GetPredictionAccuracy), false)]
    [InlineData(nameof(LoopAnalysisController.GetLoopHealth), true)]
    [InlineData(nameof(LoopAnalysisController.GetLoopHealth), false)]
    public async Task LoopAnalysis_EveryTab_CarriesTheProfileNames_OnlyWithTherapy(string action, bool therapy)
    {
        var scopes = therapy ? AllLoopAnalysisCategories : AllLoopAnalysisCategories.Except([Scope.TherapyRead]);
        var (controller, service) = LoopAnalysisHandler(Granted([Scope.ReportsRead, .. scopes]));

        var data = action switch
        {
            nameof(LoopAnalysisController.GetDailyProfile) =>
                (LoopAnalysisResponse)Ok(await controller.GetDailyProfile(Week())),
            nameof(LoopAnalysisController.GetPredictionAccuracy) => Ok(await controller.GetPredictionAccuracy(Week())),
            _ => (await controller.GetLoopHealth(Week())).Result.Should().BeOfType<OkObjectResult>()
                .Which.Value.Should().BeAssignableTo<LoopAnalysisResponse>().Subject,
        };

        data.ProfileNames.Should().Equal(therapy ? ["Default"] : []);
        data.WithheldSeries.Contains(LoopAnalysisSeries.ProfileNames).Should().Be(!therapy);
        var asked = service.Invocations.SelectMany(i => i.Arguments.OfType<LoopAnalysisFilter>()).Single();
        asked.ReadProfileNames.Should().Be(therapy, "a page that does not load the profiles reads them only for a caller who may see them");
    }

    [Fact]
    public async Task LoopAnalysis_Handler_EchoesTheDefaultsItApplied()
    {
        var (controller, _) = LoopAnalysisHandler(Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]));

        var data = Ok(await controller.GetDailyProfile(Week(q => q.Days = [DayOfWeek.Friday, DayOfWeek.Monday])));

        data.AppliedFilters.Days.Should().Equal(DayOfWeek.Monday, DayOfWeek.Friday);
        data.AppliedFilters.ExcludeIllness.Should().BeTrue();
        data.AppliedFilters.ExcludeOpenLoop.Should().BeTrue();
        data.AppliedFilters.ExcludeOverrides.Should().BeFalse();
        data.IgnoredFilters.Should().BeEmpty();
        data.UnavailableFilters.Should().BeEmpty();
    }

    [Fact]
    public async Task LoopAnalysis_Handler_TrimsALongRangeAndComparesWithThePeriodBeforeIt()
    {
        var (controller, service) = LoopAnalysisHandler(Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]));

        var data = Ok(await controller.GetDailyProfile(new LoopAnalysisQuery
        {
            StartDate = new DateOnly(2024, 1, 1),
            EndDate = new DateOnly(2024, 5, 31),
            Compare = LoopAnalysisComparison.Previous,
        }));

        data.PrimaryRange!.Shortened.Should().BeTrue();
        data.PrimaryRange.StartDate.Should().Be(new DateOnly(2024, 3, 3));
        data.ComparisonRange!.StartDate.Should().Be(new DateOnly(2023, 12, 4));
        data.ComparisonRange.EndDate.Should().Be(new DateOnly(2024, 3, 2));
        service.Verify(s => s.GetDailyProfileAsync(
            It.Is<LoopAnalysisFilter>(f => f.From == data.PrimaryRange.From && f.CompareTo == data.PrimaryRange.From),
            It.IsAny<TimeZoneInfo>(),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task LoopAnalysis_Handler_GivesAClampedCallerAnEmptyRangeForDatesBeforeItsWindow()
    {
        var (controller, service) = LoopAnalysisHandler(
            Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]), historyClamped: true,
            query: "?startDate=2024-01-01&endDate=2024-01-07&compare=previous");

        var data = Ok(await controller.GetDailyProfile(new LoopAnalysisQuery
        {
            StartDate = new DateOnly(2024, 1, 1),
            EndDate = new DateOnly(2024, 1, 7),
            Compare = LoopAnalysisComparison.Previous,
        }));

        data.HistoryClamped.Should().BeTrue();
        data.RangeOutsideHistory.Should().BeTrue();
        data.ComparisonRange.Should().BeNull();
        data.IgnoredFilters.Should().BeEquivalentTo("startDate", "endDate", "compare");
        data.PrimaryRange!.From.Should().Be(LoopAnalysisNow.AddHours(-24));
        data.PrimaryRange.To.Should().Be(data.PrimaryRange.From);
        service.Verify(s => s.GetDailyProfileAsync(
            It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task LoopAnalysis_Handler_WithoutATimezone_ResolvesNothingAndSaysWhy()
    {
        var (controller, service) = LoopAnalysisHandler(
            Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]), timezone: null);

        var data = Ok(await controller.GetDailyProfile(Week()));

        data.TimeZoneUnavailableReason.Should().Be(TimeZoneUnavailableReason.NotConfigured);
        data.PrimaryRange.Should().BeNull();
        data.Primary.Slots.Should().BeEmpty();
        service.Verify(s => s.GetAppliedExerciseAsync(It.IsAny<CancellationToken>()));
        service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("2024-06-07", "2024-06-01", LoopAnalysisComparison.None, null, null)]
    [InlineData("2024-06-01", "2024-06-07", LoopAnalysisComparison.Custom, null, null)]
    [InlineData("2024-06-01", "2024-06-07", LoopAnalysisComparison.Previous, "2024-05-01", "2024-05-07")]
    [InlineData("2024-06-01", "2024-06-07", LoopAnalysisComparison.Custom, "2024-05-07", "2024-05-01")]
    public async Task LoopAnalysis_Handler_RejectsDatesThatDoNotMakeARange(
        string start, string end, LoopAnalysisComparison compare, string? compareStart, string? compareEnd)
    {
        var (controller, service) = LoopAnalysisHandler(Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]));

        var result = await controller.GetDailyProfile(new LoopAnalysisQuery
        {
            StartDate = DateOnly.Parse(start),
            EndDate = DateOnly.Parse(end),
            Compare = compare,
            CompareStartDate = compareStart is null ? null : DateOnly.Parse(compareStart),
            CompareEndDate = compareEnd is null ? null : DateOnly.Parse(compareEnd),
        });

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task LoopAnalysis_Handler_ReadsDatesAfterTodayAsTodaySoFar()
    {
        var (controller, service) = LoopAnalysisHandler(Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]));

        var data = Ok(await controller.GetDailyProfile(new LoopAnalysisQuery
        {
            StartDate = new DateOnly(2024, 6, 9),
            EndDate = new DateOnly(2024, 6, 15),
            Compare = LoopAnalysisComparison.Custom,
            CompareStartDate = new DateOnly(2024, 6, 9),
            CompareEndDate = new DateOnly(2024, 6, 15),
        }));

        var startOfToday = new DateTime(2024, 6, 7, 14, 0, 0, DateTimeKind.Utc);
        foreach (var range in new[] { data.PrimaryRange!, data.ComparisonRange! })
        {
            range.StartDate.Should().Be(new DateOnly(2024, 6, 8));
            range.EndDate.Should().Be(new DateOnly(2024, 6, 8));
            range.From.Should().Be(startOfToday);
            range.To.Should().Be(LoopAnalysisNow);
        }
        service.Verify(s => s.GetDailyProfileAsync(
            It.Is<LoopAnalysisFilter>(f => f.From == startOfToday && f.To == LoopAnalysisNow
                && f.CompareFrom == startOfToday && f.CompareTo == LoopAnalysisNow),
            It.IsAny<TimeZoneInfo>(),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task LoopAnalysis_Handler_EndsTheRangeAtNow_AndComparesTheSameTimeOfTheEarlierDays()
    {
        var (controller, service) = LoopAnalysisHandler(Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]));

        var data = Ok(await controller.GetDailyProfile(new LoopAnalysisQuery
        {
            StartDate = new DateOnly(2024, 6, 2),
            EndDate = new DateOnly(2024, 6, 14),
            Compare = LoopAnalysisComparison.Previous,
        }));

        data.PrimaryRange!.EndDate.Should().Be(new DateOnly(2024, 6, 8));
        data.PrimaryRange.From.Should().Be(new DateTime(2024, 6, 1, 14, 0, 0, DateTimeKind.Utc));
        data.PrimaryRange.To.Should().Be(LoopAnalysisNow);
        data.ComparisonRange!.StartDate.Should().Be(new DateOnly(2024, 5, 26));
        data.ComparisonRange.EndDate.Should().Be(new DateOnly(2024, 6, 1));
        data.ComparisonRange.To.Should().Be(new DateTime(2024, 6, 1, 2, 0, 0, DateTimeKind.Utc), "noon on 1 June, local");
        (data.ComparisonRange.To - data.ComparisonRange.From).Should().Be(data.PrimaryRange.To - data.PrimaryRange.From);
        service.Verify(s => s.GetDailyProfileAsync(
            It.Is<LoopAnalysisFilter>(f => f.To == LoopAnalysisNow && f.CompareTo == data.ComparisonRange.To),
            It.IsAny<TimeZoneInfo>(),
            It.IsAny<CancellationToken>()));
    }

    // ── Loop Analysis predictions ───────────────────────────────────────────────────────────

    private static PredictionHorizonAccuracy[] Horizons() =>
        [new PredictionHorizonAccuracy { Minutes = 30, Error = Aggregate(5), Mae = 5, Mard = 4, SettingsSignal = true }];

    private static PredictionCurveAccuracy Curve(PredictionCurve curve, params PredictionContext[] contexts) => new()
    {
        Curve = curve,
        Contexts = [.. contexts],
        Horizons = [.. Horizons()],
        ByHour = [new PredictionHourAccuracy { Hour = 0, Horizons = [.. Horizons()] }],
        ByContext = [.. contexts.Select(c => new PredictionContextAccuracy { Context = c, Horizons = [.. Horizons()] })],
    };

    private static PredictionAccuracyRange PredictionAccuracyRange() => new()
    {
        Predictions = 2,
        Algorithms = [AidAlgorithm.Loop, AidAlgorithm.AndroidAps],
        Curves =
        [
            Curve(PredictionCurve.Default, Enum.GetValues<PredictionContext>()),
            Curve(PredictionCurve.Iob, PredictionContext.PostCorrection, PredictionContext.Fasting),
            Curve(PredictionCurve.Cob, PredictionContext.PostMeal),
            Curve(PredictionCurve.Uam, Enum.GetValues<PredictionContext>()),
        ],
    };

    private static PredictionAccuracyResponse PredictionAccuracy() => new()
    {
        Primary = PredictionAccuracyRange(),
        Comparison = PredictionAccuracyRange(),
        ProfileNames = ["Default"],
    };

    [Fact]
    public void LoopAnalysis_PredictionAccuracy_IsGatedOnReportsRead()
    {
        var gate = GateOn<LoopAnalysisController>(nameof(LoopAnalysisController.GetPredictionAccuracy));

        gate!.RequiredScopes.Should().BeEquivalentTo([LoopAnalysisReadScopeGuard.AdmissionScope]);
    }

    [Fact]
    public void LoopAnalysis_Predictions_WithNoCategory_WithholdEveryField()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(RedactionCoverage.Populated<PredictionAccuracyResponse>(), Granted());

        RedactionCoverage.AssertWithheld(
            data,
            [typeof(PredictionAccuracyRange)],
            ["PredictionAccuracyRange.From", "PredictionAccuracyRange.To"]);
    }

    [Fact]
    public void LoopAnalysis_Predictions_WithoutTreatments_WithholdEveryContextField()
    {
        var data = RedactionCoverage.Populated<PredictionAccuracyResponse>();
        foreach (var curve in data.Primary.Curves.Concat(data.Comparison!.Curves))
            curve.Contexts = [.. Enum.GetValues<PredictionContext>()];

        RedactionCoverage.AssertWithheld(
            LoopAnalysisReadScopeGuard.Redact(data, Granted(Scope.GlucoseRead, Scope.DevicesRead)),
            [typeof(PredictionCurveAccuracy), typeof(PredictionHourAccuracy), typeof(PredictionHorizonAccuracy)],
            [
                "PredictionCurveAccuracy.Curve", "PredictionCurveAccuracy.Contexts",
                "PredictionCurveAccuracy.Horizons", "PredictionCurveAccuracy.ByHour",
                "PredictionHourAccuracy.Hour", "PredictionHourAccuracy.Horizons",
                "PredictionHorizonAccuracy.Minutes", "PredictionHorizonAccuracy.Error",
                "PredictionHorizonAccuracy.Mae", "PredictionHorizonAccuracy.Mard",
                "PredictionHorizonAccuracy.Unmatched", "PredictionHorizonAccuracy.Excluded",
                "PredictionHorizonAccuracy.SettingsSignal", "PredictionHorizonAccuracy.BiasScale",
            ]);
    }

    [Fact]
    public void LoopAnalysis_Predictions_WithEveryCategory_AreUntouched()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(PredictionAccuracy(), Granted(AllLoopAnalysisCategories));

        data.WithheldSeries.Should().BeEmpty();
        data.Primary.Curves.Should().HaveCount(4);
        data.Primary.Curves.Should().OnlyContain(c => c.ByContext.Count > 0);
    }

    [Theory]
    [InlineData(Scope.TreatmentsRead, Scope.DevicesRead)]
    [InlineData(Scope.GlucoseRead, Scope.TreatmentsRead)]
    public void LoopAnalysis_Predictions_NeedBothTheReadingsAndTheSnapshots(params string[] scopes)
    {
        var data = LoopAnalysisReadScopeGuard.Redact(PredictionAccuracy(), Granted(scopes));

        var devices = scopes.Contains(Scope.DevicesRead);
        data.WithheldSeries.Should().Equal(devices
            ? [LoopAnalysisSeries.ProfileNames, LoopAnalysisSeries.PredictionCurves]
            : [LoopAnalysisSeries.ProfileNames, LoopAnalysisSeries.PredictionCurves, LoopAnalysisSeries.PredictionCount]);
        foreach (var range in new[] { data.Primary, data.Comparison! })
        {
            range.Curves.Should().BeEmpty();
            range.Predictions.Should().Be(devices ? 2 : null, "the count is of APS snapshots");
            (range.Algorithms.Count == 0).Should().Be(!devices);
        }
    }

    [Fact]
    public void LoopAnalysis_Predictions_WithoutTreatments_NameTheHiddenCurvesWhetherOrNotAnySnapshotCarriedThem()
    {
        // No COB curve was carried: oref uploads it only while carbs are absorbing.
        var data = PredictionAccuracy();
        data.Primary.Curves.RemoveAll(c => c.Curve == PredictionCurve.Cob);

        var redacted = LoopAnalysisReadScopeGuard.Redact(data, Granted(Scope.GlucoseRead, Scope.DevicesRead, Scope.TherapyRead));

        redacted.Primary.HiddenCurves.Should().Equal(
            [PredictionCurve.Iob, PredictionCurve.ZeroTemp, PredictionCurve.Cob], "the list follows the algorithms, not the snapshots");
        redacted.Primary.HiddenCurves.Should().Equal(redacted.Comparison!.HiddenCurves);
    }

    [Fact]
    public void LoopAnalysis_Predictions_WithDevicesAlone_NameNoHiddenCurve()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(PredictionAccuracy(), Granted(Scope.DevicesRead));

        foreach (var range in new[] { data.Primary, data.Comparison! })
        {
            range.Curves.Should().BeEmpty();
            range.HiddenCurves.Should().BeEmpty("every curve is withheld for want of glucose, not only some for treatments");
            range.Algorithms.Should().NotBeEmpty();
        }
    }

    [Fact]
    public void LoopAnalysis_Predictions_ForLoopAlone_HideNoCurveWithoutTreatments()
    {
        var data = PredictionAccuracy();
        data.Primary.Algorithms = [AidAlgorithm.Loop];

        LoopAnalysisReadScopeGuard.Redact(data, Granted(Scope.GlucoseRead, Scope.DevicesRead, Scope.TherapyRead))
            .Primary.HiddenCurves.Should().BeEmpty();
    }

    [Fact]
    public void LoopAnalysis_Predictions_WithoutTreatments_DropTheContextsAndTheCurvesReportedInSome()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(
            PredictionAccuracy(), Granted(Scope.GlucoseRead, Scope.DevicesRead, Scope.TherapyRead));

        data.WithheldSeries.Should().Equal(LoopAnalysisSeries.PredictionContexts);
        foreach (var range in new[] { data.Primary, data.Comparison! })
        {
            range.Curves.Select(c => c.Curve).Should().Equal(
                [PredictionCurve.Default, PredictionCurve.Uam], "a curve reported in every context reads no treatment");
            range.HiddenCurves.Should().Equal(PredictionCurve.Iob, PredictionCurve.ZeroTemp, PredictionCurve.Cob);
            foreach (var curve in range.Curves)
            {
                curve.Horizons.Should().NotBeEmpty();
                curve.ByHour.Should().NotBeEmpty();
                curve.ByContext.Should().BeEmpty();
            }
        }
    }

    private static PredictionAccuracyResponse Ok(ActionResult<PredictionAccuracyResponse> result) =>
        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PredictionAccuracyResponse>().Subject;

    [Fact]
    public async Task LoopAnalysis_PredictionHandler_ResolvesRedactsAndEchoes()
    {
        var (controller, service) = LoopAnalysisHandler(
            Granted(Scope.ReportsRead, Scope.GlucoseRead, Scope.DevicesRead), query: "?excludeExercise=true");

        var data = Ok(await controller.GetPredictionAccuracy(
            Week(q => { q.Compare = LoopAnalysisComparison.Previous; q.ExcludeExercise = true; })));

        data.Primary.Curves.Should().HaveCount(2).And.OnlyContain(c => c.ByContext.Count == 0);
        data.WithheldSeries.Should().Equal(LoopAnalysisSeries.ProfileNames, LoopAnalysisSeries.PredictionContexts);
        data.IgnoredFilters.Should().Equal("excludeExercise");
        data.UnavailableFilters.Should().BeEquivalentTo(new[]
        {
            new LoopAnalysisUnavailableFilter { Filter = "profileName", RequiredScope = Scope.TherapyRead },
            new LoopAnalysisUnavailableFilter { Filter = "excludeOverrides", RequiredScope = Scope.TreatmentsRead },
            new LoopAnalysisUnavailableFilter { Filter = "excludeTemporaryTargets", RequiredScope = Scope.TreatmentsRead },
            new LoopAnalysisUnavailableFilter { Filter = "excludeExercise", RequiredScope = Scope.TreatmentsRead },
            new LoopAnalysisUnavailableFilter { Filter = "excludeIllness", RequiredScope = Scope.TreatmentsRead },
        }, "every filter the caller's scopes would drop, set or not");
        data.AppliedFilters.ExcludeExercise.Should().BeFalse();
        data.ComparisonRange!.EndDate.Should().Be(new DateOnly(2024, 5, 31));
        service.Verify(s => s.GetPredictionAccuracyAsync(
            It.Is<LoopAnalysisFilter>(f => !f.Masks.ExcludeExercise && f.CompareTo == data.PrimaryRange!.From),
            It.Is<TimeZoneInfo>(z => z.Id == "Australia/Sydney"),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task LoopAnalysis_PredictionHandler_AnalysesAClampedCallersLastDay()
    {
        var (controller, service) = LoopAnalysisHandler(
            Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]), historyClamped: true);

        var data = Ok(await controller.GetPredictionAccuracy(Week(q => q.EndDate = new DateOnly(2024, 6, 8))));

        data.HistoryClamped.Should().BeTrue();
        service.Verify(s => s.GetPredictionAccuracyAsync(
            It.Is<LoopAnalysisFilter>(f => f.From == LoopAnalysisNow.AddHours(-24) && f.To == LoopAnalysisNow),
            It.IsAny<TimeZoneInfo>(),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task LoopAnalysis_PredictionHandler_WithoutATimezone_ComputesNothing()
    {
        var (controller, service) = LoopAnalysisHandler(
            Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]), timezone: null);

        var data = Ok(await controller.GetPredictionAccuracy(Week()));

        data.TimeZoneUnavailableReason.Should().Be(TimeZoneUnavailableReason.NotConfigured);
        data.Primary.Curves.Should().BeEmpty();
        service.Verify(s => s.GetAppliedExerciseAsync(It.IsAny<CancellationToken>()));
        service.VerifyNoOtherCalls();
    }

    // ── Loop health ─────────────────────────────────────────────────────────────────────────

    private static LoopHealthShare Share(double percent) => new() { Percent = percent, Daily = Aggregate(percent) };

    private static LoopHealthRange LoopHealthRange() => new()
    {
        Days = [new LoopHealthDay { Date = "2024-06-03" }],
        Activity = new LoopHealthActivity
        {
            AidActivePercent = 90,
            PumpUsePercent = 95,
            CgmActivePercent = 98,
            ClosedLoop = Share(90),
            Pump = Share(95),
            Cgm = Share(98),
        },
        Cadence = new LoopHealthCadence { LoopGaps = new LoopHealthGaps { Count = 1 }, UnrecordedDelivery = new LoopHealthGaps() },
        ZeroDelivery = new LoopHealthZeroDelivery(),
        MaxBasal = new LoopHealthMaxBasal { AtCap = Share(5) },
        AtMaxIob = Share(1),
        AutomaticBoluses = new LoopHealthAutomaticBoluses(),
        SuggestedNotEnacted = Share(0.1),
        SensitivityRatio = new LoopHealthDistribution { Overall = Aggregate(1) },
        Limits = new LoopHealthLimits { LoopMaximumBasalRate = 3, OrefMaxIob = 4 },
    };

    private static LoopHealthResponse LoopHealth() =>
        new() { Primary = LoopHealthRange(), Comparison = LoopHealthRange(), ProfileNames = ["Default"] };

    [Fact]
    public void LoopHealth_WithoutDevices_DropsWhatTheLoopCyclesReport()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(
            LoopHealth(), Granted(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead));

        data.WithheldSeries.Should().BeEquivalentTo([
            LoopAnalysisSeries.LoopActivity, LoopAnalysisSeries.UnrecordedDelivery, LoopAnalysisSeries.LoopGaps,
            LoopAnalysisSeries.MaxBasal, LoopAnalysisSeries.AtMaxIob, LoopAnalysisSeries.SuggestedNotEnacted,
            LoopAnalysisSeries.SensitivityRatio, LoopAnalysisSeries.LoopLimits, LoopAnalysisSeries.OrefMaxIob,
        ]);
        foreach (var range in new[] { data.Primary, data.Comparison! })
        {
            range.Cadence.LoopGaps.Should().BeNull();
            range.Cadence.UnrecordedDelivery.Should().BeNull();
            range.Activity.ClosedLoop.Should().BeNull();
            range.Activity.Pump.Should().BeNull();
            range.Activity.AidActivePercent.Should().BeNull();
            range.Activity.PumpUsePercent.Should().BeNull();
            range.MaxBasal.Should().BeNull();
            range.AtMaxIob.Should().BeNull();
            range.SuggestedNotEnacted.Should().BeNull();
            range.SensitivityRatio.Should().BeNull();
            range.Limits.OrefMaxIob.Should().BeNull();
            range.Limits.LoopMaximumBasalRate.Should().BeNull("a Loop setting shows the system was Loop, which the cycles say");
            range.ZeroDelivery.Should().NotBeNull();
            range.AutomaticBoluses.Should().NotBeNull();
            range.Activity.Cgm.Should().NotBeNull();
        }
    }

    [Fact]
    public void LoopHealth_WithoutTreatments_DropsDeliveryAndBoluses()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(
            LoopHealth(), Granted(Scope.GlucoseRead, Scope.DevicesRead, Scope.TherapyRead));

        data.WithheldSeries.Should().BeEquivalentTo([
            LoopAnalysisSeries.LoopActivity, LoopAnalysisSeries.UnrecordedDelivery, LoopAnalysisSeries.MaxBasal,
            LoopAnalysisSeries.ZeroDelivery, LoopAnalysisSeries.AutomaticBoluses,
        ]);
        data.Primary.ZeroDelivery.Should().BeNull();
        data.Primary.AutomaticBoluses.Should().BeNull();
        data.Primary.Activity.ClosedLoop.Should().BeNull("without cycles it is read off the algorithm's temps");
        data.Primary.Cadence.UnrecordedDelivery.Should().BeNull();
        data.Primary.Cadence.LoopGaps.Should().NotBeNull();
        data.Primary.MaxBasal.Should().BeNull("time at the cap is measured on delivered basal");
        data.Primary.Limits.OrefMaxIob.Should().Be(4);
    }

    [Fact]
    public void LoopHealth_WithoutTherapyOrGlucose_DropsTheLimitsAndTheCgm()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(
            LoopHealth(), Granted(Scope.TreatmentsRead, Scope.DevicesRead));

        data.WithheldSeries.Should().BeEquivalentTo([
            LoopAnalysisSeries.ProfileNames, LoopAnalysisSeries.CgmActivity, LoopAnalysisSeries.LoopLimits, LoopAnalysisSeries.OrefMaxIob,
            LoopAnalysisSeries.MaxBasal,
        ]);
        data.Primary.Limits.Should().BeEquivalentTo(new LoopHealthLimits());
        data.Primary.Activity.Cgm.Should().BeNull();
        data.Primary.Activity.CgmActivePercent.Should().BeNull();
        data.Primary.MaxBasal.Should().BeNull("the hours at Loop's cap show where its setting sits");
    }

    [Fact]
    public void LoopHealth_FullAccess_KeepsEverything()
    {
        var original = LoopHealth();

        var data = LoopAnalysisReadScopeGuard.Redact(original, Granted(AllLoopAnalysisCategories));

        data.Should().BeSameAs(original);
        data.WithheldSeries.Should().BeEmpty();
        data.Primary.MaxBasal.Should().NotBeNull();
    }

    [Fact]
    public void LoopHealth_WithholdingEveryCategory_LeavesNothingButTheDays()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(RedactionCoverage.Populated<LoopHealthResponse>(), Granted());

        RedactionCoverage.AssertWithheld(
            data,
            [
                typeof(LoopHealthRange), typeof(LoopHealthActivity), typeof(LoopHealthCadence), typeof(LoopHealthLimits),
                typeof(LoopHealthUnknown),
            ],
            [
                "LoopHealthRange.From", "LoopHealthRange.To", "LoopHealthRange.Days",
                "LoopHealthRange.Activity", "LoopHealthRange.Cadence", "LoopHealthRange.Limits", "LoopHealthRange.Unknown",
            ]);
    }

    [Fact]
    public void LoopHealth_WithoutDevices_DropsEveryReasonReadOffTheCycles()
    {
        var data = RedactionCoverage.Populated<LoopHealthResponse>();

        var redacted = LoopAnalysisReadScopeGuard.Redact(
            data, Granted(Scope.GlucoseRead, Scope.TreatmentsRead, Scope.TherapyRead));

        redacted.Primary.Unknown.Should().BeEquivalentTo(new LoopHealthUnknown(),
            "which system looped, and whether it looped at all, are read off the APS cycles");
    }

    [Fact]
    public void LoopHealth_WithEveryCategory_KeepsTheReasons()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(
            RedactionCoverage.Populated<LoopHealthResponse>(), Granted(AllLoopAnalysisCategories));

        data.Primary.Unknown.AtMaxIob.Should().NotBeNull();
        data.Primary.Unknown.LoopMaximumBasalRate.Should().NotBeNull();
    }

    [Fact]
    public void LoopHealth_GateIsReportsRead() =>
        GateOn<LoopAnalysisController>(nameof(LoopAnalysisController.GetLoopHealth))!
            .RequiredScopes.Should().BeEquivalentTo([LoopAnalysisReadScopeGuard.AdmissionScope]);

    [Fact]
    public async Task LoopHealth_Handler_RedactsClampsAndReportsTheIgnoredFilters()
    {
        var (controller, service) = LoopAnalysisHandler(
            Granted(Scope.ReportsRead, Scope.GlucoseRead), historyClamped: true, query: "?excludeOpenLoop=true");
        service
            .Setup(s => s.GetLoopHealthAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(LoopHealth);

        var result = await controller.GetLoopHealth(Week(q => q.ExcludeOpenLoop = true));

        var data = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<LoopHealthResponse>().Subject;
        data.HistoryClamped.Should().BeTrue();
        data.IgnoredFilters.Should().Equal("excludeOpenLoop");
        data.WithheldSeries.Should().Contain(LoopAnalysisSeries.LoopGaps);
        data.Primary.Cadence.LoopGaps.Should().BeNull();
        data.Primary.Activity.Cgm.Should().NotBeNull();
        data.PrimaryRange!.From.Should().Be(LoopAnalysisNow.AddHours(-24));
        service.Verify(s => s.GetLoopHealthAsync(
            It.Is<LoopAnalysisFilter>(f => f.From == LoopAnalysisNow.AddHours(-24) && !f.Masks.ExcludeOpenLoop),
            It.IsAny<TimeZoneInfo>(),
            It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData(new[] { Scope.GlucoseRead, Scope.DevicesRead }, true, "Dexcom G7")]
    [InlineData(new[] { Scope.GlucoseRead }, true, null)]
    [InlineData(new[] { Scope.DevicesRead }, false, null)]
    public void WidgetSummary_NamesThePrimaryCgmOnlyToAReaderOfDevices(string[] scopes, bool told, string? name)
    {
        var summary = Summary();
        summary.CurrentHoldsUntilMills = 1;
        summary.PrimaryCgm = new V4PrimaryCgmNotice { State = PrimaryCgmState.NotSending, Name = "Dexcom G7" };

        var data = WidgetSummaryReadScopeGuard.Redact(summary, Granted(scopes));

        (data.PrimaryCgm is not null).Should().Be(told);
        data.PrimaryCgm?.Name.Should().Be(name);
        (data.CurrentHoldsUntilMills is not null).Should().Be(told);
    }
}
