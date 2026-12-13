using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Nocturne.Core.Contracts.SetupHub;

namespace Nocturne.API.Attributes;

/// <summary>
/// Answers the refusals a setup service throws on purpose: a <see cref="SetupConflictException"/> as
/// a 409 and a <see cref="SetupInputException"/> as a 400, each with the service's own text, which
/// is written for people, in <c>detail</c>.
/// </summary>
/// <remarks>
/// Every other exception, a framework or defect exception included, is left unhandled so the global
/// handler reports it as a 5xx. A filter on the setup controllers keeps the mapping in one place
/// rather than a catch in each action.
/// </remarks>
/// <seealso cref="Middleware.ApiErrorEnvelopeHandler"/>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SetupRefusalFilterAttribute : Attribute, IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        var (status, title) = context.Exception switch
        {
            SetupConflictException => (StatusCodes.Status409Conflict, "Conflict"),
            SetupInputException => (StatusCodes.Status400BadRequest, "Bad Request"),
            _ => (0, ""),
        };
        if (status == 0)
            return;

        var problemDetails = context
            .HttpContext.RequestServices.GetRequiredService<ProblemDetailsFactory>()
            .CreateProblemDetails(context.HttpContext, statusCode: status, title: title, detail: context.Exception.Message);

        context.Result = new ObjectResult(problemDetails) { StatusCode = problemDetails.Status };
        context.ExceptionHandled = true;
    }
}
