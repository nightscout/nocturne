using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Options;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Middleware;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Filters;

/// <summary>
/// Answers the refusals a service throws on purpose: an <see cref="InputRefusedException"/> as a 400
/// and a <see cref="ConflictRefusedException"/> or a <see cref="HistoryClampRefusalException"/> as a 409, each
/// with its own text, which is written for people, an <see cref="AlertScreenOnlyShowsException"/> as a 403
/// with its own too, and a <see cref="SecretEncryptionNotConfiguredException"/> as the coded 400
/// <see cref="V4Problems.SecretEncryptionNotConfiguredCode"/> with a fixed detail, since its message is
/// written for the operator. A <see cref="TeamWriteContendedException"/> is the coded 409
/// <see cref="TeamProblemCodes.ChangedMeanwhile"/>, also with a fixed detail. An
/// <see cref="ErrorEnvelopeAttribute"/> action on a V1 or V3 route gets the Nightscout envelope, as
/// <see cref="RecreationBlockedFilter"/> answers it; V2 and V4 answer the coded problem, which is
/// their envelope too.
/// </summary>
/// <remarks>
/// Registered for every controller, because the setup and identity services are shared by routes of
/// several versions and any v4 route that stores a secret can throw the encryption refusal. Every
/// other exception, a framework or defect exception included, is left unhandled so the global
/// handler reports it as a 5xx. Handling the exception here keeps it from
/// <see cref="ApiErrorEnvelopeHandler"/>, so the envelope is answered here too.
/// </remarks>
public sealed class RefusalFilter(
    ProblemDetailsFactory problemDetailsFactory,
    IOptions<JsonOptions> mvcJsonOptions,
    ILogger<RefusalFilter> logger) : IExceptionFilter
{
    private readonly JsonSerializerOptions _mvcOptions = mvcJsonOptions.Value.JsonSerializerOptions;

    /// <inheritdoc />
    public void OnException(ExceptionContext context)
    {
        var (status, title, detail, code) = context.Exception switch
        {
            ConflictRefusedException refusal => (StatusCodes.Status409Conflict, "Conflict", refusal.Message, null),
            HistoryClampRefusalException refusal => (StatusCodes.Status409Conflict, "Conflict", refusal.Message, null),
            InputRefusedException refusal => (StatusCodes.Status400BadRequest, "Bad Request", refusal.Message, null),
            AlertScreenOnlyShowsException refusal => (StatusCodes.Status403Forbidden, "Forbidden", refusal.Message, null),
            SecretEncryptionNotConfiguredException => (
                StatusCodes.Status400BadRequest,
                "Bad Request",
                V4Problems.SecretEncryptionNotConfiguredDetail,
                V4Problems.SecretEncryptionNotConfiguredCode),
            TeamWriteContendedException => (
                StatusCodes.Status409Conflict,
                "Conflict",
                TeamProblemCodes.ChangedMeanwhileDetail,
                TeamProblemCodes.ChangedMeanwhile),
            _ => (0, "", "", null),
        };
        if (status == 0)
            return;

        if (context.Exception is SecretEncryptionNotConfiguredException)
            logger.LogWarning(context.Exception, "Refused a request that needs secret encryption, which is not configured");
        else if (context.Exception is TeamWriteContendedException)
            logger.LogWarning(context.Exception, "Refused a team write that ran out of attempts");

        context.Result = UsesNightscoutEnvelope(context)
            ? Envelope(context.HttpContext, status, title, detail)
            : Problem(context.HttpContext, status, title, detail, code);
        context.ExceptionHandled = true;
    }

    private static bool UsesNightscoutEnvelope(ExceptionContext context) =>
        context.ActionDescriptor.EndpointMetadata.OfType<ErrorEnvelopeAttribute>().Any()
        && NightscoutApiPath.Version(context.HttpContext.Request.Path) is 1 or 3;

    private ObjectResult Problem(HttpContext httpContext, int status, string title, string detail, string? code)
    {
        var problem = problemDetailsFactory.CreateProblemDetails(
            httpContext, statusCode: status, title: title, detail: detail);
        if (code is not null)
            problem.Extensions[ProblemCodeExtensions.CodeExtension] = code;

        return new ObjectResult(problem) { StatusCode = problem.Status };
    }

    private JsonResult Envelope(HttpContext httpContext, int status, string title, string detail)
    {
        var (body, options) = ApiErrorEnvelope.Create(
            httpContext,
            problemDetailsFactory,
            _mvcOptions,
            status,
            title,
            detail,
            type: status == StatusCodes.Status409Conflict ? "conflict" : "bad_request",
            error: detail);

        return new JsonResult(body, options)
        {
            StatusCode = status,
            ContentType = ApiErrorEnvelope.ContentType,
        };
    }
}
