using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Nocturne.API.Authorization;
using Nocturne.API.Helpers;

namespace Nocturne.API.Filters;

/// <summary>
/// Lets an action that binds JSON take an <c>application/x-www-form-urlencoded</c> body too, as every v1 write of
/// Nightscout does: <c>curl -d</c> and Nightscout's own food editor send one (<see cref="LegacyFormBody"/>).
/// </summary>
/// <remarks>
/// A page of another site can post a form with the person's cookies and no CORS preflight, which a JSON body needs,
/// so such a request is answered 415 as before.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AcceptsFormBodyAttribute : Attribute, IAsyncResourceFilter
{
    private const string FormMediaType = "application/x-www-form-urlencoded";

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            && type.MediaType.Equals(FormMediaType, StringComparison.OrdinalIgnoreCase)
            && !RequireSameOriginAttribute.IsFromAnotherOrigin(context.HttpContext))
        {
            using var reader = new StreamReader(request.Body, type.Encoding ?? Encoding.UTF8);
            var form = await reader.ReadToEndAsync(context.HttpContext.RequestAborted);

            // curl -d names this type for any body. Read as a form, a JSON text is one field with a senseless name.
            if (!LegacyFormBody.IsJson(form))
            {
                byte[] json;
                try
                {
                    json = LegacyFormBody.ToJson(form);
                }
                catch (InvalidDataException ex)
                {
                    context.Result = new BadRequestObjectResult(
                        new { status = StatusCodes.Status400BadRequest, message = "Invalid form body", description = ex.Message });
                    return;
                }

                request.Body = new MemoryStream(json);
                request.ContentLength = json.Length;
                request.ContentType = "application/json";
            }
        }

        await next();
    }
}
