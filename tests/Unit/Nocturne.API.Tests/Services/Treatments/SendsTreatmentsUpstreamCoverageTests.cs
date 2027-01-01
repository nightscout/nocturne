using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Controllers.V4.Devices;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Tests.Services.Treatments;

/// <summary>A V4 controller handed what writes a treatment's records sends what it writes upstream.</summary>
[Trait("Category", "Unit")]
public class SendsTreatmentsUpstreamCoverageTests
{
    private static readonly Type[] Writers =
    [
        .. typeof(LegacyTreatmentRepositories).GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType)
            .Except([typeof(ICategoryReadContext)]),
        typeof(IStateSpanService), typeof(ITrackerService), typeof(IMealMatchLinker), typeof(IInAppNotificationService),
    ];

    private static readonly IReadOnlyDictionary<Type, string> SendsNothing = new Dictionary<Type, string>
    {
        [typeof(SiteRotationController)] = "Its only write stores the settings of the body map.",
        [typeof(StatisticsController)] = "Its POSTs calculate and store nothing.",
        [typeof(ProfileActivationsController)] = "v1 and v3 do not serve a switch recorded through V4, and V4 changes no uploaded one.",
    };

    private static bool Writes(Type controller) => controller.GetMethods().Any(m =>
        m.GetCustomAttributes<HttpMethodAttribute>().Any(a => a.HttpMethods.Any(verb => verb != "GET")));

    [Fact]
    public void EveryV4ControllerThatWritesATreatmentsRecords_SendsThem()
    {
        var controllers = typeof(SendsTreatmentsUpstreamAttribute).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsAssignableTo(typeof(ControllerBase)) && t.Namespace!.Contains(".V4") && Writes(t))
            .Where(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Any(p => Writers.Contains(p.ParameterType)))
            .ToList();

        controllers.Should().Contain([typeof(BolusController), typeof(NutritionController), typeof(MealMatchingController)]);
        controllers.Where(t => t.GetCustomAttribute<SendsTreatmentsUpstreamAttribute>(inherit: true) is null)
            .Should().BeEquivalentTo(SendsNothing.Keys);
    }
}
