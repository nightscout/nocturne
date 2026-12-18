using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.OpenApi;
using Nocturne.API.Services.ProfileActivations;

namespace Nocturne.API.Configuration;

/// <summary>
/// Action filter, registered globally, that reads profile activations as Nightscout does for a v1 or v2
/// controller (<see cref="ScheduleReading.Nightscout"/>).
/// </summary>
internal sealed class ScheduleConventionFilter : IAsyncActionFilter
{
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is ControllerActionDescriptor { ControllerTypeInfo.Namespace: { } ns }
            && (ApiDocumentMembership.InVersion(ns, "V1") || ApiDocumentMembership.InVersion(ns, "V2")))
            context.HttpContext.RequestServices.GetRequiredService<ScheduleConvention>().Reading = ScheduleReading.Nightscout;

        return next();
    }
}
