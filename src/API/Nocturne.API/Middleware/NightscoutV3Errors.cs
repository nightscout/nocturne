using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Nocturne.API.Authorization;
using Nocturne.API.Configuration;
using Nocturne.Core.Models;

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

    internal static V3ErrorResponse Body(int status, string message) => new() { Status = status, Message = message };

    public void Configure(StatusCodePagesOptions options)
    {
        var inner = options.HandleAsync;
        options.HandleAsync = context =>
        {
            var http = context.HttpContext;
            if (!IsV3(http))
                return inner(context);

            // Nightscout has no route for the method either, so it answers one as it answers an unknown path
            if (http.Response.StatusCode == StatusCodes.Status405MethodNotAllowed)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                http.Response.Headers.Remove("Allow");
                return WriteAsync(UnknownOperation);
            }

            return WriteAsync(MessageOf(http, http.Response.StatusCode));

            Task WriteAsync(string message) => http.Response.WriteAsJsonAsync(
                Body(http.Response.StatusCode, message),
                NightscoutJsonOptions.Create(),
                ApiErrorEnvelope.ContentType,
                http.RequestAborted);
        };
    }

    public void PostConfigure(string? name, ApiBehaviorOptions options)
    {
        var inner = options.InvalidModelStateResponseFactory;
        options.InvalidModelStateResponseFactory = context =>
            IsV3(context.HttpContext) ? new BadRequestObjectResult(Body(StatusCodes.Status400BadRequest, UnreadMessage(context))) : inner(context);
    }

    internal static string MessageOf(HttpContext context, int status) => status switch
    {
        StatusCodes.Status401Unauthorized => NightscoutV3ChallengeResultHandler.Message,
        StatusCodes.Status403Forbidden => $"Missing permission {PermissionOf(context.Request)}",
        StatusCodes.Status404NotFound when context.GetEndpoint() is null => UnknownOperation,
        _ => ReasonPhrases.GetReasonPhrase(status),
    };

    /// <summary>
    /// The permission Nightscout names for the request, by its collection and its method
    /// (<c>lib/api3/generic</c>). It says what the token lacks in the words of the page the token was made on.
    /// </summary>
    private static string PermissionOf(HttpRequest request)
    {
        var collection = request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(2);
        var operation = request.Method.ToUpperInvariant() switch
        {
            "POST" => "create",
            "PUT" or "PATCH" => "update",
            "DELETE" => "delete",
            _ => "read",
        };
        return $"api:{collection?.ToLowerInvariant()}:{operation}";
    }

    /// <summary>What could not be read, without the parser's own words, which name the server's types.</summary>
    private static string UnreadMessage(ActionContext context)
    {
        var field = context.ModelState.Where(entry => entry.Value?.Errors.Count > 0).Select(entry => entry.Key)
            .OrderBy(key => key, StringComparer.Ordinal)
            .FirstOrDefault(key => key.StartsWith("$.", StringComparison.Ordinal) || context.HttpContext.Request.Query.ContainsKey(key));
        return field switch
        {
            null => BadBody,
            _ when field.StartsWith("$.", StringComparison.Ordinal) => $"Bad or missing {field[2..]} field",
            _ => $"Parameter {field} out of tolerance",
        };
    }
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
            return new ObjectResult(NightscoutV3Errors.Body(status, NightscoutV3Errors.MessageOf(context, status))) { StatusCode = status };

        var problem = problemDetails.CreateProblemDetails(context, clientError.StatusCode);
        return new ObjectResult(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json", "application/problem+xml" },
        };
    }
}
