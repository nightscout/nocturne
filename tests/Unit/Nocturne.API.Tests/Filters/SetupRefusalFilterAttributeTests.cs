using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Filters;
using Nocturne.Core.Contracts.SetupHub;

namespace Nocturne.API.Tests.Filters;

[Trait("Category", "Unit")]
public class SetupRefusalFilterAttributeTests
{
    private static readonly IServiceProvider Services = new ServiceCollection()
        .AddControllers()
        .Services.BuildServiceProvider();

    private static ExceptionContext Run(Exception exception)
    {
        var httpContext = new DefaultHttpContext { RequestServices = Services };
        var context = new ExceptionContext(
            new ActionContext(httpContext, new RouteData(), new ActionDescriptor()),
            new List<IFilterMetadata>())
        {
            Exception = exception,
        };

        new SetupRefusalFilterAttribute().OnException(context);
        return context;
    }

    [Theory]
    [InlineData(typeof(SetupConflictException), 409, "Conflict")]
    [InlineData(typeof(SetupInputException), 400, "Bad Request")]
    public void ARefusalTheServiceThrowsOnPurpose_IsAProblemCarryingItsOwnText(Type refusal, int status, string title)
    {
        var context = Run((Exception)Activator.CreateInstance(refusal, "Choose where alerts go.")!);

        context.ExceptionHandled.Should().BeTrue();
        var result = context.Result.Should().BeOfType<ObjectResult>().Subject;
        result.StatusCode.Should().Be(status);
        var problem = result.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(status);
        problem.Title.Should().Be(title);
        problem.Detail.Should().Be("Choose where alerts go.");
    }

    /// <summary>
    /// An <see cref="ArgumentException"/> or <see cref="InvalidOperationException"/> from anywhere
    /// below the service is a defect, not a refusal: it has to reach the global handler, which
    /// answers it as a 5xx without its text.
    /// </summary>
    [Theory]
    [MemberData(nameof(PropagatedExceptions))]
    public void EveryOtherExceptionIsLeftUnhandled(Exception exception)
    {
        var context = Run(exception);

        context.ExceptionHandled.Should().BeFalse();
        context.Result.Should().BeNull();
    }

    public static TheoryData<Exception> PropagatedExceptions =>
        [
            new ArgumentException("bad values"),
            new ArgumentNullException("entries"),
            new InvalidOperationException("Tenant 0192 not found"),
            new ObjectDisposedException("NocturneDbContext"),
            new OperationCanceledException(),
            new DbUpdateException("the update failed"),
            new Exception("connection reset"),
        ];

    [Theory]
    [InlineData(typeof(SetupHubController))]
    [InlineData(typeof(SetupTherapyController))]
    [InlineData(typeof(SetupAlertsController))]
    [InlineData(typeof(SetupDevicesController))]
    public void EverySetupControllerCarriesTheFilter(Type controller) =>
        controller.GetCustomAttributes(typeof(SetupRefusalFilterAttribute), inherit: false).Should().HaveCount(1);
}
