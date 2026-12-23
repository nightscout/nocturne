using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Services.Treatments;

namespace Nocturne.API.Attributes;

/// <summary>
/// Marks a V4 controller whose writes reach records v1 and v3 serve as treatments. What an action wrote goes upstream
/// once it ends, also when it failed after a write committed (<see cref="V4TreatmentWrites"/>).
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SendsTreatmentsUpstreamAttribute : ActionFilterAttribute
{
    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) || HttpMethods.IsOptions(http.Request.Method))
        {
            await next();
            return;
        }

        var writes = http.RequestServices.GetRequiredService<V4TreatmentWrites>();
        writes.Collect();
        await next();
        await writes.SendAsync();
    }
}

internal static class TreatmentsUpstreamExtensions
{
    /// <inheritdoc cref="V4TreatmentWrites.FoodsWrittenAsync"/>
    public static Task FoodsWrittenAsync(this HttpContext? http, Guid carbIntakeId, CancellationToken ct) =>
        http?.RequestServices?.GetService<V4TreatmentWrites>()?.FoodsWrittenAsync(carbIntakeId, ct) ?? Task.CompletedTask;
}
