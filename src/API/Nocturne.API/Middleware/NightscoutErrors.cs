using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Nocturne.API.Configuration;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Middleware;

/// <summary>
/// Gives the errors the framework answers on a <c>/api/v3/</c> path the <c>{status, message}</c> body Nightscout
/// 15.0.9 answers every v3 error with (<c>lib/api3/const.json</c>), which AAPS writes to the log its user reads, and a
/// 401 on a <c>/api/v1/</c> path the body Nightscout's v1 answers it with. A controller's own refusals have the v3
/// body already.
/// </summary>
/// <remarks>
/// An error with no body, a challenge of the authorization middleware included, reaches the status code pages, a status
/// an action or its filters answer reaches <see cref="NightscoutClientErrorFactory"/>, and a request that cannot be
/// bound the <see cref="ApiBehaviorOptions"/>.
/// </remarks>
internal sealed class NightscoutErrors : IConfigureOptions<StatusCodePagesOptions>, IPostConfigureOptions<ApiBehaviorOptions>
{
    internal const string UnknownOperation = "Bad operation or collection";
    internal const string BadBody = "Bad or missing request body";
    internal const string BadCredential = "Missing or bad access token or JWT";

    internal static bool IsV3(HttpContext context) => NightscoutApiPath.Version(context.Request.Path) == 3;

    /// <summary>
    /// The Nightscout body of <paramref name="status"/> on the path of the request, or null where the framework's own
    /// body stands.
    /// </summary>
    internal static object? BodyOf(HttpContext context, int status) => (NightscoutApiPath.Version(context.Request.Path), status) switch
    {
        (3, _) => ApiErrorEnvelope.V3(status, MessageOf(context, status)),
        (1, StatusCodes.Status401Unauthorized) => ApiErrorEnvelope.V1Unauthorized,
        _ => null,
    };

    public void Configure(StatusCodePagesOptions options)
    {
        var inner = options.HandleAsync;
        options.HandleAsync = context =>
        {
            var http = context.HttpContext;
            // Nightscout has no route for the method, so it answers one as it answers an unknown path. It does answer HEAD.
            if (IsV3(http) && http.Response.StatusCode == StatusCodes.Status405MethodNotAllowed && !HttpMethods.IsHead(http.Request.Method))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                http.Response.Headers.Remove("Allow");
                return WriteAsync(ApiErrorEnvelope.V3(StatusCodes.Status404NotFound, UnknownOperation));
            }

            return BodyOf(http, http.Response.StatusCode) is { } body ? WriteAsync(body) : inner(context);

            Task WriteAsync(object body) => http.Response.WriteAsJsonAsync(
                body,
                ApiErrorEnvelope.NightscoutOptions,
                ApiErrorEnvelope.ContentType,
                http.RequestAborted);
        };
    }

    public void PostConfigure(string? name, ApiBehaviorOptions options)
    {
        var inner = options.InvalidModelStateResponseFactory;
        options.InvalidModelStateResponseFactory = context =>
            IsV3(context.HttpContext) ? new BadRequestObjectResult(ApiErrorEnvelope.V3(StatusCodes.Status400BadRequest, UnreadMessage(context))) : inner(context);
    }

    private static string MessageOf(HttpContext context, int status) => status switch
    {
        StatusCodes.Status401Unauthorized => BadCredential,
        StatusCodes.Status404NotFound when context.GetEndpoint() is null => UnknownOperation,
        _ => ReasonPhrases.GetReasonPhrase(status),
    };

    /// <summary>
    /// The refusal of a caller without <paramref name="scopes"/>. It names the permission Nightscout asks of the request
    /// (<c>lib/api3/generic</c>), in the words of the page the caller's token was made on.
    /// </summary>
    internal static IActionResult MissingPermission(HttpRequest request, IReadOnlyList<string> scopes)
    {
        var collection = request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2);
        var operation = request.Method.ToUpperInvariant() switch
        {
            _ when scopes.Contains(Scope.SettingsAdmin) => "admin",
            "POST" => "create",
            "PUT" or "PATCH" => "update",
            "DELETE" => "delete",
            _ => "read",
        };
        return new ObjectResult(ApiErrorEnvelope.V3(
            StatusCodes.Status403Forbidden, $"Missing permission api:{collection?.ToLowerInvariant()}:{operation}"))
        {
            StatusCode = StatusCodes.Status403Forbidden,
        };
    }

    /// <summary>What could not be read, without the parser's own words, which name the server's types.</summary>
    private static string UnreadMessage(ActionContext context)
    {
        var field = context.ModelState.Where(entry => entry.Value?.Errors.Count > 0).Select(entry => entry.Key)
            .OrderBy(key => key, StringComparer.Ordinal)
            .FirstOrDefault(key => BodyField.IsMatch(key) || context.HttpContext.Request.Query.ContainsKey(key));
        return field switch
        {
            null => BadBody,
            _ when BodyField.IsMatch(field) => $"Bad or missing {BodyField.Replace(field, "")} field",
            _ => $"Parameter {field} out of tolerance",
        };
    }

    /// <summary>What a JSON path has before the name of a field, in an object or in one of a list.</summary>
    private static readonly Regex BodyField = new(@"^\$(\[\d+\])?\.", RegexOptions.Compiled);
}

/// <summary>
/// The body of a status an action or its filters answer without one: what <see cref="NightscoutErrors"/> gives it, else
/// what the framework's own factory answers.
/// </summary>
internal sealed class NightscoutClientErrorFactory(ProblemDetailsFactory problemDetails) : IClientErrorFactory
{
    public IActionResult GetClientError(ActionContext actionContext, IClientErrorActionResult clientError)
    {
        var context = actionContext.HttpContext;
        if (clientError.StatusCode is { } status && NightscoutErrors.BodyOf(context, status) is { } body)
        {
            // Not an ObjectResult: the refused request may accept only text or an image, and the body is JSON all the same.
            return new JsonResult(body, ApiErrorEnvelope.NightscoutOptions)
            {
                StatusCode = status,
                ContentType = ApiErrorEnvelope.ContentType,
            };
        }

        var problem = problemDetails.CreateProblemDetails(context, clientError.StatusCode);
        return new ObjectResult(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json", "application/problem+xml" },
        };
    }
}
