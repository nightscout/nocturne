using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Nocturne.API.Controllers.V3;
using Nocturne.API.Helpers;
using Nocturne.Core.Models;

namespace Nocturne.API.Filters;

/// <summary>
/// Answers a <see cref="V3ParameterException"/> with the 400 <see cref="V3ErrorResponse"/> body
/// Nightscout's V3 API sends for a rejected parameter, and an <see cref="UnreadablePatchException"/>
/// with the 400 it sends for a patch body it cannot read.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class V3ParameterExceptionFilterAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        var message = context.Exception switch
        {
            V3ParameterException exception => exception.Message,
            UnreadablePatchException => "Invalid request data",
            _ => null,
        };
        if (message is null)
            return;

        context.Result = new ObjectResult(new V3ErrorResponse { Status = 400, Message = message })
        {
            StatusCode = 400,
        };
        context.ExceptionHandled = true;
    }
}
