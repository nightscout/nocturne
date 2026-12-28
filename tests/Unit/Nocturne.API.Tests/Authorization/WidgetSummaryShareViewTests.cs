using System.Collections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Extensions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Widget;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// What <see cref="WidgetSummaryReadScopeGuard.ShareView"/> serves a public share of every property of the widget
/// summary, and which shares are admitted.
/// </summary>
[Trait("Category", "Unit")]
public class WidgetSummaryShareViewTests
{
    private static readonly string[] Admission = [];
    private static readonly string[] Glucose = [Scope.GlucoseRead];
    private static readonly string[] Treatments = [Scope.TreatmentsRead];
    private static readonly string[] Devices = [Scope.DevicesRead];
    private static readonly string[] OnBoard = [Scope.TreatmentsRead, Scope.DevicesRead];
    private static readonly string[] DevicesAndGlucose = [Scope.DevicesRead, Scope.GlucoseRead];

    /// <summary>Never served, whatever the share holds. The types beneath such a property need no entry.</summary>
    private static readonly string[]? Never = null;

    /// <summary>The scopes a share needs, all of them, to be served each property.</summary>
    private static readonly IReadOnlyDictionary<string, string[]?> Needs = new Dictionary<string, string[]?>(StringComparer.Ordinal)
    {
        ["V4SummaryResponse.Current"] = Glucose,
        ["V4SummaryResponse.CurrentHoldsUntilMills"] = Glucose,
        ["V4SummaryResponse.PrimaryCgm"] = Never,
        ["V4SummaryResponse.History"] = Glucose,
        ["V4SummaryResponse.Thresholds"] = Glucose,
        ["V4SummaryResponse.Iob"] = OnBoard,
        ["V4SummaryResponse.IobKnown"] = OnBoard,
        ["V4SummaryResponse.IobDetail"] = OnBoard,
        ["V4SummaryResponse.Cob"] = OnBoard,
        ["V4SummaryResponse.CobKnown"] = OnBoard,
        ["V4SummaryResponse.CobDetail"] = OnBoard,
        ["V4SummaryResponse.IobMissingSettings"] = Never,
        ["V4SummaryResponse.CobMissingSettings"] = Never,
        ["V4SummaryResponse.Basal"] = Treatments,
        ["V4SummaryResponse.BasalInjection"] = Treatments,
        ["V4SummaryResponse.Loop"] = Devices,
        ["V4SummaryResponse.Trackers"] = Never,
        ["V4SummaryResponse.Alarm"] = Never,
        ["V4SummaryResponse.AlarmKnown"] = Never,
        ["V4SummaryResponse.Predictions"] = Never,
        ["V4SummaryResponse.StaleAfterMills"] = Admission,
        ["V4SummaryResponse.ServerMills"] = Admission,

        ["V4GlucoseReading.Sgv"] = Glucose,
        ["V4GlucoseReading.Direction"] = Glucose,
        ["V4GlucoseReading.TrendRate"] = Glucose,
        ["V4GlucoseReading.Delta"] = Glucose,
        ["V4GlucoseReading.Mills"] = Glucose,
        ["V4GlucoseReading.Noise"] = Glucose,
        ["V4GlucoseReading.Status"] = Glucose,
        ["V4GlucoseReading.OutsideSensorRange"] = Glucose,

        ["V4GlucoseThresholds.UrgentLow"] = Glucose,
        ["V4GlucoseThresholds.Low"] = Glucose,
        ["V4GlucoseThresholds.High"] = Glucose,
        ["V4GlucoseThresholds.UrgentHigh"] = Glucose,

        ["V4OnBoardDetail.Source"] = OnBoard,
        ["V4OnBoardDetail.Algorithm"] = OnBoard,
        ["V4OnBoardDetail.Device"] = Never,
        ["V4OnBoardDetail.BasalIob"] = OnBoard,
        ["V4OnBoardDetail.HoldsUntilMills"] = OnBoard,
        ["V4OnBoardDetail.ExtendedBolusCountedWhole"] = Never,

        ["V4BasalStatus.Rate"] = Treatments,
        ["V4BasalStatus.Origin"] = Treatments,
        ["V4BasalStatus.IsExtendedBolus"] = Treatments,
        ["V4BasalStatus.ScheduledRate"] = Never,
        ["V4BasalStatus.ProfileName"] = Never,
        ["V4BasalStatus.StartMills"] = Treatments,
        ["V4BasalStatus.EndMills"] = Treatments,
        ["V4BasalStatus.HoldsUntilMills"] = Treatments,

        ["V4BasalInjectionStatus.Units"] = Treatments,
        ["V4BasalInjectionStatus.Mills"] = Treatments,
        ["V4BasalInjectionStatus.InsulinName"] = Never,
        ["V4BasalInjectionStatus.EstimatedRate"] = Treatments,

        ["V4LoopStatus.Algorithm"] = Devices,
        ["V4LoopStatus.DataSource"] = Devices,
        ["V4LoopStatus.CycleMills"] = Devices,
        ["V4LoopStatus.Failure"] = Devices,
        ["V4LoopStatus.FailureReason"] = Never,
        ["V4LoopStatus.EnactedUntilMills"] = Devices,
        ["V4LoopStatus.WarnFromMills"] = Devices,
        ["V4LoopStatus.UrgentFromMills"] = Devices,
        ["V4LoopStatus.EventualBg"] = DevicesAndGlucose,
        ["V4LoopStatus.EventualBgIsEstimate"] = DevicesAndGlucose,
        ["V4LoopStatus.Iob"] = OnBoard,
        ["V4LoopStatus.Cob"] = OnBoard,
        ["V4LoopStatus.Enacted"] = Devices,

        ["V4LoopEnacted.Mills"] = Devices,
        ["V4LoopEnacted.Rate"] = Devices,
        ["V4LoopEnacted.Duration"] = Devices,
        ["V4LoopEnacted.BolusVolume"] = OnBoard,
    };

    public static IEnumerable<object[]> Properties() => Needs.Keys.Select(property => new object[] { property });

    /// <summary>Every combination of the shareable read scopes that could open a property, and the alerts.</summary>
    private static IEnumerable<HashSet<string>> Grants()
    {
        string[] scopes = [Scope.GlucoseRead, Scope.TreatmentsRead, Scope.DevicesRead, Scope.AlertsRead];
        for (var mask = 0; mask < 1 << scopes.Length; mask++)
            yield return [.. scopes.Where((_, i) => (mask & (1 << i)) != 0)];
        yield return [.. Scope.PublicShareScopes];
    }

    /// <summary>
    /// Every property set to a value of its own, with figures that devices reported, a rate the pump gave and a source
    /// the web app names.
    /// </summary>
    private static V4SummaryResponse Full()
    {
        var summary = RedactionCoverage.PopulatedDistinct<V4SummaryResponse>();
        summary.IobDetail!.Source = OnBoardSource.Pump;
        summary.CobDetail!.Source = OnBoardSource.Algorithm;
        summary.Basal!.Origin = BasalDeliveryOrigin.Manual;
        summary.Loop!.DataSource = DataSources.Rockit;
        return summary;
    }

    [Fact]
    public void EveryPropertyOfTheSummary_SaysWhatAShareNeedsForIt()
    {
        var reached = new HashSet<string>(StringComparer.Ordinal);
        Reach(typeof(V4SummaryResponse));

        reached.Should().BeEquivalentTo(
            Needs.Keys, "a new property needs an entry here, and in ShareView when a share may read it");

        void Reach(Type type)
        {
            foreach (var property in RedactionCoverage.Served(type))
            {
                var name = $"{type.Name}.{property.Name}";
                if (!reached.Add(name) || Needs.TryGetValue(name, out var needs) && needs is null)
                    continue;
                var inner = property.PropertyType.IsGenericType
                    ? property.PropertyType.GetGenericArguments()[0]
                    : property.PropertyType;
                if (inner.IsClass && inner.Namespace == typeof(V4SummaryResponse).Namespace)
                    Reach(inner);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Properties))]
    public void AProperty_IsServedToExactlyTheSharesThatHoldWhatItNeeds(string property)
    {
        RedactionCoverage.Held(Full()).Should().Contain(property, "the fixture must hold what the view may withhold");

        foreach (var granted in Grants())
        {
            var served = RedactionCoverage.Held(WidgetSummaryReadScopeGuard.ShareView(Full(), granted));

            served.Contains(property).Should().Be(
                Needs[property] is { } needs && needs.All(granted.Contains),
                $"the share holds [{string.Join(", ", granted)}]");
        }
    }

    [Fact]
    public void AShareOfEverything_IsServedTheValueOfTheSamePropertyOfTheSummary()
    {
        var differing = new List<string>();
        Compare(Full(), ShareOfEverything(Full()), nameof(V4SummaryResponse));

        differing.Should().BeEmpty("each served property holds the value of its namesake");

        void Compare(object? source, object? served, string path)
        {
            if (source is null || served is null || RedactionCoverage.IsScalar(source.GetType()))
            {
                if (!Equals(source, served))
                    differing.Add($"{path}: {served ?? "null"} in place of {source ?? "null"}");
                return;
            }
            if (source is IEnumerable sourceItems)
            {
                var expected = sourceItems.Cast<object?>().ToList();
                var actual = ((IEnumerable)served).Cast<object?>().ToList();
                if (expected.Count != actual.Count)
                    differing.Add($"{path}: {actual.Count} items in place of {expected.Count}");
                foreach (var (item, i) in expected.Zip(actual).Select((pair, i) => (pair, i)))
                    Compare(item.First, item.Second, $"{path}[{i}]");
                return;
            }

            foreach (var property in RedactionCoverage.Served(source.GetType()))
            {
                if (Needs.TryGetValue($"{source.GetType().Name}.{property.Name}", out var needs) && needs is null)
                    continue;
                Compare(property.GetValue(source), property.GetValue(served), $"{path}.{property.Name}");
            }
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OneUnknownFigure_LeavesTheOtherServed(bool iobKnown, bool cobKnown)
    {
        var summary = Full();
        summary.IobKnown = iobKnown;
        summary.CobKnown = cobKnown;

        var view = ShareOfEverything(summary);

        view.IobKnown.Should().Be(iobKnown);
        view.CobKnown.Should().Be(cobKnown);
        (view.IobDetail is not null).Should().Be(iobKnown);
        (view.CobDetail is not null).Should().Be(cobKnown);
    }

    [Fact]
    public void ADataSourceTheWebAppHasNoNameFor_IsNotServed()
    {
        var summary = Full();
        summary.Loop!.DataSource = "an-uploader";

        ShareOfEverything(summary).Loop!.DataSource.Should().BeNull();
    }

    [Fact]
    public void ACalculatedFigure_IsNotServed()
    {
        var summary = Full();
        summary.IobDetail!.Source = OnBoardSource.Calculated;
        summary.CobDetail!.Source = OnBoardSource.Calculated;

        var view = ShareOfEverything(summary);

        view.IobKnown.Should().BeFalse();
        view.Iob.Should().Be(0);
        view.IobDetail.Should().BeNull();
        view.CobKnown.Should().BeFalse();
        view.Cob.Should().Be(0);
        view.CobDetail.Should().BeNull();
    }

    [Fact]
    public void ARateThatIsOnlyTheSchedules_IsNotServed()
    {
        var summary = Full();
        summary.Basal!.Origin = BasalDeliveryOrigin.Inferred;

        ShareOfEverything(summary).Basal.Should().BeNull();
    }

    private static V4SummaryResponse ShareOfEverything(V4SummaryResponse summary) =>
        WidgetSummaryReadScopeGuard.ShareView(summary, Scope.PublicShareScopes);

    [Theory]
    [InlineData(Scope.GlucoseRead, true)]
    [InlineData(Scope.TreatmentsRead, true)]
    [InlineData(Scope.DevicesRead, true)]
    [InlineData(Scope.AlertsRead, false)]
    public async Task AShare_IsAdmittedByAScopeThatServesItAValue(string scope, bool admitted)
    {
        var service = new Mock<IWidgetSummaryService>();
        service
            .Setup(s => s.GetSummaryAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<SummaryAlarmViewer?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Full());

        var result = await ControllerFor(service, scope, isShare: true).GetSummary();

        if (admitted)
        {
            result.Result.Should().BeOfType<OkObjectResult>()
                .Which.Value.Should().BeOfType<V4SummaryResponse>().Which.Alarm.Should().BeNull();
            return;
        }

        result.Result.Should().BeOfType<ScopeForbiddenResult>()
            .Which.Scopes.Should().BeEquivalentTo(WidgetSummaryReadScopeGuard.ShareAdmissionScopes);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AMemberWithAlertsOnly_IsStillServedTheAlarm()
    {
        var service = new Mock<IWidgetSummaryService>();
        service
            .Setup(s => s.GetSummaryAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<SummaryAlarmViewer?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Full());

        var result = await ControllerFor(service, Scope.AlertsRead, isShare: false).GetSummary();

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<V4SummaryResponse>().Which.Alarm.Should().NotBeNull();
    }

    private static SummaryController ControllerFor(
        Mock<IWidgetSummaryService> service, string scope, bool isShare, params string[] otherScopes)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = new HashSet<string>([scope, .. otherScopes]);
        httpContext.Items["AuthContext"] = new AuthContext { IsAuthenticated = !isShare, SubjectId = Guid.NewGuid() };
        if (isShare)
            httpContext.SetShareAccess();

        return new SummaryController(service.Object, NullLogger<SummaryController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    [Theory]
    [InlineData(true, Scope.TherapyRead)]
    [InlineData(false, Scope.AlertsRead, Scope.TreatmentsRead, Scope.DevicesRead)]
    public async Task TheTherapyProfile_IsReadOnlyForAMemberWithItsScope(bool read, params string[] otherScopes)
    {
        var service = new Mock<IWidgetSummaryService>();
        service
            .Setup(s => s.GetSummaryAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<SummaryAlarmViewer?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Full());

        await ControllerFor(service, Scope.GlucoseRead, isShare: false, otherScopes).GetSummary();

        service.Verify(
            s => s.GetSummaryAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<SummaryAlarmViewer?>(), read, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData(Scope.AlertsRead, false, true)]
    [InlineData(Scope.GlucoseRead, false, false)]
    [InlineData(Scope.GlucoseRead, true, false)]
    [InlineData(Scope.GlucoseRead, true, false, Scope.AlertsRead)]
    public async Task TheAlarm_IsAskedForOnlyByAMemberWhoReadsAlerts(
        string scope, bool isShare, bool asked, params string[] otherScopes)
    {
        var service = new Mock<IWidgetSummaryService>();
        service
            .Setup(s => s.GetSummaryAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<SummaryAlarmViewer?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Full());
        var controller = ControllerFor(service, scope, isShare, otherScopes);
        var subject = controller.HttpContext.GetSubjectId();

        await controller.GetSummary();

        var expected = asked ? new SummaryAlarmViewer(subject) : null;
        service.Verify(
            s => s.GetSummaryAsync(It.IsAny<int>(), It.IsAny<bool>(), expected, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
