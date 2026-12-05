using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Options;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Extensions;
using Nocturne.Core.Constants;

namespace Nocturne.API.Middleware;

/// <summary>
/// Answers an unhandled exception from an <see cref="ErrorEnvelopeAttribute"/> action with the
/// error envelope its API version already uses.
/// </summary>
/// <remarks>
/// The envelope is a wire contract, not a presentation choice — Nightscout clients parse it — so
/// each version keeps the shape it shipped with: V1 <c>{status, message, type, error}</c>, V3
/// <c>{status, message}</c>, and V2/V4 an RFC 9457 <c>ProblemDetails</c>. The V1 <c>error</c>
/// member carries <see cref="Exception.Message"/>, which uploaders surface to the user, for an
/// authenticated caller only; any other caller gets the fixed text of <c>message</c>, because an
/// exception message can quote database and query text and a public share link's reader reaches
/// V1 reads. A V3 500 answers <see cref="ApplicationConstants.NightscoutApi.StorageError"/>, as every
/// Nightscout v15.0.9 api3 operation does.
///
/// V1-V3 bodies are written with <see cref="NightscoutJsonOptions"/> because
/// <see cref="NightscoutJsonFilter"/> serialises every other result on those routes that way, and
/// a result filter cannot run once the pipeline has unwound to the exception handler.
/// </remarks>
/// <seealso cref="ErrorEnvelopeAttribute"/>
internal sealed class ApiErrorEnvelopeHandler : IExceptionHandler
{
    private const string Detail = "Internal server error";
    private const string Title = "Internal Server Error";

    private readonly ILogger<ApiErrorEnvelopeHandler> _logger;
    private readonly ProblemDetailsFactory _problemDetailsFactory;
    private readonly JsonSerializerOptions _mvcOptions;

    public ApiErrorEnvelopeHandler(
        ILogger<ApiErrorEnvelopeHandler> logger,
        ProblemDetailsFactory problemDetailsFactory,
        IOptions<JsonOptions> mvcJsonOptions
    )
    {
        _logger = logger;
        _problemDetailsFactory = problemDetailsFactory;
        _mvcOptions = mvcJsonOptions.Value.JsonSerializerOptions;
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        // ExceptionHandlerMiddleware clears the endpoint before running handlers; the feature
        // carries it forward.
        var endpoint =
            httpContext.Features.Get<IExceptionHandlerFeature>()?.Endpoint
            ?? httpContext.GetEndpoint();

        if (endpoint?.Metadata.GetMetadata<ErrorEnvelopeAttribute>() is null)
        {
            return false;
        }

        // A request Kestrel refused while the action read it (a body over [RequestSizeLimit]) is the
        // caller's error, answered with its own status and logged below Error.
        var refused = exception as BadHttpRequestException;
        var status = refused?.StatusCode ?? StatusCodes.Status500InternalServerError;

        // The raw path is not logged: some routes carry a credential as a segment, e.g. the v2
        // token exchange at request/{accessToken}.
        _logger.Log(
            refused is null ? LogLevel.Error : LogLevel.Warning,
            exception,
            "Unhandled exception serving {Method} {Route}",
            httpContext.Request.Method,
            (endpoint as RouteEndpoint)?.RoutePattern.RawText ?? endpoint.DisplayName
        );

        var phrase = Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status);
        var message = refused is not null ? phrase
            : NightscoutApiPath.Version(httpContext.Request.Path) == 3 ? ApplicationConstants.NightscoutApi.StorageError
            : Detail;
        var (body, options) = ApiErrorEnvelope.Create(
            httpContext,
            _problemDetailsFactory,
            _mvcOptions,
            status,
            refused is null ? Title : phrase,
            message,
            type: "internal",
            error: httpContext.IsAuthenticated() ? exception.Message : Detail
        );

        httpContext.Response.StatusCode = status;
        await httpContext.Response.WriteAsJsonAsync(
            body,
            options,
            contentType: ApiErrorEnvelope.ContentType,
            cancellationToken
        );

        return true;
    }
}
