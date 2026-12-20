using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Filters;

/// <summary>
/// Answers a <see cref="RelayOnlyOwnerException"/> with <c>409 Conflict</c> and its
/// <see cref="RelayOnlyOwnerException.Code"/>.
/// </summary>
/// <remarks>Registered globally for the reason <see cref="RemoteAccountAccessFilter"/> gives.</remarks>
public sealed class RelayOnlyOwnerFilter(ProblemDetailsFactory problemDetailsFactory) : IExceptionFilter
{
    /// <inheritdoc />
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not RelayOnlyOwnerException)
            return;

        var problem = problemDetailsFactory.CreateProblemDetails(
            context.HttpContext,
            statusCode: StatusCodes.Status409Conflict,
            title: "Conflict",
            detail: RelayOnlyOwnerException.Detail);
        problem.Extensions["error"] = RelayOnlyOwnerException.Code;
        context.Result = new ObjectResult(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json" },
        };
        context.ExceptionHandled = true;
    }
}
