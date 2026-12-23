using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Services.Treatments;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Attributes;

/// <summary>
/// Marks a V4 controller whose writes reach records v1 and v3 serve as treatments. What an action wrote goes upstream
/// once it ends, also when it failed after a write committed (<see cref="V4TreatmentWrites"/>).
/// </summary>
/// <remarks>
/// The send has a scope of its own, so an upstream that is slow or gone holds the answer for <see cref="AnswerWithin"/>
/// at most and the send goes on after it. The scope reads as no one, since the caller is told nothing of what it reads
/// and a member limited to the last day may write a dose dated before it. A send still going when the API stops is
/// lost, as is any the upstream refused: the next edit of the treatment sends it, and a deleted one keeps its copy.
/// </remarks>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SendsTreatmentsUpstreamAttribute : ActionFilterAttribute
{
    private const string AuditEndpoint = "write-back:v4";

    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(5);

    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) || HttpMethods.IsOptions(http.Request.Method)
            || http.RequestServices.GetService<ITreatmentUpstream>() is null)
        {
            await next();
            return;
        }

        var changes = http.RequestServices.GetRequiredService<V4TreatmentChanges>();
        changes.Collecting = true;
        await next();
        changes.Collecting = false;
        if (changes.IsEmpty)
            return;

        var scopes = http.RequestServices.GetRequiredService<IServiceScopeFactory>();
        var tenant = http.RequestServices.GetRequiredService<ITenantAccessor>().Context;
        Task sending;
        using (ExecutionContext.SuppressFlow())
            sending = Task.Run(() => SendAsync(scopes, tenant, changes));
        await Task.WhenAny(sending, Task.Delay(AnswerWithin));
    }

    private static async Task SendAsync(IServiceScopeFactory scopes, TenantContext? tenant, V4TreatmentChanges changes)
    {
        await using var scope = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
        try
        {
            await scope.ServiceProvider.GetRequiredService<V4TreatmentWrites>().SendAsync(changes);
        }
        catch (Exception ex)
        {
            scope.ServiceProvider.GetRequiredService<ILogger<SendsTreatmentsUpstreamAttribute>>().LogWarning(
                ex, "{Written} written and {Deleted} deleted treatment records were not sent upstream", changes.Written.Count, changes.Deleted.Count);
        }
    }
}
