using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Controllers.V4.Profiles;
using Nocturne.API.Extensions;

namespace Nocturne.API.Tests.Controllers.V4.Profiles;

internal static class FaceNotFoundAssertions
{
    /// <summary>
    /// The coded 404 a screen reads as its face gone, which a bare 404 from a proxy or from tenant
    /// resolution is not.
    /// </summary>
    public static void ShouldBeFaceNotFound(this IActionResult? result)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Which;
        problem.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        problem.Value.Should().BeOfType<ProblemDetails>()
            .Which.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(ClockFacesController.FaceNotFoundCode);
    }
}
