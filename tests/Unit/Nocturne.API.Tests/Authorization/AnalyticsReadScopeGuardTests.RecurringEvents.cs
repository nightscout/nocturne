using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

public partial class AnalyticsReadScopeGuardTests
{
    private static readonly string[] RecurringEventsScopes = [Scope.GlucoseRead, Scope.TreatmentsRead];

    private static RecurringEventsReport RecurringEventsWithSiteDays() => new()
    {
        Primary = new RecurringEventsRange
        {
            Events =
            [
                new RecurringEventResult
                {
                    Kind = RecurringEventKind.LongHigh,
                    Count = 2,
                    Breakdown = new RecurringEventBreakdown
                    {
                        Kind = RecurringEventBreakdownKind.SiteDay,
                        Of = 2,
                        Buckets = [new RecurringEventBucket { Count = 2, Share = 1, SiteDay = 3 }],
                    },
                    Occurrences = [new RecurringEventOccurrence { SiteDay = 3, Mean = 220 }, new RecurringEventOccurrence { SiteDay = 3, Mean = 240 }],
                },
                new RecurringEventResult
                {
                    Kind = RecurringEventKind.OvernightLow,
                    Count = 1,
                    Breakdown = new RecurringEventBreakdown
                    {
                        Kind = RecurringEventBreakdownKind.TwoHourWindow,
                        Of = 1,
                        Buckets = [new RecurringEventBucket { Count = 1, Share = 1, StartHour = 2 }],
                    },
                    Occurrences = [new RecurringEventOccurrence { Nadir = 62 }],
                },
            ],
        },
        Comparison = new RecurringEventsRange
        {
            Events = [new RecurringEventResult { Kind = RecurringEventKind.LongHigh, Count = 1 }],
        },
    };

    [Theory]
    [MemberData(nameof(EveryLoopAnalysisScopeCombination))]
    public void RecurringEvents_IsServedWhole_OrWithheldWhole_ForEveryScopeCombination(string[] scopes)
    {
        var served = RecurringEventsScopes.All(scopes.Contains);

        var data = LoopAnalysisReadScopeGuard.Redact(RedactionCoverage.Populated<RecurringEventsReport>(), Granted(scopes));

        data.WithheldSeries.Contains(LoopAnalysisSeries.RecurringEvents).Should().Be(!served);
        data.WithheldSeries.Contains(LoopAnalysisSeries.RecurringEventSiteDays).Should().Be(!scopes.Contains(Scope.DevicesRead));
        if (served)
        {
            data.Primary.Should().NotBeNull("a caller with glucose and treatments reads every rule");
            data.Comparison.Should().NotBeNull();
            return;
        }
        RedactionCoverage.AssertWithheld(
            data,
            [typeof(RecurringEventsReport)],
            [
                .. new[]
                {
                    "HistoryClamped", "RangeOutsideHistory", "NarrowerThanHistoryWindow", "TimeZoneUnavailableReason", "PrimaryRange", "ComparisonRange", "AppliedFilters", "AppliedExercise",
                    "IgnoredFilters", "WithheldSeries", "UnavailableFilters", "ProfileNames", "WithheldReason", "Rules",
                    "HistoryWindowHours",
                }.Select(p => $"{nameof(RecurringEventsReport)}.{p}"),
            ]);
    }

    [Fact]
    public void RecurringEvents_WithoutDevices_DropsEverySiteDay_AndTheSiteDayBreakdown()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(RecurringEventsWithSiteDays(), Granted(RecurringEventsScopes));

        data.WithheldSeries.Should().Contain(LoopAnalysisSeries.RecurringEventSiteDays);
        var highs = data.Primary!.Events.Single(e => e.Kind == RecurringEventKind.LongHigh);
        highs.Occurrences.Should().OnlyContain(o => o.SiteDay == null);
        highs.Occurrences.Select(o => o.Mean).Should().Equal(220, 240);
        highs.Breakdown.Should().BeNull("its buckets are site days");
        highs.Count.Should().Be(2);
        data.Primary.Events.Single(e => e.Kind == RecurringEventKind.OvernightLow).Breakdown!.Buckets.Single().StartHour.Should().Be(2);
    }

    [Fact]
    public void RecurringEvents_WithDevices_KeepsTheSiteDays()
    {
        var data = LoopAnalysisReadScopeGuard.Redact(RecurringEventsWithSiteDays(), Granted([.. RecurringEventsScopes, Scope.DevicesRead]));

        data.WithheldSeries.Should().NotContain(LoopAnalysisSeries.RecurringEventSiteDays);
        var highs = data.Primary!.Events.Single(e => e.Kind == RecurringEventKind.LongHigh);
        highs.Occurrences.Should().OnlyContain(o => o.SiteDay == 3);
        highs.Breakdown!.Kind.Should().Be(RecurringEventBreakdownKind.SiteDay);
    }

    [Fact]
    public void RecurringEvents_GateIsReportsRead() =>
        GateOn<LoopAnalysisController>(nameof(LoopAnalysisController.GetRecurringEvents))!
            .RequiredScopes.Should().BeEquivalentTo([LoopAnalysisReadScopeGuard.AdmissionScope]);

    [Theory]
    [InlineData(Scope.GlucoseRead)]
    [InlineData(Scope.TreatmentsRead)]
    public async Task RecurringEvents_Handler_WithoutAnyItNeeds_ComputesNothing_AndSaysItIsWithheld(string missing)
    {
        var (controller, service) = LoopAnalysisHandler(
            Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories.Except([missing])]));
        service
            .Setup(s => s.GetProfileNamesAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ["Default"]);

        var data = (await controller.GetRecurringEvents(Week(q => q.Compare = LoopAnalysisComparison.Previous)))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecurringEventsReport>().Subject;

        data.WithheldSeries.Should().Contain(LoopAnalysisSeries.RecurringEvents);
        data.WithheldReason.Should().Be(RecurringEventsWithheldReason.ReadScopes);
        data.ProfileNames.Should().Equal(["Default"], "the profile picker still lists what the caller may see");
        data.Rules.LongHighMs.Should().Be(LongHighDetector.MinimumMs);
        data.Primary.Should().BeNull("an empty range would read as nothing found rather than nothing allowed");
        data.Comparison.Should().BeNull();
        data.PrimaryRange.Should().NotBeNull("the envelope still says what was asked for");
        service.Verify(
            s => s.GetRecurringEventsAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RecurringEvents_Handler_ForAHistoryClampedCaller_ComputesNothing_AndSaysItIsWithheld()
    {
        var (controller, service) = LoopAnalysisHandler(Granted([Scope.ReportsRead, .. AllLoopAnalysisCategories]), historyClamped: true);

        var data = (await controller.GetRecurringEvents(Week()))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecurringEventsReport>().Subject;

        data.WithheldReason.Should().Be(RecurringEventsWithheldReason.HistoryClamped);
        data.WithheldSeries.Should().NotContain(LoopAnalysisSeries.RecurringEvents);
        data.Primary.Should().BeNull();
        service.Verify(
            s => s.GetRecurringEventsAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecurringEvents_Handler_ReadsSiteChanges_OnlyWithDevices(bool devices)
    {
        var scopes = devices ? AllLoopAnalysisCategories : AllLoopAnalysisCategories.Except([Scope.DevicesRead]).ToArray();
        var (controller, service) = LoopAnalysisHandler(Granted([Scope.ReportsRead, .. scopes]));
        service
            .Setup(s => s.GetRecurringEventsAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new RecurringEventsReport
            {
                Primary = new RecurringEventsRange { Events = [new RecurringEventResult { Kind = RecurringEventKind.OvernightLow, Count = 3 }] },
            });

        var data = (await controller.GetRecurringEvents(Week()))
            .Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<RecurringEventsReport>().Subject;

        data.WithheldReason.Should().BeNull();
        data.Primary!.Events.Single().Count.Should().Be(3);
        data.WithheldSeries.Contains(LoopAnalysisSeries.RecurringEventSiteDays).Should().Be(!devices);
        service.Verify(
            s => s.GetRecurringEventsAsync(It.IsAny<LoopAnalysisFilter>(), It.IsAny<TimeZoneInfo>(), devices, It.IsAny<CancellationToken>()),
            Times.Once);
    }
}
