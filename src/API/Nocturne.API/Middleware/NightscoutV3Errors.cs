using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Nocturne.API.Authorization;
using Nocturne.API.Configuration;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Middleware;

/// <summary>
/// Gives the errors the framework answers on a <c>/api/v3/</c> path the <c>{status, message}</c> body Nightscout
/// 15.0.9 answers every v3 error with (<c>lib/api3/const.json</c>), which AAPS writes to the log its user reads. A
/// controller's own refusals have it already.
/// </summary>
/// <remarks>
/// An error with no body reaches the status code pages, a status an action or its filters answer reaches
/// <see cref="NightscoutV3ClientErrorFactory"/>, and a request that cannot be bound the <see cref="ApiBehaviorOptions"/>.
/// </remarks>
internal sealed class NightscoutV3Errors : IConfigureOptions<StatusCodePagesOptions>, IPostConfigureOptions<ApiBehaviorOptions>
{
    internal const string UnknownOperation = "Bad operation or collection";
    internal const string BadBody = "Bad or missing request body";

    internal static bool IsV3(HttpContext context) => NightscoutApiPath.Version(context.Request.Path) == 3;

    public void Configure(StatusCodePagesOptions options)
    {
        var inner = options.HandleAsync;
        options.HandleAsync = context =>
        {
            var http = context.HttpContext;
            if (!IsV3(http))
                return inner(context);

            // Nightscout has no route for the method, so it answers one as it answers an unknown path. It does answer HEAD.
            if (http.Response.StatusCode == StatusCodes.Status405MethodNotAllowed && !HttpMethods.IsHead(http.Request.Method))
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                http.Response.Headers.Remove("Allow");
                return WriteAsync(UnknownOperation);
            }

            return WriteAsync(MessageOf(http, http.Response.StatusCode));

            Task WriteAsync(string message) => http.Response.WriteAsJsonAsync(
                ApiErrorEnvelope.V3(http.Response.StatusCode, message),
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

    internal static string MessageOf(HttpContext context, int status) => status switch
    {
        StatusCodes.Status401Unauthorized => NightscoutV3ChallengeResultHandler.Message,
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
/// The body of a status an action or its filters answer without one: <see cref="NightscoutV3Errors"/> on a v3 path, and
/// what the framework's own factory answers on any other.
/// </summary>
internal sealed class NightscoutV3ClientErrorFactory(ProblemDetailsFactory problemDetails) : IClientErrorFactory
{
    public IActionResult GetClientError(ActionContext actionContext, IClientErrorActionResult clientError)
    {
        var context = actionContext.HttpContext;
        if (NightscoutV3Errors.IsV3(context) && clientError.StatusCode is { } status)
            return new ObjectResult(ApiErrorEnvelope.V3(status, NightscoutV3Errors.MessageOf(context, status))) { StatusCode = status };

        var problem = problemDetails.CreateProblemDetails(context, clientError.StatusCode);
        return new ObjectResult(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json", "application/problem+xml" },
        };
    }
}
