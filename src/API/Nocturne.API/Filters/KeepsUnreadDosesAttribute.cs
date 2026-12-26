using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Filters;

/// <summary>
/// Puts the treatments of a request that is refused while its body is read into the rejected uploads, each that holds a
/// dose that is no number (<see cref="ITreatmentService.RecordUnreadUploadAsync"/>). The answer does not change.
/// The action needs <see cref="BufferRequestBodyAttribute"/> too.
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
            await KeepAsync(context.HttpContext);
        await next();
    }

    private static async Task KeepAsync(HttpContext http)
    {
        JsonElement sent;
        try
        {
            sent = await http.Request.ReadBufferedJsonAsync(http.RequestAborted);
        }
        catch (JsonException)
        {
            return;
        }

        await http.RequestServices.GetRequiredService<ITreatmentService>().RecordUnreadUploadAsync(sent);
    }
}
