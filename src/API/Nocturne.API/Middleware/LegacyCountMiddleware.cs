using System.Text.RegularExpressions;
using Microsoft.Extensions.Primitives;

namespace Nocturne.API.Middleware;

/// <summary>
/// Refuses a v1 request whose <c>count</c> is not a whole number of documents, the way Nightscout
/// 15.0.9 does for every read under <c>/api/v1</c> (<c>lib/api/index.js</c>, <c>validateCount</c>).
/// </summary>
/// <remarks>
/// <para>
/// A read takes <c>0</c> or more, and <c>0</c> reads as no count (the routes map it through
/// <see cref="Helpers.LegacyReadLimits.ZeroAsAbsent"/>). A delete takes 1 or more. A negative number,
/// text, an exponent, a number followed by text and a repeated <c>count</c> are all refused with 400
/// <c>Bad count</c>. A number followed by <c>?</c> is read as that number, because oref0 appends its
/// credential to the query with a second <c>?</c>. A save or an update does not use <c>count</c>, so
/// it is never refused for one.
/// </para>
/// <para>
/// Runs after <see cref="V2FallbackMiddleware"/>, so a v2 path served by the v1 routes is covered.
/// The root <c>/pebble</c> route is outside Nightscout's v1 router and is not covered.
/// </para>
/// </remarks>
public partial class LegacyCountMiddleware
{
    private const string CountKey = "count";
    private const string ReadDescription = "count must be a whole number of documents, 0 or greater";
    private const string DeleteDescription = "count must be a whole number of documents, 1 or greater";

    private static readonly PathString V1Prefix = new("/api/v1");

    private readonly RequestDelegate _next;

    /// <summary>
    /// Creates a new instance of <see cref="LegacyCountMiddleware"/>.
    /// </summary>
    /// <param name="next">The next middleware in the pipeline.</param>
    public LegacyCountMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    /// <summary>
    /// Answers 400 for a refused <c>count</c>, and otherwise continues the pipeline.
    /// </summary>
    /// <param name="context">The current HTTP context.</param>
    /// <returns>A task that completes when the middleware has finished processing.</returns>
    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;

        if (
            request.Path.StartsWithSegments(V1Prefix, StringComparison.OrdinalIgnoreCase)
            && request.Query.TryGetValue(CountKey, out var values)
            && Refusal(request.Method, values, request) is { } description
        )
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(
                new { status = StatusCodes.Status400BadRequest, message = "Bad count", description }
            );
            return;
        }

        await _next(context);
    }

    private static string? Refusal(string method, StringValues values, HttpRequest request)
    {
        if (values.Count == 1 && string.IsNullOrEmpty(values[0]))
        {
            return null;
        }

        var isDelete = HttpMethods.IsDelete(method);

        if (!isDelete && !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
        {
            return null;
        }

        var text = values.Count == 1 ? values[0] : null;

        if (!isDelete && text is not null && LeadingCount(text) is { } leading)
        {
            Replace(request, leading);
            return null;
        }

        if (isDelete)
        {
            return IsWholeCount(text) && !IsZero(text) ? null : DeleteDescription;
        }

        return IsWholeCount(text) ? null : ReadDescription;
    }

    private static void Replace(HttpRequest request, string count)
    {
        var query = request.Query.ToDictionary(pair => pair.Key, pair => pair.Value);
        query[CountKey] = count;
        request.Query = new QueryCollection(query);
    }

    private static bool IsWholeCount(string? text) =>
        text is not null
        && WholeNumber().IsMatch(text)
        && decimal.Parse(text.Trim()) <= SafeIntegerMax;

    private static bool IsZero(string? text) => text is not null && ZeroNumber().IsMatch(text);

    private static string? LeadingCount(string text) =>
        LeadingNumber().Match(text) is { Success: true } match ? match.Groups[1].Value : null;

    private const decimal SafeIntegerMax = 9_007_199_254_740_991m;

    [GeneratedRegex(@"^\s*\d+\s*$")]
    private static partial Regex WholeNumber();

    [GeneratedRegex(@"^\s*0+\s*$")]
    private static partial Regex ZeroNumber();

    [GeneratedRegex(@"^\s*(\d+)\?")]
    private static partial Regex LeadingNumber();
}
