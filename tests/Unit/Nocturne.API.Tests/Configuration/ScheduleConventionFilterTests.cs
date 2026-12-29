using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V2;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Services.ProfileActivations;

namespace Nocturne.API.Tests.Configuration;

[Trait("Category", "Unit")]
public class ScheduleConventionFilterTests
{
    private static async Task<ScheduleReading> ReadingFor(Type controller)
    {
        var convention = new ScheduleConvention();
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(convention).BuildServiceProvider(),
        };
        var action = new ActionContext(
            http, new RouteData(), new ControllerActionDescriptor { ControllerTypeInfo = controller.GetTypeInfo() });
        var executing = new ActionExecutingContext(action, [], new Dictionary<string, object?>(), new object());

        await new ScheduleConventionFilter().OnActionExecutionAsync(
            executing, () => Task.FromResult(new ActionExecutedContext(action, [], new object())));

        return convention.Reading;
    }

    [Theory]
    [InlineData(typeof(Nocturne.API.Controllers.V1.IobController))]
    [InlineData(typeof(PropertiesController))]
    public async Task AV1OrV2Controller_ReadsActivationsAsNightscoutDoes(Type controller) =>
        (await ReadingFor(controller)).Should().Be(ScheduleReading.Nightscout);

    [Theory]
    [InlineData(typeof(TreatmentsController))]
    [InlineData(typeof(RetrospectiveController))]
    public async Task AnyOtherController_ReadsActivationsAsAapsDoes(Type controller) =>
        (await ReadingFor(controller)).Should().Be(ScheduleReading.Aaps);
}
