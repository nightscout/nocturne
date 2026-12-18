using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Nocturne.API.Filters;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Filters;

[Trait("Category", "Unit")]
public class RelayOnlyOwnerFilterTests
{
    [Fact]
    public void ARefusedOwnerIsAnswered409WithTheReasonAndTheCodeAClientReads()
    {
        var context = Run(new RelayOnlyOwnerException(Guid.NewGuid()));

        context.ExceptionHandled.Should().BeTrue();
        var result = context.Result.Should().BeOfType<ObjectResult>().Subject;
        result.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var problem = result.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Detail.Should().Be(RelayOnlyOwnerException.Detail);
        problem.Extensions.Should().ContainKey("error").WhoseValue.Should().Be(RelayOnlyOwnerException.Code);
    }

    [Fact]
    public void AnotherExceptionIsLeftAlone()
    {
        var context = Run(new InvalidOperationException("other"));

        context.ExceptionHandled.Should().BeFalse();
        context.Result.Should().BeNull();
    }

    private static ExceptionContext Run(Exception exception)
    {
        var context = new ExceptionContext(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()), [])
        {
            Exception = exception,
        };
        new RelayOnlyOwnerFilter(new EchoingProblemDetailsFactory()).OnException(context);
        return context;
    }
}
