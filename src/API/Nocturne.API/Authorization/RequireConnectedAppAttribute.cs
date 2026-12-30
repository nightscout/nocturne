using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Nocturne.API.Extensions;

namespace Nocturne.API.Authorization;

/// <summary>Refuses every caller that is not a <see cref="ConnectedApp"/> with a grant of its own.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireConnectedAppAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var httpContext = context.HttpContext;
        if (ConnectedApp.Is(httpContext.GetAuthContext(), out _, out _) && httpContext.GetGrantId() is not null)
            return;

        var problem = httpContext.RequestServices.GetRequiredService<ProblemDetailsFactory>().CreateProblemDetails(
            httpContext, StatusCodes.Status403Forbidden, title: "Forbidden",
            detail: "Only a connected app may do this, with its OAuth access token.");
        problem.Extensions[ProblemCodeExtensions.CodeExtension] = ConnectedApp.RequiredCode;
        context.Result = new ObjectResult(problem) { StatusCode = StatusCodes.Status403Forbidden };
    }
}
