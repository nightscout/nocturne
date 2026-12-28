using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Nocturne.Infrastructure.Data.Extensions;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.Analytics;

/// <summary>A goal as it is set or proposed.</summary>
/// <param name="Dataset">The dataset of the fact, as the goal facts list names it.</param>
/// <param name="Field">The fact: a period fact of the dataset.</param>
/// <param name="Days">Required: the last N days the figure covers, 1 to 90. Nullable so a body without it is refused.</param>
/// <param name="Comparison">Required. Nullable so a body without it is refused, not read as the first comparison.</param>
/// <param name="Value">Required, in the fact's unit: a glucose value in mg/dL. Nullable so a body without it is refused, not read as 0.</param>
/// <param name="DueOn">The date the goal is meant to be reached by, if any.</param>
public sealed record GoalRequest(
    [property: Required] string Dataset,
    [property: Required] string Field,
    [property: Required] int? Days,
    [property: Required] GoalComparison? Comparison,
    [property: Required] double? Value,
    DateOnly? DueOn) : IGoalTerms;

/// <summary>The next step of a goal: the same fact, with new terms.</summary>
/// <inheritdoc cref="GoalRequest"/>
public sealed record GoalNextStepRequest(
    [property: Required] int? Days,
    [property: Required] GoalComparison? Comparison,
    [property: Required] double? Value,
    DateOnly? DueOn) : IGoalTerms;

/// <summary>The terms every goal request carries. Nullable, so a request that leaves one out is refused.</summary>
public interface IGoalTerms
{
    int? Days { get; }

    GoalComparison? Comparison { get; }

    double? Value { get; }

    DateOnly? DueOn { get; }
}

/// <summary>
/// A person's goals: each compares a period fact of the reports engine with a value. An owner of the site, on a sign-in
/// session or a credential that holds full access, sets a goal, in force at once, and accepts, declines and retires;
/// anyone else who holds <see cref="Scope.GoalsWrite"/> proposes, and the proposal waits for an owner. At most one goal of a fact is in force; a new one
/// replaces it only as its next step.
/// </summary>
/// <remarks>
/// Reads need <see cref="Scope.ReportsRead"/> and writes <see cref="Scope.GoalsWrite"/> alone. A goal's progress needs
/// the fact's own scopes as a flag fact does; a reader without them, or limited to 24 hours, gets the goal without
/// progress and the reason
/// (<see cref="GoalViews.Of"/>). Reads never write: the daily judging (<see cref="GoalJudgingJob"/>) records when a
/// goal is reached. Share and guest links are refused, and the tables are hidden from shares too. Nothing is cached:
/// progress is per reader. A write clears the goals the People overview keeps (<see cref="TenantCacheFamily.Goals"/>).
/// </remarks>
[ApiController]
[Tags("Analytics")]
[Route("api/v4/goals")]
[DenyNoAccountViewer]
[Produces("application/json")]
[ClientPropertyName("goals")]
[ErrorEnvelope]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ClearsTenantCache(TenantCacheFamily.Goals)]
public class GoalsController(
    IGoalRepository goals,
    IGoalCatalogue catalogue,
    IGoalJudge judge,
    ITenantMembershipRepository members,
    IPatientRecordRepository patientRecords,
    ITenantAccessor tenant,
    TimeProvider time) : ControllerBase
{
    internal const string OwnerOnlyCode = "goal_owner_only";
    internal const string ActiveForFactCode = "goal_active_for_fact";
    internal const string PredecessorReplacedCode = "goal_predecessor_replaced";
    internal const string PredecessorProposedCode = "goal_predecessor_proposed";
    internal const string WrongStateCode = "goal_wrong_state";
    internal const string TooManyProposalsCode = "goal_too_many_proposals";

    /// <summary>The person's goals, oldest first, each with its record, its steps and its progress for the caller.</summary>
    /// <param name="progress">
    /// False for the goals' terms alone: no progress, so nothing is read and no read is audited. A report that states a
    /// goal beside its own figure needs no more.
    /// </param>
    /// <param name="ct">Cancels the read.</param>
    [HttpGet]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(GoalsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<GoalsResponse>> GetGoals([FromQuery] bool progress = true, CancellationToken ct = default)
    {
        var all = await goals.GetAllAsync(ct);
        var mayWrite = HttpContext.HasScope(Scope.GoalsWrite);
        var cannotSet = GoalViews.SetRefusalOf(mayWrite, mayWrite && await CallerHasOwnerMembershipAsync(ct), CredentialActsAsOwner());
        var owner = cannotSet is null;
        var views = progress
            ? await ViewsAsync(all, all, owner, StatusCodes.Status200OK, ct)
            : GoalViews.ForReader(
                judge.ViewTerms(
                    all, all, HttpContext.GetGrantedScopes(), HttpContext.IsCallerHistoryClamped(),
                    await GoalJudge.TodayAsync(HttpContext.RequestServices, time.GetUtcNow(), ct)),
                owner);
        return Ok(new GoalsResponse(views, CanSet: owner, CanPropose: mayWrite && !owner, cannotSet));
    }

    /// <summary>
    /// The consensus preset sets, each naming its source, those for the person's target group apart from the rest, and
    /// every period fact a goal may name, each field permitted or not by the caller's scopes, with the scopes it needs,
    /// its goal in force and its place. Reads the goals and the target group, and no figure.
    /// </summary>
    [HttpGet("facts")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(GoalFactsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<GoalFactsResponse>> GetGoalFacts(CancellationToken ct)
    {
        var all = await goals.GetAllAsync(ct);
        var (presets, otherGroups) = GoalPresetSet.ForGroup(catalogue.Presets, await patientRecords.GetChosenTargetGroupAsync(ct));
        return Ok(new GoalFactsResponse(
            presets,
            otherGroups,
            [.. catalogue.FactsFor(HttpContext.GetGrantedScopes()).Select(fact => GoalFact.Of(fact, all))],
            HttpContext.IsCallerHistoryClamped()));
    }

    /// <summary>
    /// The figure of a period fact over the last days, as a goal on it would be compared with now, for the editor's
    /// preview. Judges no goal and stores nothing. A caller who cannot check the fact gets the reason and no figure.
    /// </summary>
    /// <param name="days">The last N days the figure covers, 1 to 90.</param>
    /// <param name="dataset">The dataset of the fact, as the goal facts list names it.</param>
    /// <param name="field">The fact: a period fact of the dataset.</param>
    /// <param name="ct">Stops the read.</param>
    [HttpGet("figure")]
    [RequireScope(Scope.ReportsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(GoalFigure), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<GoalFigure>> GetGoalFigure(
        [FromQuery, Required] int days, [FromQuery, Required] string dataset, [FromQuery, Required] string field, CancellationToken ct)
    {
        var errors = catalogue.CheckFigure(dataset, field, days);
        if (errors.Count > 0)
            return this.BadRequestValidationProblem(errors);

        return Ok(await judge.FigureAsync(
            dataset, field, days, HttpContext.GetGrantedScopes(), HttpContext.IsCallerHistoryClamped(), HttpContext.RequestServices,
            time.GetUtcNow(), ct));
    }

    /// <summary>
    /// Sets a goal, in force at once, when the caller is an owner; else proposes it, and it waits for an owner. Refused
    /// with 409 while the fact has a goal in force: propose its next step instead.
    /// </summary>
    [HttpPost]
    [RequireScope(Scope.GoalsWrite)]
    [RemoteCommand(Invalidates = ["GetGoals", "GetGoalFacts"])]
    [ProducesResponseType(typeof(GoalView), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<IActionResult> CreateGoal([FromBody] GoalRequest request, CancellationToken ct) =>
        CreateAsync(request.Dataset, request.Field, request, previousGoalId: null, ct);

    /// <summary>
    /// The next step of a goal in force, on its fact. An owner's is in force at once and moves the goal it follows to
    /// reached, or to retired when it was never reached; anyone else's waits for an owner. Refused with 409 when the
    /// goal is no longer in force, or is a proposal not yet in force.
    /// </summary>
    [HttpPost("{goalId:guid}/next-step")]
    [RequireScope(Scope.GoalsWrite)]
    [RemoteCommand(Invalidates = ["GetGoals", "GetGoalFacts"])]
    [ProducesResponseType(typeof(GoalView), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ProposeNextStep(Guid goalId, [FromBody] GoalNextStepRequest request, CancellationToken ct)
    {
        if (await goals.GetAsync(goalId, ct) is not { } previous)
            return NotFound();
        return await CreateAsync(previous.Dataset, previous.Field, request, goalId, ct);
    }

    /// <summary>Puts a proposal in force. Owners only.</summary>
    [HttpPost("{goalId:guid}/accept")]
    [RequireScope(Scope.GoalsWrite)]
    [RemoteCommand(Invalidates = ["GetGoals", "GetGoalFacts"])]
    [ProducesResponseType(typeof(GoalView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<IActionResult> AcceptGoal(Guid goalId, CancellationToken ct) =>
        AsOwnerAsync(subjectId => goals.AcceptAsync(goalId, subjectId, time.GetUtcNow().UtcDateTime, ct), ct);

    /// <summary>Declines a proposal. Owners only.</summary>
    [HttpPost("{goalId:guid}/decline")]
    [RequireScope(Scope.GoalsWrite)]
    [RemoteCommand(Invalidates = ["GetGoals", "GetGoalFacts"])]
    [ProducesResponseType(typeof(GoalView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<IActionResult> DeclineGoal(Guid goalId, CancellationToken ct) =>
        AsOwnerAsync(subjectId => goals.DeclineAsync(goalId, subjectId, time.GetUtcNow().UtcDateTime, ct), ct);

    /// <summary>Retires a goal in force. Owners only.</summary>
    [HttpPost("{goalId:guid}/retire")]
    [RequireScope(Scope.GoalsWrite)]
    [RemoteCommand(Invalidates = ["GetGoals", "GetGoalFacts"])]
    [ProducesResponseType(typeof(GoalView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<IActionResult> RetireGoal(Guid goalId, CancellationToken ct) =>
        AsOwnerAsync(subjectId => goals.RetireAsync(goalId, subjectId, time.GetUtcNow().UtcDateTime, ct), ct);

    private async Task<IActionResult> CreateAsync(
        string dataset, string field, IGoalTerms terms, Guid? previousGoalId, CancellationToken ct)
    {
        if (HttpContext.GetSubjectId() is not { } subjectId)
            return Unauthorized();

        var (days, comparison, value) = (terms.Days!.Value, terms.Comparison!.Value, terms.Value!.Value);
        var errors = catalogue.Check(dataset, field, days, comparison, value);
        if (errors.Count > 0)
            return this.BadRequestValidationProblem(errors);

        var draft = new GoalDraft(dataset, field, days, comparison, value, terms.DueOn, previousGoalId);
        var owner = await CallerIsOwnerAsync(ct);
        var write = await goals.CreateAsync(draft, subjectId, owner, time.GetUtcNow().UtcDateTime, ct);
        return write.Change == GoalChange.Changed
            ? StatusCode(StatusCodes.Status201Created, await ViewAsync(write.Goal!, owner, StatusCodes.Status201Created, ct))
            : Refusal(write.Change);
    }

    private async Task<IActionResult> AsOwnerAsync(Func<Guid, Task<GoalWrite>> change, CancellationToken ct)
    {
        if (HttpContext.GetSubjectId() is not { } subjectId)
            return Unauthorized();
        if (!await CallerHasOwnerMembershipAsync(ct))
        {
            return this.ProblemWithCode(
                OwnerOnlyCode, "Only an owner of this site can accept, decline or retire a goal.", StatusCodes.Status403Forbidden);
        }
        if (!CredentialActsAsOwner())
        {
            return this.ProblemWithCode(
                OwnerOnlyCode,
                "This credential can only propose goals. To accept, decline or retire a goal, sign in to this site.",
                StatusCodes.Status403Forbidden);
        }

        var write = await change(subjectId);
        return write.Change == GoalChange.Changed
            ? Ok(await ViewAsync(write.Goal!, actsAsOwner: true, StatusCodes.Status200OK, ct))
            : Refusal(write.Change);
    }

    private IActionResult Refusal(GoalChange change) => change switch
    {
        GoalChange.ActiveForFact => this.ProblemWithCode(
            ActiveForFactCode,
            "This fact already has a goal in force. Propose the next step of that goal.",
            StatusCodes.Status409Conflict),
        GoalChange.PredecessorReplaced => this.ProblemWithCode(
            PredecessorReplacedCode,
            "The goal this step follows is no longer in force.",
            StatusCodes.Status409Conflict),
        GoalChange.PredecessorProposed => this.ProblemWithCode(
            PredecessorProposedCode,
            "The goal this step follows is a proposal. An owner must accept it before it can have a next step.",
            StatusCodes.Status409Conflict),
        GoalChange.WrongState => this.ProblemWithCode(
            WrongStateCode,
            "The goal is not in a state that allows this.",
            StatusCodes.Status409Conflict),
        GoalChange.TooManyProposals => this.ProblemWithCode(
            TooManyProposalsCode,
            $"You already have {GoalLimits.MaxOpenProposals} proposals that wait for an owner. An owner must answer one first.",
            StatusCodes.Status409Conflict),
        GoalChange.OtherFact => this.BadRequestValidationProblem(new Dictionary<string, string[]>
        {
            ["field"] = ["A next step names the fact of the goal it follows."],
        }),
        _ => NotFound(),
    };

    /// <summary>A goal just written, as the caller reads it, sent with <paramref name="status"/>.</summary>
    private async Task<GoalView> ViewAsync(Goal goal, bool actsAsOwner, int status, CancellationToken ct) =>
        (await ViewsAsync([goal], await goals.GetAllAsync(ct), actsAsOwner, status, ct))[0];

    private async Task<IReadOnlyList<GoalView>> ViewsAsync(
        IReadOnlyList<Goal> some, IReadOnlyList<Goal> all, bool actsAsOwner, int status, CancellationToken ct) =>
        GoalViews.ForReader(
            await judge.ViewAsync(
                some, all, HttpContext.GetGrantedScopes(), HttpContext.IsCallerHistoryClamped(), HttpContext.RequestServices,
                time.GetUtcNow(), status, ct),
            actsAsOwner);

    /// <summary>
    /// Whether the caller acts as an owner of the site: they hold <see cref="Scope.GoalsWrite"/>, have an owner
    /// membership (<see cref="CallerHasOwnerMembershipAsync"/>) and a credential that acts as one
    /// (<see cref="CredentialActsAsOwner"/>).
    /// </summary>
    private async Task<bool> CallerIsOwnerAsync(CancellationToken ct) =>
        HttpContext.HasScope(Scope.GoalsWrite) && CredentialActsAsOwner() && await CallerHasOwnerMembershipAsync(ct);

    /// <summary>The caller's membership whose end has not passed holds the Owner role.</summary>
    private async Task<bool> CallerHasOwnerMembershipAsync(CancellationToken ct) =>
        HttpContext.GetSubjectId() is { } subjectId
        && await members.FindMemberAsync(tenant.TenantId, subjectId, ct) is { IsOwner: true } member
        && !MembershipLiveness.HasEnded(member.AccessEndsAt, time.GetUtcNow().UtcDateTime);

    /// <summary>
    /// The credential is a sign-in session, or holds full access. Every owner's session holds full access, one opened
    /// from a login link too. A delegated credential (an app's OAuth token, a direct grant) that holds
    /// <see cref="Scope.GoalsWrite"/> without full access only proposes, even an owner's, as the scope's consent says.
    /// </summary>
    private bool CredentialActsAsOwner() =>
        !RequireInteractiveSessionAttribute.Refuses(HttpContext) || HttpContext.GetGrantedScopes().Contains(Scope.FullAccess);
}
