using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Attributes;

/// <summary>
/// Marks a V4 controller whose writes reach records v1 and v3 serve as treatments. What an action wrote goes upstream
/// once it ends, also when it failed after a write committed (<see cref="IV4TreatmentWrites"/>).
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SendsTreatmentsUpstreamAttribute : ActionFilterAttribute
{
    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method))
        {
            await next();
            return;
        }

        var writes = context.HttpContext.RequestServices.GetRequiredService<IV4TreatmentWrites>();
        writes.Begin();
        try
        {
            await next();
        }
        finally
        {
            await writes.EndAsync();
        }
    }
}
