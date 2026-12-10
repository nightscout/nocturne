using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Primitives;
using Nocturne.API.Configuration;
using Nocturne.API.Helpers;
using Nocturne.Core.Models.Queries;

namespace Nocturne.API.Middleware;

/// <summary>
/// Applies Nightscout 15.0.9's rule for <c>count</c> on a v1 or v2 request (<c>lib/api/index.js</c>,
/// <c>validateCount</c> and <c>tolerateCount</c>; its v2 router mounts the v1 app first, so v2 routes
/// follow it too): refuses a <c>count</c> that is not a whole number of documents, and rewrites the
/// two shapes it tolerates before a route reads them.
/// </summary>
/// <remarks>
/// <para>
/// A read takes <c>0</c> or more. A delete takes 1 or more. A negative number, text, an exponent, a
/// number followed by text and a repeated <c>count</c> are all refused with 400 <c>Bad count</c>. A
/// save or an update does not use <c>count</c>, so it is never refused for one.
/// </para>
/// <para>
/// A number followed by <c>?</c> is read as that number, because oref0 appends its credential to the
/// query with a second <c>?</c>. A zero count is read as no count, or, when the <c>find</c> bounds a
/// date field from both sides, as <see cref="NoLimitCount"/>, which each route then caps at its own
/// ceiling in <see cref="Helpers.LegacyReadLimits"/>. The routes only ever see the rewritten query,
/// so none of them decides what zero means. Both tolerated shapes are answered with
/// <c>Deprecation</c> and <c>Warning</c> headers; neither the count nor the credential behind it is
/// echoed. The window is read from the bracket form of <c>find</c> only, as Nightscout reads it: a
/// JSON <c>find</c> string is not an object there.
/// </para>
/// <para>
/// Runs after <see cref="V2FallbackMiddleware"/>. The root <c>/pebble</c> route is outside
/// Nightscout's v1 router and is not covered.
/// </para>
/// </remarks>
public partial class LegacyCountMiddleware
{
    /// <summary>
    /// The count a zero count with a date window becomes: the largest 32-bit integer, as in Nightscout.
    /// </summary>
    public const string NoLimitCount = "2147483647";

    private const string CountKey = "count";
    private const string LeadingWarning =
        "a count followed by other text is deprecated (API_V1_COUNT_LEADING_NUMBER) and may be refused by a future major release; send count as a whole number only";
    private const string ZeroWarning =
        "count=0 is deprecated (API_V1_COUNT_ZERO_WINDOW) and may be refused by a future major release; send a whole number of documents, 1 or greater";

    private static readonly IReadOnlySet<string> DateFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "date", "dateString", "created_at", "mills", "sysTime", "startDate", "srvCreated", "srvModified",
    };

    private const string ReadDescription = "count must be a whole number of documents, 0 or greater";
    private const string DeleteDescription = "count must be a whole number of documents, 1 or greater";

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
            NightscoutApiPath.Version(request.Path) is 1 or 2
            && request.Query.TryGetValue(CountKey, out var values)
            && Refusal(context, values) is { } description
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

    private static string? Refusal(HttpContext context, StringValues values)
    {
        var request = context.Request;
        var method = request.Method;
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

        if (isDelete)
        {
            return IsWholeCount(text) && !IsZero(text) ? null : DeleteDescription;
        }

        if (text is not null && LeadingCount(text) is { } leading)
        {
            Replace(request, leading);
            Deprecate(context.Response, LeadingWarning);
            text = leading;
        }

        if (IsZero(text))
        {
            Replace(request, HasDateWindow(request) ? NoLimitCount : null);
            Deprecate(context.Response, ZeroWarning);
            return null;
        }

        return IsWholeCount(text) ? null : ReadDescription;
    }

    private static bool HasDateWindow(HttpRequest request) =>
        FindQuery.Parse(LegacyFindQueryString.Resolve(request, null)).BoundsFromBothSides(DateFields);

    private static void Deprecate(HttpResponse response, string warning)
    {
        response.Headers["Deprecation"] = "true";
        response.Headers["Warning"] = $"299 - \"{warning}\"";
    }

    private static void Replace(HttpRequest request, string? count)
    {
        var query = request.Query.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        if (count is null)
        {
            query.Remove(CountKey);
        }
        else
        {
            query[CountKey] = count;
        }

        request.Query = new QueryCollection(query);
    }

    private static bool IsWholeCount(string? text) =>
        text is not null && WholeNumber().IsMatch(text) && IsSafeInteger(text.Trim().TrimStart('0'));

    private static bool IsSafeInteger(string digits) =>
        digits.Length == 0
        || (digits.Length <= SafeIntegerDigits
            && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value <= SafeIntegerMax);

    private static bool IsZero(string? text) => text is not null && ZeroNumber().IsMatch(text);

    private static string? LeadingCount(string text) =>
        LeadingNumber().Match(text) is { Success: true } match ? match.Groups[1].Value : null;

    private const long SafeIntegerMax = 9_007_199_254_740_991;

    private const int SafeIntegerDigits = 16;

    [GeneratedRegex(@"^\s*[0-9]+\s*$")]
    private static partial Regex WholeNumber();

    [GeneratedRegex(@"^\s*0+\s*$")]
    private static partial Regex ZeroNumber();

    [GeneratedRegex(@"^\s*([0-9]+)\?")]
    private static partial Regex LeadingNumber();
}
