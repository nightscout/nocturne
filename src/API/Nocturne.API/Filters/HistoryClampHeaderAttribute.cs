using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Extensions;
using Nocturne.Core.Constants;

namespace Nocturne.API.Filters;

/// <summary>
/// Marks a response to a caller who reads the last 24 hours only. The bridge relays records of any age to
/// a <c>/storage</c> socket, so it admits none whose reads carry the mark.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class HistoryClampHeaderAttribute : ResultFilterAttribute
{
    public override void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.HttpContext.IsCallerHistoryClamped())
            context.HttpContext.Response.Headers[ServiceNames.Headers.HistoryClamped] = "true";
    }
}
