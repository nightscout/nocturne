using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Filters;

/// <summary>
/// Puts the treatments of a request that is refused while its body is read into the rejected uploads, each that loses a
/// dose that is no number (<see cref="ITreatmentService.RecordUnreadUploadAsync"/>). The answer does not change, whatever
/// becomes of this. The action needs <see cref="BufferRequestBodyAttribute"/> too.
/// </summary>
/// <remarks>The caller may write treatments: the scope of the action is checked before its body is read.</remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class KeepsUnreadDosesAttribute : Attribute, IAsyncActionFilter, IOrderedFilter
{
    /// <summary>Before the filter that answers a body that could not be bound, whose order is -2000.</summary>
    public int Order => -2001;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!context.ModelState.IsValid)
            await KeepAsync(context);
        await next();
    }

    private static async Task KeepAsync(ActionExecutingContext context)
    {
        var services = context.HttpContext.RequestServices;
        try
        {
            var sent = await context.HttpContext.Request.ReadBufferedJsonAsync(CancellationToken.None);
            await services.GetRequiredService<ITreatmentService>().RecordUnreadUploadAsync(
                sent, services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions, context.RouteData.Values["id"] as string);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not JSON, or text that is no UTF-8. The exception can quote the body, so only its type is logged.
            services.GetRequiredService<ILogger<KeepsUnreadDosesAttribute>>()
                .LogDebug("A refused body could not be searched for doses: {Kind}", ex.GetType().Name);
        }
    }
}
