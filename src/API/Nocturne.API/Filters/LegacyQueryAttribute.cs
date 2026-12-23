using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Helpers;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Filters;

/// <summary>
/// Answers 400 with the reason for a v1 query that cannot be answered, where an empty list would look like
/// no data: a <c>find</c> that <see cref="FindQuery.Refusal"/> refuses, a <c>sort</c> that
/// <see cref="LegacyReadSort.Refusal"/> refuses, and, on a count, the <c>pipeline</c> Nightscout refuses.
/// </summary>
/// <remarks>
/// Belongs on every v1 action that applies the request's <c>find</c>. An action that ignores it, such as
/// <c>entries/current</c>, answers a bad one in Nightscout too. Runs after the scope filters, so a caller
/// without the scope is answered 401 or 403.
/// </remarks>
/// <param name="collection">
/// The collection the action queries, or <see langword="null"/> when its <c>storage</c> or <c>echo</c> route
/// value names it.
/// </param>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LegacyQueryAttribute(string? collection = null) : ActionFilterAttribute
{
    private const string PipelineRefusal =
        "The pipeline parameter is not supported by the Nightscout API v1. "
        + "Use find[...] to filter the records a count is taken over.";

    /// <summary>Whether the action lists records, and so orders them.</summary>
    public bool Sorts { get; init; }

    /// <summary>Whether the action counts records.</summary>
    public bool Counts { get; init; }

    /// <inheritdoc />
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (Refusal(context.HttpContext.Request, context.RouteData.Values) is { } reason)
            context.Result = new BadRequestObjectResult(new { status = StatusCodes.Status400BadRequest, message = reason });
    }

    private string? Refusal(HttpRequest request, RouteValueDictionary route)
    {
        if (Counts && request.Query.Keys.Any(key => key == "pipeline" || key.StartsWith("pipeline[", StringComparison.Ordinal)))
            return PipelineRefusal;

        var queried = (collection ?? route["storage"] as string ?? route["echo"] as string ?? "").ToLowerInvariant();
        var find = FindQuery.Parse(
            LegacyFindQueryString.Resolve(request, request.Query["find"]),
            queried == "treatments" ? FindQuery.TreatmentBareRegexFields : null);

        return find.Refusal(DateFieldOf(queried)) ?? (Sorts ? LegacyReadSort.Refusal(request, queried) : null);
    }

    /// <summary>The <c>dateField</c> of the collection's <c>queryOpts</c> in Nightscout.</summary>
    private static string DateFieldOf(string collection) => collection switch
    {
        "entries" => "date",
        "profile" => "startDate",
        _ => "created_at",
    };
}
