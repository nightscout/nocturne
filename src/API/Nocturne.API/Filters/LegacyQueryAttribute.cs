using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Authorization;
using Nocturne.API.Helpers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Filters;

/// <summary>
/// Answers 400 with the reason for a v1 query that cannot be answered, where an empty list would look like
/// no data: a <c>find</c> that <see cref="FindQuery.Refusal"/> refuses, a <c>sort</c> that
/// <see cref="LegacyReadSort.Refusal"/> refuses, and, on a count, the <c>pipeline</c> Nightscout refuses.
/// </summary>
/// <remarks>
/// Belongs on every v1 action that applies the request's <c>find</c>. An action that ignores it, such as
/// <c>entries/current</c>, answers a bad one in Nightscout too, and so do an entry's own routes and
/// <c>echo</c> for an ObjectId, which replaces the whole query. A treatment or device status route adds its id to the
/// query instead, so there a bad find is refused before anything is deleted. A caller without the scope is answered 401 or 403 before the query is judged.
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

    /// <summary>Whether the action lists entries, ordered only when <see cref="LegacyReadSort.AppliesToEntriesList"/>.</summary>
    public bool SortsEntriesList { get; init; }

    /// <summary>Whether the action counts records.</summary>
    public bool Counts { get; init; }

    /// <inheritdoc />
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        var route = context.RouteData.Values;
        var entryId = collection == "entries" ? route["id"] ?? route["spec"] : null;
        if (MongoObjectId.IsObjectIdAnyCase((entryId ?? (route.ContainsKey("echo") ? route["spec"] : null)) as string))
            return;

        var queried = (collection ?? route["storage"] as string ?? route["echo"] as string ?? "").ToLowerInvariant();
        context.Result = ScopeRefusal(context.HttpContext, queried);
        if (context.Result is null && Refusal(context.HttpContext.Request, queried) is { } reason)
            context.Result = new BadRequestObjectResult(new { status = StatusCodes.Status400BadRequest, message = reason });
    }

    /// <summary>
    /// The refusal of a scope the action decides for itself, which would otherwise come after the query's. An
    /// unknown collection is left to the action, whose own answer names those it serves.
    /// </summary>
    private ActionResult? ScopeRefusal(HttpContext http, string queried) =>
        queried == "activity" ? Counts ? ActivityReadScopeGuard.RefuseUnlessEveryCategory(http) : null
        : collection is null && LegacyStorageReadScopes.RequiredReadScope(queried) is not null
            ? LegacyStorageReadScopes.RefuseRead(http, queried)
            : null;

    private string? Refusal(HttpRequest request, string queried)
    {
        if (Counts && request.Query.Keys.Any(key => key == "pipeline" || key.StartsWith("pipeline[", StringComparison.Ordinal)))
            return PipelineRefusal;

        var find = FindQuery.Parse(
            LegacyFindQueryString.Resolve(request, request.Query["find"]),
            queried == "treatments" ? FindQuery.TreatmentBareRegexFields : null);

        var sorts = Sorts || (SortsEntriesList && LegacyReadSort.AppliesToEntriesList(request));
        return find.Refusal(DateFieldOf(queried)) ?? (sorts ? LegacyReadSort.Refusal(request, queried) : null);
    }

    /// <summary>The <c>dateField</c> of the collection's <c>queryOpts</c> in Nightscout.</summary>
    private static string DateFieldOf(string collection) => collection switch
    {
        "entries" => "date",
        "profile" => "startDate",
        _ => "created_at",
    };
}
