using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Analytics;

/// <summary>
/// <c>/api/v4/goals</c>: an owner's goal is in force at once and a member's proposal waits; only an owner accepts,
/// declines and retires; a goal whose fact the catalogue refuses never reaches the store; each refusal of the store is
/// its own code; and the list says which writes the caller may make.
/// </summary>
[Trait("Category", "Unit")]
public class GoalsControllerTests
{
    private readonly Mock<IGoalRepository> _goals = new();
    private readonly Mock<IGoalCatalogue> _catalogue = new();
    private readonly Mock<IGoalJudge> _judge = new();
    private readonly Mock<ITenantMembershipRepository> _members = new();
    private readonly Mock<IPatientRecordRepository> _patientRecords = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero));
    private readonly Guid _tenantId = Guid.CreateVersion7();
    private readonly Guid _subjectId = Guid.CreateVersion7();

    private static readonly IReadOnlySet<string> Proposer = new HashSet<string> { Scope.GlucoseRead, Scope.ReportsRead, Scope.GoalsWrite };

    private static readonly IReadOnlySet<string> Owner = new HashSet<string> { Scope.FullAccess };

    private static readonly GoalRequest Request = new("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 70, new DateOnly(2027, 3, 1));

    public GoalsControllerTests()
    {
        _catalogue.Setup(c => c.Check(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<GoalComparison>(), It.IsAny<double>()))
            .Returns(new Dictionary<string, string[]>());
        _goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _judge.Setup(j => j.ViewAsync(It.IsAny<IReadOnlyList<Goal>>(), It.IsAny<IReadOnlyList<Goal>>(), It.IsAny<IReadOnlySet<string>>(),
                It.IsAny<bool>(), It.IsAny<IServiceProvider>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<Goal> some, IReadOnlyList<Goal> _, IReadOnlySet<string> _, bool _, IServiceProvider _, DateTimeOffset _, int _, CancellationToken _) =>
                [.. some.Select(View)]);
    }

    private static GoalView View(Goal goal) => new(
        goal.Id, goal.Dataset, goal.Field, goal.Days, goal.Comparison, goal.Value, "%", FlagFactGlucose.None, goal.DueOn, goal.State, goal.PreviousGoalId,
        null, null, goal.AgreedAt, goal.EndedAt, goal.CreatedAt, null, [], [], null, null, null, false, goal.Field, null, null, null, Overdue: false);

    private Goal GoalOf(GoalState state, Guid? previous = null) =>
        new(Guid.CreateVersion7(), "glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 70, null, state, previous,
            _subjectId, null, null, null, _time.GetUtcNow().UtcDateTime, []);

    private void IsMember(bool owner, DateTime? endsAt = null)
    {
        var role = owner
            ? new TenantMemberRoleRecord(Guid.NewGuid(), "Owner", RoleSeeds.Owner, [Scope.FullAccess])
            : new TenantMemberRoleRecord(Guid.NewGuid(), "Caretaker", RoleSeeds.Caretaker, [Scope.ReportsRead, Scope.GoalsWrite]);
        _members.Setup(m => m.FindMemberAsync(_tenantId, _subjectId, It.IsAny<CancellationToken>())).ReturnsAsync(new TenantMemberRecord(
            Guid.NewGuid(), _tenantId, _subjectId, "Member", "member", true, false, false, Nocturne.Core.Models.Authorization.SubjectKind.Local, null, false, true, [role], null, null, null,
            false, endsAt, null, null, DateTime.UnixEpoch, []));
    }

    private GoalsController Controller(
        IReadOnlySet<string> scopes, bool clamped = false, bool subject = true, AuthType authType = AuthType.SessionCookie)
    {
        var httpContext = new DefaultHttpContext { RequestServices = TestRequestServices.Build(clamped) };
        httpContext.Items["AuthContext"] = new AuthContext
        {
            IsAuthenticated = true,
            AuthType = authType,
            SubjectId = subject ? _subjectId : null,
        };
        httpContext.Items["GrantedScopes"] = scopes;
        var tenant = Mock.Of<ITenantAccessor>(t => t.TenantId == _tenantId);
        return new GoalsController(_goals.Object, _catalogue.Object, _judge.Object, _members.Object, _patientRecords.Object, tenant, _time)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private void Creates(bool byOwner)
    {
        var state = byOwner ? GoalState.Active : GoalState.Proposed;
        _goals.Setup(g => g.CreateAsync(It.IsAny<GoalDraft>(), _subjectId, byOwner, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GoalDraft d, Guid _, bool _, DateTime _, CancellationToken _) => new GoalWrite(GoalChange.Changed, GoalOf(state, d.PreviousGoalId)));
    }

    private static string? CodeOf(IActionResult result) =>
        result.Should().BeAssignableTo<ObjectResult>().Which.Value is ProblemDetails problem
            && problem.Extensions.TryGetValue("code", out var code) ? code as string : null;

    private static string? DetailOf(IActionResult result) =>
        (result.Should().BeAssignableTo<ObjectResult>().Which.Value as ProblemDetails)?.Detail;

    // ---- who sets and who proposes ----

    [Fact]
    public async Task An_owners_goal_is_set_in_force_at_once()
    {
        IsMember(owner: true);
        Creates(byOwner: true);

        var result = await Controller(Owner).CreateGoal(Request, CancellationToken.None);

        var created = result.Should().BeOfType<ObjectResult>().Which;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        created.Value.Should().BeOfType<GoalView>().Which.State.Should().Be(GoalState.Active);
        _goals.Verify(g => g.CreateAsync(
            new GoalDraft("glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 70, new DateOnly(2027, 3, 1), null),
            _subjectId, true, _time.GetUtcNow().UtcDateTime, It.IsAny<CancellationToken>()));
        _judge.Verify(j => j.ViewAsync(
            It.IsAny<IReadOnlyList<Goal>>(), It.IsAny<IReadOnlyList<Goal>>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<bool>(),
            It.IsAny<IServiceProvider>(), It.IsAny<DateTimeOffset>(), StatusCodes.Status201Created, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_members_goal_is_a_proposal_that_waits()
    {
        IsMember(owner: false);
        Creates(byOwner: false);

        var result = await Controller(Proposer).CreateGoal(Request, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<GoalView>().Which.State.Should().Be(GoalState.Proposed);
    }

    [Fact]
    public async Task An_owner_whose_credential_lacks_goals_write_is_not_an_owner_here()
    {
        IsMember(owner: true);
        Creates(byOwner: false);

        await Controller(new HashSet<string> { Scope.ReportsRead }).CreateGoal(Request, CancellationToken.None);

        _goals.Verify(g => g.CreateAsync(It.IsAny<GoalDraft>(), _subjectId, false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData(AuthType.OAuthAccessToken)]
    [InlineData(AuthType.DirectGrant)]
    public async Task An_owners_app_credential_holding_goals_write_only_proposes_and_cannot_answer(AuthType authType)
    {
        IsMember(owner: true);
        Creates(byOwner: false);
        var controller = Controller(Proposer, authType: authType);

        await controller.CreateGoal(Request, CancellationToken.None);
        var answers = new[]
        {
            await controller.AcceptGoal(Guid.NewGuid(), CancellationToken.None),
            await controller.DeclineGoal(Guid.NewGuid(), CancellationToken.None),
            await controller.RetireGoal(Guid.NewGuid(), CancellationToken.None),
        };

        _goals.Verify(g => g.CreateAsync(It.IsAny<GoalDraft>(), _subjectId, false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()));
        answers.Should().AllSatisfy(a => CodeOf(a).Should().Be(GoalsController.OwnerOnlyCode));
        answers.Should().AllSatisfy(a => DetailOf(a).Should().StartWith("This credential can only propose goals."));
        var list = (await controller.GetGoals(ct: CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<GoalsResponse>().Which;
        list.CanSet.Should().BeFalse();
        list.CanPropose.Should().BeTrue();
    }

    [Fact]
    public async Task An_owners_credential_that_holds_full_access_acts_as_the_owner()
    {
        IsMember(owner: true);
        Creates(byOwner: true);

        await Controller(Owner, authType: AuthType.OAuthAccessToken).CreateGoal(Request, CancellationToken.None);

        _goals.Verify(g => g.CreateAsync(It.IsAny<GoalDraft>(), _subjectId, true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task An_owner_whose_membership_has_ended_is_not_an_owner()
    {
        IsMember(owner: true, endsAt: _time.GetUtcNow().UtcDateTime.AddMinutes(-1));
        Creates(byOwner: false);

        await Controller(Owner).CreateGoal(Request, CancellationToken.None);

        _goals.Verify(g => g.CreateAsync(It.IsAny<GoalDraft>(), _subjectId, false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_goal_the_catalogue_refuses_is_a_validation_problem_naming_the_field_and_is_not_stored()
    {
        _catalogue.Setup(c => c.Check(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<GoalComparison>(), It.IsAny<double>()))
            .Returns(new Dictionary<string, string[]> { ["value"] = ["Send a value from 0 to 100."] });

        var result = await Controller(Owner).CreateGoal(Request, CancellationToken.None);

        var problem = result.Should().BeAssignableTo<ObjectResult>().Which;
        problem.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        problem.Value.Should().BeOfType<ValidationProblemDetails>().Which.Errors.Keys.Should().Equal("value");
        result.ShouldWriteBody("""
            {
              "title": "One or more validation errors occurred.",
              "status": 400,
              "errors": { "value": ["Send a value from 0 to 100."] }
            }
            """);
        _goals.Verify(g => g.CreateAsync(It.IsAny<GoalDraft>(), It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_caller_without_a_subject_cannot_write()
    {
        (await Controller(Owner, subject: false).CreateGoal(Request, CancellationToken.None)).Should().BeOfType<UnauthorizedResult>();
        (await Controller(Owner, subject: false).AcceptGoal(Guid.NewGuid(), CancellationToken.None)).Should().BeOfType<UnauthorizedResult>();
    }

    // ---- next steps ----

    [Fact]
    public async Task A_next_step_takes_the_fact_of_the_goal_it_follows()
    {
        IsMember(owner: false);
        Creates(byOwner: false);
        var active = GoalOf(GoalState.Active) with { Field = "timeBelow" };
        _goals.Setup(g => g.GetAsync(active.Id, It.IsAny<CancellationToken>())).ReturnsAsync(active);

        var result = await Controller(Proposer).ProposeNextStep(
            active.Id, new GoalNextStepRequest(30, GoalComparison.AtMost, 3, null), CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status201Created);
        _goals.Verify(g => g.CreateAsync(
            new GoalDraft("glucose_statistics", "timeBelow", 30, GoalComparison.AtMost, 3, null, active.Id),
            _subjectId, false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_next_step_of_no_such_goal_is_not_found()
    {
        var result = await Controller(Proposer).ProposeNextStep(
            Guid.NewGuid(), new GoalNextStepRequest(30, GoalComparison.AtMost, 3, null), CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
    }

    // ---- refusals of the store ----

    [Theory]
    [InlineData(GoalChange.ActiveForFact, GoalsController.ActiveForFactCode)]
    [InlineData(GoalChange.PredecessorReplaced, GoalsController.PredecessorReplacedCode)]
    [InlineData(GoalChange.PredecessorProposed, GoalsController.PredecessorProposedCode)]
    [InlineData(GoalChange.WrongState, GoalsController.WrongStateCode)]
    [InlineData(GoalChange.TooManyProposals, GoalsController.TooManyProposalsCode)]
    public async Task Each_conflict_of_the_store_is_a_409_with_its_code(GoalChange change, string code)
    {
        IsMember(owner: true);
        _goals.Setup(g => g.CreateAsync(It.IsAny<GoalDraft>(), _subjectId, true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GoalWrite.Refused(change));
        _goals.Setup(g => g.AcceptAsync(It.IsAny<Guid>(), _subjectId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GoalWrite.Refused(change));

        foreach (var result in new[]
                 {
                     await Controller(Owner).CreateGoal(Request, CancellationToken.None),
                     await Controller(Owner).AcceptGoal(Guid.NewGuid(), CancellationToken.None),
                 })
        {
            result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
            CodeOf(result).Should().Be(code);
        }
    }

    [Fact]
    public async Task A_step_on_another_fact_is_a_validation_problem_and_a_missing_goal_not_found()
    {
        IsMember(owner: true);
        _goals.Setup(g => g.CreateAsync(It.IsAny<GoalDraft>(), _subjectId, true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GoalWrite.Refused(GoalChange.OtherFact));
        _goals.Setup(g => g.RetireAsync(It.IsAny<Guid>(), _subjectId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GoalWrite.Refused(GoalChange.NotFound));

        var other = await Controller(Owner).CreateGoal(Request, CancellationToken.None);
        var missing = await Controller(Owner).RetireGoal(Guid.NewGuid(), CancellationToken.None);

        other.Should().BeAssignableTo<ObjectResult>().Which.Value.Should().BeOfType<ValidationProblemDetails>()
            .Which.Errors.Keys.Should().Equal("field");
        other.ShouldWriteBody("""
            {
              "title": "One or more validation errors occurred.",
              "status": 400,
              "errors": { "field": ["A next step names the fact of the goal it follows."] }
            }
            """);
        missing.Should().BeOfType<NotFoundResult>();
    }

    // ---- owner-only answers ----

    [Fact]
    public async Task Only_an_owner_accepts_declines_or_retires()
    {
        IsMember(owner: false);
        var controller = Controller(Proposer);

        foreach (var result in new[]
                 {
                     await controller.AcceptGoal(Guid.NewGuid(), CancellationToken.None),
                     await controller.DeclineGoal(Guid.NewGuid(), CancellationToken.None),
                     await controller.RetireGoal(Guid.NewGuid(), CancellationToken.None),
                 })
        {
            result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            CodeOf(result).Should().Be(GoalsController.OwnerOnlyCode);
            DetailOf(result).Should().Be("Only an owner of this site can accept, decline or retire a goal.");
        }
        _goals.Verify(g => g.AcceptAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        _goals.Verify(g => g.DeclineAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        _goals.Verify(g => g.RetireAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_owner_accepts_declines_and_retires()
    {
        IsMember(owner: true);
        var now = _time.GetUtcNow().UtcDateTime;
        var id = Guid.NewGuid();
        _goals.Setup(g => g.AcceptAsync(id, _subjectId, now, It.IsAny<CancellationToken>())).ReturnsAsync(new GoalWrite(GoalChange.Changed, GoalOf(GoalState.Active)));
        _goals.Setup(g => g.DeclineAsync(id, _subjectId, now, It.IsAny<CancellationToken>())).ReturnsAsync(new GoalWrite(GoalChange.Changed, GoalOf(GoalState.Declined)));
        _goals.Setup(g => g.RetireAsync(id, _subjectId, now, It.IsAny<CancellationToken>())).ReturnsAsync(new GoalWrite(GoalChange.Changed, GoalOf(GoalState.Retired)));

        var states = new List<GoalState>();
        foreach (var result in new[]
                 {
                     await Controller(Owner).AcceptGoal(id, CancellationToken.None),
                     await Controller(Owner).DeclineGoal(id, CancellationToken.None),
                     await Controller(Owner).RetireGoal(id, CancellationToken.None),
                 })
        {
            states.Add(result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GoalView>().Which.State);
        }

        states.Should().Equal(GoalState.Active, GoalState.Declined, GoalState.Retired);
    }

    // ---- reads ----

    [Theory]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, false, false)]
    public async Task The_list_says_whether_the_caller_sets_or_proposes(bool owner, bool goalsWrite, bool canSet, bool canPropose)
    {
        IsMember(owner);
        var scopes = goalsWrite ? (owner ? Owner : Proposer) : new HashSet<string> { Scope.ReportsRead };

        var result = await Controller(scopes).GetGoals(ct: CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GoalsResponse>().Which;
        body.CanSet.Should().Be(canSet);
        body.CanPropose.Should().Be(canPropose);
    }

    [Fact]
    public async Task The_list_judges_every_goal_for_the_caller_and_passes_on_their_24_hour_limit()
    {
        var goal = GoalOf(GoalState.Active);
        _goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([goal]);

        var result = await Controller(Proposer, clamped: true).GetGoals(ct: CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GoalsResponse>()
            .Which.Goals.Should().ContainSingle().Which.Id.Should().Be(goal.Id);
        _judge.Verify(j => j.ViewAsync(
            It.Is<IReadOnlyList<Goal>>(g => g.Single() == goal), It.IsAny<IReadOnlyList<Goal>>(), Proposer, true,
            It.IsAny<IServiceProvider>(), _time.GetUtcNow(), StatusCodes.Status200OK, It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData(true, true, AuthType.SessionCookie, null)]
    [InlineData(true, true, AuthType.OAuthAccessToken, GoalSetRefusal.OwnerNeedsOwnSession)]
    [InlineData(true, true, AuthType.DirectGrant, GoalSetRefusal.OwnerNeedsOwnSession)]
    [InlineData(false, true, AuthType.SessionCookie, GoalSetRefusal.NotOwner)]
    [InlineData(true, false, AuthType.SessionCookie, GoalSetRefusal.NoWriteAccess)]
    public async Task The_list_says_why_the_caller_cannot_set_a_goal(bool owner, bool goalsWrite, AuthType authType, GoalSetRefusal? cannotSet)
    {
        IsMember(owner);
        var scopes = goalsWrite ? Proposer : new HashSet<string> { Scope.ReportsRead };

        var result = await Controller(scopes, authType: authType).GetGoals(ct: CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GoalsResponse>().Which;
        body.CannotSet.Should().Be(cannotSet);
        body.CanSet.Should().Be(cannotSet is null);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, GoalAcceptRefusal.NotOwner)]
    public async Task A_goal_an_owner_can_accept_says_that_a_caller_who_is_not_one_cannot(bool owner, GoalAcceptRefusal? cannotAccept)
    {
        IsMember(owner);
        _goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([GoalOf(GoalState.Proposed)]);

        var result = await Controller(Proposer).GetGoals(ct: CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GoalsResponse>()
            .Which.Goals.Should().ContainSingle().Which.CannotAccept.Should().Be(cannotAccept);
    }

    [Fact]
    public async Task The_list_without_progress_states_the_terms_and_judges_nothing()
    {
        var goal = GoalOf(GoalState.Active);
        _goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([goal]);
        _judge.Setup(j => j.ViewTerms(It.IsAny<IReadOnlyList<Goal>>(), It.IsAny<IReadOnlyList<Goal>>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<bool>(), It.IsAny<DateOnly>()))
            .Returns((IReadOnlyList<Goal> some, IReadOnlyList<Goal> _, IReadOnlySet<string> _, bool _, DateOnly _) => [.. some.Select(View)]);

        var result = await Controller(Proposer, clamped: true).GetGoals(progress: false, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GoalsResponse>()
            .Which.Goals.Should().ContainSingle().Which.Id.Should().Be(goal.Id);
        _judge.Verify(j => j.ViewTerms(It.Is<IReadOnlyList<Goal>>(g => g.Single() == goal), It.IsAny<IReadOnlyList<Goal>>(), Proposer, true, It.IsAny<DateOnly>()));
        _judge.Verify(j => j.ViewAsync(It.IsAny<IReadOnlyList<Goal>>(), It.IsAny<IReadOnlyList<Goal>>(), It.IsAny<IReadOnlySet<string>>(),
            It.IsAny<bool>(), It.IsAny<IServiceProvider>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_proposal_a_member_writes_comes_back_as_one_they_cannot_accept()
    {
        IsMember(owner: false);
        Creates(byOwner: false);

        var result = await Controller(Proposer).CreateGoal(Request, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.Value.Should().BeOfType<GoalView>()
            .Which.Should().Match<GoalView>(v => v.CannotAccept == GoalAcceptRefusal.NotOwner && !v.CanAccept);
    }

    [Fact]
    public async Task The_facts_are_the_catalogues_for_the_callers_scopes_each_with_its_goal_in_force()
    {
        IReadOnlyList<GoalPresetSet> presets = [new("set", "Source", DiabetesPopulation.Type1Adult, [])];
        static CustomReportFlagFact Fact(string field) => new(
            "glucose_statistics",
            new CustomReportField(field, field, "percent", "%", field, null, true, null, null, false),
            "period", null, [Scope.GlucoseRead], 90, FlagFactGlucose.None);
        var active = GoalOf(GoalState.Active);
        var proposed = GoalOf(GoalState.Proposed) with { Field = "cv" };
        _catalogue.Setup(c => c.Presets).Returns(presets);
        _catalogue.Setup(c => c.FactsFor(Proposer)).Returns([Fact("timeInRangePercent"), Fact("cv")]);
        _goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([proposed, active]);

        var result = await Controller(Proposer, clamped: true).GetGoalFacts(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GoalFactsResponse>().Which;
        body.HistoryLimited.Should().BeTrue();
        body.Presets.Should().BeSameAs(presets);
        body.OtherGroupPresets.Should().BeEmpty("the person chose no target group");
        body.Facts.Select(f => (f.Fact.Field.Name, f.GoalInForceId)).Should().Equal(("timeInRangePercent", active.Id), ("cv", null));
        body.Facts.Select(f => (f.Section, f.Group)).Should().Equal(("glucose", "ranges"), ("glucose", "statistics"));
        body.Facts.Select(f => f.Fact).Should().OnlyContain(f => f.Dataset == "glucose_statistics" && f.Kind == "period" && f.MaxDays == 90 && f.Scopes.Single() == Scope.GlucoseRead);
    }

    [Fact]
    public async Task The_presets_for_the_persons_chosen_target_group_come_first_and_the_rest_apart()
    {
        GoalPresetSet adult = new("adult", "Source", DiabetesPopulation.Type1Adult, []);
        GoalPresetSet older = new("older", "Source", DiabetesPopulation.Elderly, []);
        _catalogue.Setup(c => c.Presets).Returns([adult, older]);
        _catalogue.Setup(c => c.FactsFor(Proposer)).Returns([]);
        _patientRecords.Setup(p => p.GetChosenTargetGroupAsync(It.IsAny<CancellationToken>())).ReturnsAsync(DiabetesPopulation.Elderly);

        var result = await Controller(Proposer).GetGoalFacts(CancellationToken.None);

        var body = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<GoalFactsResponse>().Which;
        body.Presets.Should().Equal(older);
        body.OtherGroupPresets.Should().Equal(adult);
    }

    // ---- the figure a goal would be compared with ----

    [Fact]
    public async Task The_figure_is_the_judges_for_the_callers_scopes_and_history_limit()
    {
        var figure = new GoalFigure(
            "glucose_statistics", "cv", 30, "CV", "%", FlagFactGlucose.None, null, 60, null, 34.5, null, GoalFigureData.Enough, 96, null, null);
        _catalogue.Setup(c => c.CheckFigure("glucose_statistics", "cv", 30)).Returns(new Dictionary<string, string[]>());
        _judge.Setup(j => j.FigureAsync(
                "glucose_statistics", "cv", 30, Proposer, true, It.IsAny<IServiceProvider>(), _time.GetUtcNow(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(figure);

        var result = await Controller(Proposer, clamped: true).GetGoalFigure(30, "glucose_statistics", "cv", CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(figure);
        _goals.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_figure_of_a_fact_the_catalogue_refuses_names_the_field_and_reads_nothing()
    {
        _catalogue.Setup(c => c.CheckFigure("glucose_statistics", "cv", 91))
            .Returns(new Dictionary<string, string[]> { ["days"] = ["Send the last N days as a whole number, 1 to 90."] });

        var result = await Controller(Proposer).GetGoalFigure(91, "glucose_statistics", "cv", CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.Value.Should().BeOfType<ValidationProblemDetails>()
            .Which.Errors.Keys.Should().Equal("days");
        result.Result.ShouldWriteBody("""
            {
              "title": "One or more validation errors occurred.",
              "status": 400,
              "errors": { "days": ["Send the last N days as a whole number, 1 to 90."] }
            }
            """);
        _judge.Verify(j => j.FigureAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<bool>(),
            It.IsAny<IServiceProvider>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
