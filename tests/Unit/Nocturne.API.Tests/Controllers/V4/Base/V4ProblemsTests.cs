using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Controllers.V4.Base;

namespace Nocturne.API.Tests.Controllers.V4.Base;

/// <summary>
/// A 400 problem without a title is the same body as <see cref="V4Problems.BadRequestProblem"/>:
/// MVC's own <c>ProblemDetailsFactory</c> fills the title and type of a 400 from
/// <c>ApiBehaviorOptions.ClientErrorMapping</c>, which the API does not customise.
/// </summary>
public class V4ProblemsTests
{
    private sealed class AnyController : ControllerBase
    {
        public ObjectResult WithoutATitle(string? detail) => Problem(detail: detail, statusCode: 400);
    }

    private static AnyController ControllerOnMvc()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers();
        services.AddProblemDetails();

        return new AnyController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() },
            },
        };
    }

    [Theory]
    [InlineData("The period must be one of 7, 14 days.")]
    [InlineData(null)]
    public void BadRequestProblem_IsTheBodyMvcBuildsForATitlelessBadRequest(string? detail)
    {
        var controller = ControllerOnMvc();

        var titleless = controller.WithoutATitle(detail);
        var builder = controller.BadRequestProblem(detail);

        builder.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var body = builder.Value.Should().BeOfType<ProblemDetails>().Subject;
        body.Should().BeEquivalentTo((ProblemDetails)titleless.Value!);
        body.Title.Should().Be("Bad Request");
        body.Detail.Should().Be(detail);
    }
}
