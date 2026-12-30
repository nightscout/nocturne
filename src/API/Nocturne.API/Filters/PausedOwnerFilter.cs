using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Filters;

/// <summary>
/// Answers a <see cref="PausedOwnerException"/> with <c>400 Bad Request</c> and its
/// <see cref="PausedOwnerException.Code"/>, as an owner with an end date is answered.
/// </summary>
/// <remarks>Registered globally for the reason <see cref="RemoteAccountAccessFilter"/> gives.</remarks>
public sealed class PausedOwnerFilter(ProblemDetailsFactory problemDetailsFactory) : IExceptionFilter
{
    /// <inheritdoc />
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not PausedOwnerException)
            return;

        var problem = problemDetailsFactory.CreateProblemDetails(
            context.HttpContext,
            statusCode: StatusCodes.Status400BadRequest,
            title: "Bad Request",
            detail: PausedOwnerException.Detail);
        problem.Extensions["error"] = PausedOwnerException.Code;
        context.Result = new ObjectResult(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json" },
        };
        context.ExceptionHandled = true;
    }
}
