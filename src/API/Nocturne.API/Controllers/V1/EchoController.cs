using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Filters;
using Nocturne.API.Helpers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Controllers.V1;

/// <summary>
/// Nightscout echo: shows how a query is read, without running it. A client can check a <c>find</c> it built.
/// </summary>
/// <param name="timeProvider">Clock the default find window is measured from.</param>
[ApiController]
[Tags("V1")]
[Route("api/v1/echo")]
[ErrorEnvelope]
public class EchoController(TimeProvider timeProvider) : ControllerBase
{
    private static readonly string[] Credentials = ["token", "secret"];

    /// <summary>
    /// Shows the query a read of the collection runs for the request's parameters, with the default time window it adds
    /// </summary>
    /// <param name="echo">The collection (entries, treatments, devicestatus)</param>
    /// <param name="model">Record type, which replaces any <c>find[type]</c></param>
    /// <param name="spec">Record id, which replaces the whole <c>find</c></param>
    /// <returns>The query, the parameters it was built from, and the collection</returns>
    [HttpGet("{echo}/{model?}/{spec?}")]
    [LegacyQuery]
    [ScopeDecidedBy(typeof(LegacyStorageReadScopes), nameof(LegacyStorageReadScopes.RefuseRead))]
    [NightscoutEndpoint("/api/v1/echo/:echo/:model?/:spec?")]
    [ProducesResponseType(typeof(LegacyQueryEcho), 200)]
    [ProducesResponseType(400)]
    public ActionResult<LegacyQueryEcho> GetQueryEcho(string echo, string? model = null, string? spec = null)
    {
        var storage = echo.ToLowerInvariant();
        if (!TimeQueryController.SliceableStorage.Contains(storage))
            return BadRequest($"Storage must be one of: {string.Join(", ", TimeQueryController.SliceableStorage)}");
        if (LegacyStorageReadScopes.RefuseRead(HttpContext, storage) is { } refusal)
            return refusal;

        var input = LegacyFindQueryString.ToObject(
            Request.Query.Where(p => !Credentials.Contains(p.Key, StringComparer.OrdinalIgnoreCase)));
        var find = LegacyFindQueryString.Resolve(Request, Request.Query["find"]);
        if (MongoObjectId.IsObjectIdAnyCase(spec))
        {
            input = new Dictionary<string, object> { ["find"] = new Dictionary<string, object> { ["_id"] = spec! } };
            find = $"find[_id]={spec}";
        }
        else if (model is not null)
        {
            var named = input.GetValueOrDefault("find") as Dictionary<string, object> ?? [];
            named["type"] = model;
            input["find"] = named;
            find = LegacyFindQueryString.WithType(find, model);
        }

        var now = timeProvider.GetUtcNow();
        var windowed = storage == "entries"
            ? LegacyFindDateWindow.Apply(find, now, "date", windowUnfiltered: true, boundNewest: true)
            : LegacyFindDateWindow.Apply(find, now);

        return Ok(new LegacyQueryEcho(
            FindQuery.Parse(windowed, storage == "treatments" ? FindQuery.TreatmentBareRegexFields : null).ToQueryObject(),
            input,
            new Dictionary<string, string?> { ["echo"] = echo, ["model"] = model, ["spec"] = spec }
                .Where(p => p.Value is not null)
                .ToDictionary(),
            storage));
    }
}

/// <summary>How a v1 query is read.</summary>
/// <param name="Query">The query that a read runs.</param>
/// <param name="Input">The parameters of the request, without its credentials.</param>
/// <param name="Params">The route parameters.</param>
/// <param name="Storage">The collection.</param>
public sealed record LegacyQueryEcho(
    Dictionary<string, object> Query,
    Dictionary<string, object> Input,
    Dictionary<string, string?> Params,
    string Storage);
