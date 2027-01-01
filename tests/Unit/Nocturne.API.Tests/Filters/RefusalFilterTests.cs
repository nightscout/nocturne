using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.Translations;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Connectors.Core.Models;
using Nocturne.API.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Controllers.V4.Identity;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Filters;

[Trait("Category", "Unit")]
public class RefusalFilterTests
{
    private static ExceptionContext Run(Exception exception, string path = "/api/v4/x", bool envelope = false)
    {
        var services = new ServiceCollection()
            .AddSingleton<ProblemDetailsFactory>(new TestProblemDetailsFactory())
            .BuildServiceProvider();
        var context = new ExceptionContext(
            new ActionContext(
                new DefaultHttpContext { RequestServices = services, Request = { Path = path } },
                new RouteData(),
                new ActionDescriptor
                {
                    EndpointMetadata = envelope ? [new ErrorEnvelopeAttribute()] : [],
                }),
            [])
        {
            Exception = exception,
        };
        new RefusalFilter(new TestProblemDetailsFactory(), Options.Create(new JsonOptions()), NullLogger<RefusalFilter>.Instance).OnException(context);
        return context;
    }

    private static ProblemDetails ProblemOf(ExceptionContext context, int status)
    {
        context.ExceptionHandled.Should().BeTrue();
        var result = context.Result.Should().BeOfType<ObjectResult>().Subject;
        result.StatusCode.Should().Be(status);
        return result.Value.Should().BeOfType<ProblemDetails>().Subject;
    }

    [Fact]
    public void AnInputRefusal_Is400WithItsText()
    {
        var problem = ProblemOf(Run(new InputRefusedException("Pick a shorter name.")), 400);

        problem.Title.Should().Be("Bad Request");
        problem.Detail.Should().Be("Pick a shorter name.");
        problem.Extensions.Should().NotContainKey(ProblemCodeExtensions.CodeExtension);
    }

    [Theory]
    [MemberData(nameof(TypedInputRefusals))]
    public void ATypedInputRefusal_Is400WithItsText(Exception refusal, string text)
    {
        var problem = ProblemOf(Run(refusal), 400);

        problem.Title.Should().Be("Bad Request");
        problem.Detail.Should().Be(text);
    }

    public static TheoryData<Exception, string> TypedInputRefusals => new()
    {
        { new FoodNameRequiredException(), "Name is required" },
        { new ContributionRejectedException("The path is taken."), "The path is taken." },
        { new TranslationDraftLimitExceededException("At most 5000 drafts per locale."), "At most 5000 drafts per locale." },
        { new InvalidVerificationRequestException("'password' is both submitted and stored."), "'password' is both submitted and stored." },
        {
            new ReplayWindowTooLargeException(TimeSpan.FromDays(90), TimeSpan.FromDays(7)),
            "Replay window of 2160.0 hours exceeds the maximum of 168.0 hours."
        },
        {
            new ReplayStepLimitException(Guid.NewGuid(), "Night low", new InvalidOperationException("engine")),
            "The rule \"Night low\" changes too often between two readings to replay."
        },
        {
            new ReplayStepLimitException(Guid.NewGuid(), new string('n', 5000), new InvalidOperationException("engine")),
            $"The rule \"{new string('n', 100)}\" changes too often between two readings to replay."
        },
    };

    [Fact]
    public void AnAlertScreenThatOnlyShows_Is403() =>
        ProblemOf(Run(new AlertScreenOnlyShowsException()), 403).Title.Should().Be("Forbidden");

    [Fact]
    public void AConflictRefusal_Is409WithItsText()
    {
        var problem = ProblemOf(Run(new ConflictRefusedException("Taken.")), 409);

        problem.Title.Should().Be("Conflict");
        problem.Detail.Should().Be("Taken.");
    }

    [Fact]
    public void AHistoryClampRefusal_Is409WithItsText()
    {
        var refusal = new HistoryClampRefusalException();

        var problem = ProblemOf(Run(refusal), 409);

        problem.Title.Should().Be("Conflict");
        problem.Detail.Should().Be(refusal.Message);
    }

    [Fact]
    public void MissingSecretEncryption_IsTheCoded400WithAFixedDetail()
    {
        var problem = ProblemOf(Run(new SecretEncryptionNotConfiguredException()), 400);

        problem.Title.Should().Be("Bad Request");
        problem.Detail.Should().Be(V4Problems.SecretEncryptionNotConfiguredDetail);
        problem.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(V4Problems.SecretEncryptionNotConfiguredCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AContendedTeamWrite_IsTheCoded409WithAFixedDetail(bool envelope)
    {
        var problem = ProblemOf(Run(new TeamWriteContendedException("probe", 5), envelope: envelope), 409);

        problem.Title.Should().Be("Conflict");
        problem.Detail.Should().Be("The team changed at the same time. Try again.");
        problem.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(TeamProblemCodes.ChangedMeanwhile);
    }

    [Fact]
    public void AnErrorEnvelopeAction_AnswersTheEnvelopeOfItsVersion()
    {
        var context = Run(new InputRefusedException("Pick a shorter name."), "/api/v1/x", envelope: true);

        context.ExceptionHandled.Should().BeTrue();
        var result = context.Result.Should().BeOfType<JsonResult>().Subject;
        result.StatusCode.Should().Be(400);
        result.ContentType.Should().Be("application/json; charset=utf-8");
        result.Value.Should().BeEquivalentTo(new
        {
            status = 400,
            message = "Pick a shorter name.",
            type = "bad_request",
            error = "Pick a shorter name.",
        });
    }

    [Fact]
    public void AnErrorEnvelopeActionOnV4_KeepsTheCodeOfTheProblem()
    {
        var context = Run(new SecretEncryptionNotConfiguredException(), "/api/v4/x", envelope: true);

        var problem = ProblemOf(context, 400);
        problem.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(V4Problems.SecretEncryptionNotConfiguredCode);
    }

    [Fact]
    public void AConflictOnAnErrorEnvelopeAction_IsTheV1ConflictType()
    {
        var context = Run(new ConflictRefusedException("Taken."), "/api/v1/x", envelope: true);

        var result = context.Result.Should().BeOfType<JsonResult>().Subject;
        result.StatusCode.Should().Be(409);
        result.Value.Should().BeEquivalentTo(new { status = 409, message = "Taken.", type = "conflict", error = "Taken." });
    }

    /// <summary>
    /// An <see cref="ArgumentException"/> or <see cref="InvalidOperationException"/> from anywhere
    /// below a service is a defect, not a refusal: it has to reach the global handler, which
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
            new InvalidOperationException("https://idp.example/?token=abc"),
            new ObjectDisposedException("NocturneDbContext"),
            new OperationCanceledException(),
            new DbUpdateException("the update failed"),
            new Exception("connection reset"),
        ];

    private sealed class TestProblemDetailsFactory : ProblemDetailsFactory
    {
        public override ProblemDetails CreateProblemDetails(
            HttpContext httpContext, int? statusCode = null, string? title = null, string? type = null,
            string? detail = null, string? instance = null) =>
            new() { Status = statusCode, Title = title, Detail = detail };

        public override ValidationProblemDetails CreateValidationProblemDetails(
            HttpContext httpContext, Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary modelStateDictionary,
            int? statusCode = null, string? title = null, string? type = null, string? detail = null, string? instance = null) =>
            new() { Status = statusCode, Title = title, Detail = detail };
    }
}
