using Microsoft.AspNetCore.Mvc;

namespace Nocturne.API.Extensions;

public static class NotModifiedExtensions
{
    /// <summary>A 304 with no body.</summary>
    /// <remarks>
    /// Kestrel throws on a body written to a 304 once the headers are out, and closes the connection under the
    /// client's next request.
    /// </remarks>
    public static StatusCodeResult NotModified(this ControllerBase controller) =>
        controller.StatusCode(StatusCodes.Status304NotModified);
}
