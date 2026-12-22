using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Wrapped;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Wrapped;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Wrapped;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Tests.Controllers.V4.Wrapped;

[Trait("Category", "Unit")]
public class WrappedLinksControllerTests
{
    private readonly Mock<IWrappedLinkService> _links = new();
    private readonly Mock<IAuthAuditService> _audit = new();
    private readonly CategoryReadContext _readContext = new();
    private readonly Guid _subject = Guid.CreateVersion7();
    private readonly Mock<ISubjectRepository> _subjects = new();

    public WrappedLinksControllerTests()
    {
        _subjects.Setup(s => s.IsDemoSubjectAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _links.Setup(l => l.ListAsync(It.IsAny<Guid?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new WrappedLinkList());
    }

    private static readonly WrappedLinkDto Link = new()
    {
        Id = Guid.CreateVersion7(),
        Kind = WrappedLinkKind.Story,
        Year = 2026,
        Url = "https://wrapped.nocturne.run/k7m2q9x4r3wtab12",
    };

    private WrappedLinksController Controller(IReadOnlySet<string>? scopes = null, Action<HttpContext>? configure = null)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .AddSingleton<ICategoryReadContext>(_readContext)
                .AddSingleton(_subjects.Object)
                .BuildServiceProvider(),
        };
        context.SetAuthContext(new AuthContext { IsAuthenticated = true, AuthType = AuthType.SessionCookie, SubjectId = _subject });
        context.SetGrantedScopes(scopes ?? new HashSet<string> { Scope.SharingManage, Scope.ReportsRead, Scope.GlucoseRead });
        configure?.Invoke(context);
        return new WrappedLinksController(_links.Object, _readContext, _audit.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            ProblemDetailsFactory = new EchoingProblemDetailsFactory(),
        };
    }

    private static IFormFile File(int length = 16) => new FormFile(new MemoryStream(new byte[length]), 0, length, "card", "card.png");

    private void Answer(WrappedLinkResult result) =>
        _links.Setup(l => l.CreateAsync(
                It.IsAny<WrappedLinkKind>(), It.IsAny<int>(), It.IsAny<WrappedSlideKind?>(), It.IsAny<WrappedLinkUploads>(),
                It.IsAny<WrappedCaller>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

    private static void ShouldBeProblem(ActionResult? result, int status, string code)
    {
        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(status);
        problem.Value.Should().BeAssignableTo<ProblemDetails>().Which.Extensions.Should().Contain("code", code);
    }

    private void NothingWasMade() =>
        _links.Verify(l => l.CreateAsync(
            It.IsAny<WrappedLinkKind>(), It.IsAny<int>(), It.IsAny<WrappedSlideKind?>(), It.IsAny<WrappedLinkUploads>(),
            It.IsAny<WrappedCaller>(), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()), Times.Never);

    [Fact]
    public async Task ANewLinkIs201AndAudited()
    {
        Answer(WrappedLinkResult.New(Link));

        var result = await Controller().CreateStoryLink(2026, File(), File());

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status201Created);
        _audit.Verify(a => a.LogAsync(
            AuthAuditEventType.WrappedLinkCreated, _subject, true, It.IsAny<string?>(), It.IsAny<string?>(), null,
            It.Is<string?>(d => d!.Contains(Link.Id.ToString())), null, null, null), Times.Once);
    }

    [Fact]
    public async Task TheCallersLiveLinkIs200AndNotAuditedAgain()
    {
        Answer(WrappedLinkResult.Existing(Link));

        var result = await Controller().CreateStoryLink(2026, File(), File());

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(Link);
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ACardLinkAsksForTheSlideTheRequestNames()
    {
        Answer(WrappedLinkResult.New(Link));

        await Controller().CreateCardLink(2026, WrappedSlideKind.BestDay, File(), File());

        _links.Verify(l => l.CreateAsync(
            WrappedLinkKind.Card, 2026, WrappedSlideKind.BestDay, It.IsAny<WrappedLinkUploads>(),
            It.Is<WrappedCaller>(c => c.SubjectId == _subject && c.HasAccount && !c.HistoryClamped),
            It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task AShareCannotMakeALink()
    {
        _readContext.MarkShare();

        var result = await Controller().CreateStoryLink(2026, File(), File());

        ShouldBeProblem(result.Result, StatusCodes.Status403Forbidden, WrappedLinkProblemCodes.PublicShare);
        NothingWasMade();
    }

    [Fact]
    public async Task AHistoryClampedCallerCannotMakeALink()
    {
        _readContext.ClampMemberHistory();

        var result = await Controller().CreateStoryLink(2026, File(), File());

        ShouldBeProblem(result.Result, StatusCodes.Status403Forbidden, WrappedLinkProblemCodes.HistoryLimited);
        NothingWasMade();
    }

    [Fact]
    public async Task ACallerWithoutReportsReadCannotMakeALink()
    {
        var result = await Controller(new HashSet<string> { Scope.SharingManage, Scope.GlucoseRead })
            .CreateStoryLink(2026, File(), File());

        result.Result.Should().BeOfType<ScopeForbiddenResult>().Which.Scopes.Should().Equal(Scope.ReportsRead);
        NothingWasMade();
    }

    [Fact]
    public async Task TeamStaffCannotMakeALink()
    {
        var result = await Controller(configure: c => c.SetGrantCeiling(null)).CreateStoryLink(2026, File(), File());

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        NothingWasMade();
    }

    [Fact]
    public async Task TheStoryIsComposedFromWhatTheCallerMayGiveNotTheSumOfTheirReasons()
    {
        Answer(WrappedLinkResult.New(Link));
        var direct = new HashSet<string> { Scope.SharingManage, Scope.ReportsRead, Scope.GlucoseRead };

        await Controller(
                new HashSet<string> { Scope.SharingManage, Scope.ReportsRead, Scope.GlucoseRead, Scope.HeartRateRead },
                c => c.SetGrantCeiling(new GrantCeiling(direct, null, HistoryClamped: false)))
            .CreateStoryLink(2026, File(), File());

        _links.Verify(l => l.CreateAsync(
            WrappedLinkKind.Story, 2026, null, It.IsAny<WrappedLinkUploads>(),
            It.Is<WrappedCaller>(c => c.Scopes.SetEquals(direct)), It.IsAny<CallerStanding?>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task ACallerWhoseDirectReasonIsClampedCannotMakeALinkThroughATeam()
    {
        var result = await Controller(configure: c => c.SetGrantCeiling(
                new GrantCeiling(new HashSet<string> { Scope.SharingManage, Scope.ReportsRead, Scope.GlucoseRead }, null, HistoryClamped: true)))
            .CreateStoryLink(2026, File(), File());

        ShouldBeProblem(result.Result, StatusCodes.Status403Forbidden, WrappedLinkProblemCodes.HistoryLimited);
        NothingWasMade();
    }

    [Fact]
    public async Task TheListSaysNothingWhenTheCallerMayMakeALink()
    {
        var list = await Controller().GetLinks();

        list.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WrappedLinkList>()
            .Which.CreateRefusal.Should().BeNull();
    }

    public static TheoryData<string, string> CallersWhoMayNotMakeALink => new()
    {
        { "share", WrappedLinkProblemCodes.PublicShare },
        { "demo", WrappedLinkProblemCodes.DemoMember },
        { "team", CallerAccessFromTeam.Code },
        { "ends", WrappedLinkProblemCodes.AccessEnds },
        { "clamped", WrappedLinkProblemCodes.HistoryLimited },
        { "no-reports", ScopeForbiddenResult.MissingScopeCode },
        { "no-glucose", WrappedLinkProblemCodes.NoGlucoseAccess },
    };

    [Theory]
    [MemberData(nameof(CallersWhoMayNotMakeALink))]
    public async Task TheListCarriesTheRefusalACreateGetsAndTheCreateGetsIt(string caller, string code)
    {
        WrappedLinksController For() => caller switch
        {
            "share" => WithShare(),
            "demo" => WithDemo(),
            "team" => Controller(configure: c => c.SetGrantCeiling(null)),
            "ends" => Controller(configure: c => c.SetGrantCeiling(new GrantCeiling(
                new HashSet<string> { Scope.SharingManage, Scope.ReportsRead, Scope.GlucoseRead }, DateTime.UtcNow.AddDays(30), false))),
            "clamped" => WithClamp(),
            // Glucose read reaches the caller only through a team: the sum has it, what they may give does not.
            "no-glucose" => Controller(
                new HashSet<string> { Scope.SharingManage, Scope.ReportsRead, Scope.GlucoseRead },
                c => c.SetGrantCeiling(new GrantCeiling(new HashSet<string> { Scope.SharingManage, Scope.ReportsRead }, null, false))),
            _ => Controller(new HashSet<string> { Scope.SharingManage, Scope.GlucoseRead }),
        };

        var list = await For().GetLinks();
        var created = await For().CreateStoryLink(2026, File(), File());

        list.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WrappedLinkList>()
            .Which.CreateRefusal.Should().Be(WrappedLinkProblemCodes.ProblemOf(code));
        var refused = created.Result.Should().BeAssignableTo<ObjectResult>().Subject;
        refused.StatusCode.Should().Be(
            code == CallerAccessFromTeam.Code ? StatusCodes.Status409Conflict : StatusCodes.Status403Forbidden);
        if (refused is not ScopeForbiddenResult)
            refused.Value.Should().BeAssignableTo<ProblemDetails>().Which.Extensions.Should().Contain("code", code);
        NothingWasMade();
    }

    private WrappedLinksController WithShare()
    {
        _readContext.MarkShare();
        return Controller();
    }

    private WrappedLinksController WithDemo()
    {
        _subjects.Setup(s => s.IsDemoSubjectAsync(_subject, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        return Controller();
    }

    private WrappedLinksController WithClamp()
    {
        _readContext.ClampMemberHistory();
        return Controller();
    }

    [Fact]
    public void TheSharedCodesAreTheOnesTheirOwnProblemsCarry()
    {
        WrappedLinkProblemCodes.AccessFromTeam.Should().Be(CallerAccessFromTeam.Code);
        WrappedLinkProblemCodes.MissingScope.Should().Be(ScopeForbiddenResult.MissingScopeCode);
    }

    [Fact]
    public async Task TheSnapshotIsTheCompositionACreateWouldStore()
    {
        var stripped = new WrappedStory { Year = 2026, Slides = [] };
        var card = new WrappedPublicCard { Year = 2026, Slide = new WrappedSlide { Kind = WrappedSlideKind.Crew } };
        _links.Setup(l => l.ComposeAsync(WrappedLinkKind.Card, 2026, WrappedSlideKind.Crew, It.IsAny<WrappedCaller>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WrappedLinkComposition(stripped, stripped, card, "{}", null));
        var direct = new HashSet<string> { Scope.SharingManage, Scope.ReportsRead, Scope.GlucoseRead };

        var result = await Controller(
                new HashSet<string> { Scope.SharingManage, Scope.ReportsRead, Scope.GlucoseRead, Scope.HeartRateRead },
                c => c.SetGrantCeiling(new GrantCeiling(direct, null, HistoryClamped: false)))
            .GetSnapshot(2026, WrappedLinkKind.Card, WrappedSlideKind.Crew);

        var snapshot = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WrappedLinkSnapshot>().Subject;
        snapshot.Story.Should().BeSameAs(stripped);
        snapshot.Card.Should().BeSameAs(card);
        snapshot.Refusal.Should().BeNull();
        _links.Verify(l => l.ComposeAsync(
            WrappedLinkKind.Card, 2026, WrappedSlideKind.Crew,
            It.Is<WrappedCaller>(c => c.Scopes.SetEquals(direct) && c.SubjectId == _subject), It.IsAny<CancellationToken>()));
        NothingWasMade();
    }

    [Fact]
    public async Task TheSnapshotCarriesTheRefusalOfTheCallerAndComposesNothing()
    {
        _readContext.ClampMemberHistory();

        var result = await Controller().GetSnapshot(2026, WrappedLinkKind.Story);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WrappedLinkSnapshot>()
            .Which.Should().BeEquivalentTo(new WrappedLinkSnapshot { Refusal = WrappedLinkProblem.HistoryLimited });
        _links.Verify(l => l.ComposeAsync(
            It.IsAny<WrappedLinkKind>(), It.IsAny<int>(), It.IsAny<WrappedSlideKind?>(), It.IsAny<WrappedCaller>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheSnapshotCarriesTheRefusalOfTheStory()
    {
        _links.Setup(l => l.ComposeAsync(WrappedLinkKind.Card, 2026, WrappedSlideKind.TimeZones, It.IsAny<WrappedCaller>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(WrappedLinkComposition.Refused(WrappedLinkProblemCodes.SlideNotInStory));

        var result = await Controller().GetSnapshot(2026, WrappedLinkKind.Card, WrappedSlideKind.TimeZones);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<WrappedLinkSnapshot>()
            .Which.Refusal.Should().Be(WrappedLinkProblem.SlideNotInStory);
    }

    [Fact]
    public async Task ASnapshotOfACardMustNameItsSlideAndAStoryMustNot()
    {
        (await Controller().GetSnapshot(2026, WrappedLinkKind.Card)).Result.Should().BeOfType<BadRequestResult>();
        (await Controller().GetSnapshot(2026, WrappedLinkKind.Story, WrappedSlideKind.Kit)).Result.Should().BeOfType<BadRequestResult>();
    }

    [Fact]
    public async Task AnImageOverTheLimitIsRefusedBeforeItIsRead()
    {
        var result = await Controller().CreateStoryLink(2026, File(WrappedLinkImages.MaxBytes + 1), File());

        ShouldBeProblem(result.Result, StatusCodes.Status400BadRequest, WrappedLinkProblemCodes.InvalidImage);
        NothingWasMade();
    }

    [Theory]
    [InlineData(WrappedLinkProblemCodes.InvalidImage, StatusCodes.Status400BadRequest)]
    [InlineData(WrappedLinkProblemCodes.NoGlucoseAccess, StatusCodes.Status403Forbidden)]
    [InlineData(WrappedLinkProblemCodes.NotInWindow, StatusCodes.Status409Conflict)]
    [InlineData(WrappedLinkProblemCodes.TooManyLinks, StatusCodes.Status409Conflict)]
    [InlineData(WrappedLinkProblemCodes.SlideNotInStory, StatusCodes.Status409Conflict)]
    public async Task AServiceRefusalIsAProblemWithItsCode(string code, int status)
    {
        Answer(WrappedLinkResult.Refused(code));

        var result = await Controller().CreateStoryLink(2026, File(), File());

        ShouldBeProblem(result.Result, status, code);
        _audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EveryProblemCodeHasADetail()
    {
        foreach (var code in typeof(WrappedLinkProblemCodes).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetValue(null)!))
        {
            Answer(WrappedLinkResult.Refused(code));

            var result = await Controller().CreateStoryLink(2026, File(), File());

            result.Result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeAssignableTo<ProblemDetails>()
                .Which.Detail.Should().NotBeNullOrWhiteSpace(code);
        }
    }

    [Fact]
    public void TheGeneratedEnumCarriesEveryProblemCode()
    {
        var codes = typeof(WrappedLinkProblemCodes).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetValue(null)!);

        Enum.GetValues<WrappedLinkProblem>()
            .Select(p => System.Text.Json.JsonSerializer.Serialize(p).Trim('"'))
            .Should().BeEquivalentTo(codes);
    }

    [Fact]
    public async Task ADeleteIs204AndAudited()
    {
        _links.Setup(l => l.DeleteAsync(Link.Id, _subject, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var result = await Controller().DeleteLink(Link.Id);

        result.Should().BeOfType<NoContentResult>();
        _audit.Verify(a => a.LogAsync(
            AuthAuditEventType.WrappedLinkDeleted, _subject, true, It.IsAny<string?>(), It.IsAny<string?>(), null,
            It.IsAny<string?>(), null, null, null), Times.Once);
    }

    [Fact]
    public async Task ADeleteOfAnUnknownLinkIs404()
    {
        var result = await Controller().DeleteLink(Guid.CreateVersion7());

        result.Should().BeOfType<NotFoundResult>();
        _audit.VerifyNoOtherCalls();
    }
}
