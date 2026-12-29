using Nocturne.API.Extensions;
using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>Who may change which temporary targets and overrides Loop Analysis counts as exercise.</summary>
[Trait("Category", "Unit")]
public sealed class ExerciseAdjustmentsControllerTests
{
    private readonly Mock<IExerciseAdjustmentService> _service = new();

    private ExerciseAdjustmentsController Controller(bool clamped)
    {
        var context = new Mock<ICategoryReadContext>();
        context.SetupGet(c => c.IsHistoryClamped).Returns(clamped);
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(context.Object).BuildServiceProvider(),
        };
        return new ExerciseAdjustmentsController(_service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }

    private static ExerciseAdjustmentsUpdate Marking(params AdjustmentIdentity[] marked) => new() { Marked = [.. marked] };

    [Fact]
    public async Task AHistoryClampedCaller_CannotChangeTheChoice()
    {
        var result = await Controller(clamped: true).SaveExerciseAdjustments(
            Marking(AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null)), CancellationToken.None);

        result.Result.Should().BeOfType<ForbidResult>();
        _service.Verify(s => s.SaveAsync(It.IsAny<ExerciseMarks>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePresetsThatNeverRan_AreAskedForWithTheTherapyScope(bool therapy)
    {
        var controller = Controller(clamped: false);
        controller.HttpContext.SetGrantedScopes(Scope.Normalize(
            [Scope.ReportsRead, Scope.TreatmentsRead, .. therapy ? new[] { Scope.TherapyRead } : []]));
        _service.Setup(s => s.GetAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ExerciseAdjustmentList());
        _service.Setup(s => s.SaveAsync(It.IsAny<ExerciseMarks>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExerciseAdjustmentList());

        await controller.GetExerciseAdjustments(CancellationToken.None);
        await controller.SaveExerciseAdjustments(Marking(), CancellationToken.None);

        _service.Verify(s => s.GetAsync(therapy, It.IsAny<CancellationToken>()), Times.Once);
        _service.Verify(s => s.SaveAsync(It.IsAny<ExerciseMarks>(), therapy, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnUnclampedMember_SavesTheChoice()
    {
        var saved = new ExerciseAdjustmentList { Saved = true, MarkedTemporaryTargets = 1 };
        _service.Setup(s => s.SaveAsync(It.IsAny<ExerciseMarks>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(saved);

        var result = await Controller(clamped: false).SaveExerciseAdjustments(
            Marking(AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null)), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(saved);
    }

    [Fact]
    public void TooManyMarks_ALongName_OrAnUnknownKind_AreRefused()
    {
        var validator = new ExerciseAdjustmentsUpdateValidator();
        var many = Enumerable.Range(0, ExerciseAdjustmentsUpdateValidator.MaxMarked + 1)
            .Select(i => AdjustmentIdentity.Create(AdjustmentKind.Override, $"Preset {i}", null, null, null))
            .ToArray();
        var longName = new AdjustmentIdentity { Kind = AdjustmentKind.Override, Name = new string('a', AdjustmentIdentity.MaxNameLength + 1) };
        var unknownKind = new AdjustmentIdentity { Kind = (AdjustmentKind)99, Name = "Activity" };

        validator.Validate(Marking(many)).IsValid.Should().BeFalse();
        validator.Validate(Marking(longName)).IsValid.Should().BeFalse();
        validator.Validate(Marking(unknownKind)).IsValid.Should().BeFalse();
        validator.Validate(Marking(many[..ExerciseAdjustmentsUpdateValidator.MaxMarked])).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task TheUpdate_SavesBothLists()
    {
        ExerciseMarks? sent = null;
        _service.Setup(s => s.SaveAsync(It.IsAny<ExerciseMarks>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback((ExerciseMarks marks, bool _, CancellationToken _) => sent = marks)
            .ReturnsAsync(new ExerciseAdjustmentList());
        var activity = AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Activity", null, null, null);
        var running = AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, null);

        await Controller(clamped: false).SaveExerciseAdjustments(
            new ExerciseAdjustmentsUpdate { Marked = [activity], NotExercise = [running] }, CancellationToken.None);

        sent!.Marked.Should().BeEquivalentTo([activity]);
        sent.NotExercise.Should().BeEquivalentTo([running]);
    }

    [Fact]
    public void AnIdentityInBothLists_OrANotExerciseThatIsNotAnOverride_IsRefused()
    {
        var validator = new ExerciseAdjustmentsUpdateValidator();
        var running = AdjustmentIdentity.Create(AdjustmentKind.Override, "Running", null, null, null);
        var prefixed = AdjustmentIdentity.Create(AdjustmentKind.Override, "\U0001F3C3 Running", null, null, null);
        var gym = AdjustmentIdentity.Create(AdjustmentKind.Override, "Gym", null, null, null);
        var target = AdjustmentIdentity.Create(AdjustmentKind.TemporaryTarget, "Running", null, null, null);

        validator.Validate(new ExerciseAdjustmentsUpdate { Marked = [running], NotExercise = [running] }).IsValid.Should().BeFalse();
        validator.Validate(new ExerciseAdjustmentsUpdate { Marked = [running], NotExercise = [prefixed] }).IsValid.Should().BeFalse();
        validator.Validate(new ExerciseAdjustmentsUpdate { NotExercise = [target] }).IsValid.Should().BeFalse();
        validator.Validate(new ExerciseAdjustmentsUpdate { Marked = [target, running], NotExercise = [gym] }).IsValid.Should().BeTrue();
        var tooMany = Enumerable.Range(0, ExerciseAdjustmentsUpdateValidator.MaxMarked + 1)
            .Select(i => AdjustmentIdentity.Create(AdjustmentKind.Override, $"Preset {i}", null, null, null))
            .ToList();
        validator.Validate(new ExerciseAdjustmentsUpdate { NotExercise = tooMany }).IsValid.Should().BeFalse();
    }

    [Fact]
    public void TheMostOptOuts_AreAllowed_AndAMissingListIsRefusedNotThrown()
    {
        var validator = new ExerciseAdjustmentsUpdateValidator();
        var atMost = Enumerable.Range(0, ExerciseAdjustmentsUpdateValidator.MaxMarked)
            .Select(i => AdjustmentIdentity.Create(AdjustmentKind.Override, $"Preset {i}", null, null, null))
            .ToList();

        validator.Validate(new ExerciseAdjustmentsUpdate { NotExercise = atMost }).IsValid.Should().BeTrue();
        validator.Validate(new ExerciseAdjustmentsUpdate { Marked = null! }).IsValid.Should().BeFalse();
        validator.Validate(new ExerciseAdjustmentsUpdate { NotExercise = null! }).IsValid.Should().BeFalse();
        validator.Validate(new ExerciseAdjustmentsUpdate { Marked = [null!] }).IsValid.Should().BeFalse();
        validator.Validate(new ExerciseAdjustmentsUpdate { NotExercise = [null!] }).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Writes_NeedTenantSettings_TheMembersOwnSignIn_AndNoDemoVisitor_AndEveryActionNeedsReportsAndTreatmentsAndAnAccount()
    {
        var type = typeof(ExerciseAdjustmentsController);
        var scope = type.GetCustomAttribute<RequireScopeAttribute>()!;
        scope.RequiresAll.Should().BeTrue();
        scope.RequiredScopes.Should().BeEquivalentTo([Scope.ReportsRead, Scope.TreatmentsRead]);
        type.GetCustomAttribute<DenyNoAccountViewerAttribute>().Should().NotBeNull();

        var save = type.GetMethod(nameof(ExerciseAdjustmentsController.SaveExerciseAdjustments))!;
        save.GetCustomAttribute<RequireScopeAttribute>()!.RequiredScopes.Should().Equal(Scope.TenantSettings);
        save.GetCustomAttribute<DenyDemoSubjectAttribute>().Should().NotBeNull();
        save.GetCustomAttribute<RequireInteractiveSessionAttribute>().Should().NotBeNull();
    }

    [Fact]
    public void AReadMember_ReadsTheList_ButCannotChangeIt()
    {
        HashSet<string> reader = [Scope.ReportsRead, Scope.TreatmentsRead];

        ActionGate.Evaluate(typeof(ExerciseAdjustmentsController), nameof(ExerciseAdjustmentsController.GetExerciseAdjustments), reader, Session())
            .Should().BeNull();
        ActionGate.Evaluate(typeof(ExerciseAdjustmentsController), nameof(ExerciseAdjustmentsController.SaveExerciseAdjustments), reader, Session())
            .Should().NotBeNull("the choice changes every member's analysis, so it is a tenant setting");
    }

    [Fact]
    public void AMemberWhoManagesTheSettings_ChangesTheChoice()
    {
        HashSet<string> manager = [Scope.ReportsRead, Scope.TreatmentsRead, Scope.TenantSettings];

        ActionGate.Evaluate(typeof(ExerciseAdjustmentsController), nameof(ExerciseAdjustmentsController.SaveExerciseAdjustments), manager, Session())
            .Should().BeNull();
    }

    private static AuthContext Session() => new()
    {
        IsAuthenticated = true,
        AuthType = AuthType.SessionCookie,
        SubjectId = Guid.CreateVersion7(),
    };
}
