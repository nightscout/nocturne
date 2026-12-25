using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Options;
using Nocturne.API.Models.OAuth;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Middleware;

/// <summary>
/// Gives a request under <c>/api/oauth</c> that cannot be bound the <see cref="OAuthError"/> body of RFC 6749. The
/// answer stays on this server: the binder refuses a request before its <c>redirect_uri</c> is known to belong to the
/// client, so sending the error there would be an open redirect.
/// </summary>
internal sealed class OAuthErrors : IPostConfigureOptions<ApiBehaviorOptions>
{
    internal const string UnreadBody = "The request body cannot be read.";

    public void PostConfigure(string? name, ApiBehaviorOptions options)
    {
        var inner = options.InvalidModelStateResponseFactory;
        options.InvalidModelStateResponseFactory = context =>
            context.HttpContext.Request.Path.StartsWithSegments("/api/oauth") ? InvalidRequest(context) : inner(context);
    }

    private static BadRequestObjectResult InvalidRequest(ActionContext context) => new(new OAuthError
    {
        Error = OAuthErrorCode.InvalidRequest,
        ErrorDescription = Describe(context),
    })
    {
        ContentTypes = { "application/json" },
    };

    /// <summary>What could not be read, without the binder's own words, which repeat the value and name the server's types.</summary>
    private static string Describe(ActionContext context)
    {
        var parameters = context.ActionDescriptor.Parameters;
        var hasJsonBody = parameters.Any(parameter => parameter.BindingInfo?.BindingSource == BindingSource.Body);
        var refused = context.ModelState.Where(entry => entry.Value?.Errors.Count > 0).Select(entry => entry.Key)
            .ToLookup(IsParameter);

        var sentences = new List<string>();
        if (refused[true].Any())
            sentences.Add($"Missing or invalid parameters: {string.Join(", ", refused[true].Order(StringComparer.Ordinal))}.");
        if (refused[false].Any())
            sentences.Add(UnreadBody);
        return string.Join(' ', sentences);

        // The key of a body error is a JSON path, a property of the model or the name of the action's own argument, and
        // that of a form that cannot be parsed is empty.
        bool IsParameter(string key) => key.Length > 0
            && (!hasJsonBody || parameters.Any(parameter => parameter.BindingInfo?.BindingSource != BindingSource.Body
                && (parameter.BindingInfo?.BinderModelName ?? parameter.Name) == key));
    }
}
