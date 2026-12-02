using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Filters;

namespace Nocturne.API.Tests.Controllers.V3;

/// <summary>Runs a V3 action as the pipeline does: a refusal the controller made is answered by its filter.</summary>
internal static class V3Pipeline
{
    public static ExceptionContext ContextFor(Exception exception) =>
        new(
            new ActionContext(
                new DefaultHttpContext(),
                new Microsoft.AspNetCore.Routing.RouteData(),
                new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()),
            [])
        {
            Exception = exception,
        };

    public static ExceptionContext Filter(Exception exception)
    {
        var context = ContextFor(exception);
        new V3ParameterExceptionFilterAttribute().OnException(context);
        return context;
    }

    public static async Task<ActionResult> AnswerAsync(Func<Task<ActionResult>> action)
    {
        try
        {
            return await action();
        }
        catch (V3ParameterException exception)
        {
            return (ActionResult)Filter(exception).Result!;
        }
    }
}
