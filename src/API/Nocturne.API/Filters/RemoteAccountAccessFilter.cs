using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Filters;

/// <summary>
/// Answers a <see cref="RemoteAccountAccessException"/> with <c>400 Bad Request</c>.
/// </summary>
/// <remarks>
/// Registered globally because the refusal is raised by the one writer of memberships, which every
/// action that gives a member roles or permissions reaches: a member edit, an added member, an
/// approved request. No action has to know the rule to answer it.
/// </remarks>
public sealed class RemoteAccountAccessFilter(ProblemDetailsFactory problemDetailsFactory) : IExceptionFilter
{
    /// <inheritdoc />
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not RemoteAccountAccessException)
            return;

        var problem = problemDetailsFactory.CreateProblemDetails(
            context.HttpContext,
            statusCode: StatusCodes.Status400BadRequest,
            title: "Bad Request",
            detail: RemoteAccountAccessException.Detail);
        context.Result = new ObjectResult(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json" },
        };
        context.ExceptionHandled = true;
    }
}
