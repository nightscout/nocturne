using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using OpenApi.Remote.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Reports;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// The tenants the signed-in account belongs to. A caller can list them, read an overview of each,
/// and check whether a slug is available. A caller can create a tenant when the operator allows
/// self-service creation.
/// </summary>
/// <seealso cref="ITenantService"/>
[ApiController]
[Tags("Identity")]
[Route("api/v4/me/tenants")]
[Produces("application/json")]
[Authorize]
public class MyTenantsController : ControllerBase
{
    private readonly ITenantService _tenantService;
    private readonly ITenantOverviewService _overviewService;
    private readonly IFlagRuleCatalogue _catalogue;
    private readonly OperatorConfiguration _config;

    public MyTenantsController(
        ITenantService tenantService,
        ITenantOverviewService overviewService,
        IFlagRuleCatalogue catalogue,
        IOptions<OperatorConfiguration> config)
    {
        _tenantService = tenantService;
        _overviewService = overviewService;
        _catalogue = catalogue;
        _config = config.Value;
    }

    /// <summary>
    /// Resolves the subject the caller answers for, or the response to send in its place.
    /// Three credentials authenticate without a subject of their own: a guest session, whose grant
    /// records the data owner instead; the instance key, a service credential; and development
    /// auto-authentication. None of them is a member of any tenant, so each gets
    /// <paramref name="noMemberships"/> rather than a rejection — a 401 reads as an expired
    /// credential and bounces a live session to the login page.
    /// </summary>
    private ActionResult? ResolveOwnSubject<T>(
        T noMemberships, out AuthContext caller, out Guid subjectId)
    {
        caller = HttpContext.GetAuthContext() ?? AuthContext.Unauthenticated();
        subjectId = Guid.Empty;

        if (!caller.IsAuthenticated)
            return Unauthorized();

        if (caller.SubjectId is not { } id)
            return Ok(noMemberships);

        subjectId = id;
        return null;
    }

    /// <summary>
    /// The refusal for a credential that names a subject but is not that subject's own login
    /// (<see cref="OverviewCredential.Admits"/>), whose answers here span every tenant the subject
    /// belongs to; null for every other caller. A caller with no subject reads nothing and is
    /// answered as <see cref="ResolveOwnSubject{T}"/> says.
    /// </summary>
    private ActionResult? CrossTenantRefusal(AuthContext caller) =>
        caller is { IsAuthenticated: true, SubjectId: not null } && !OverviewCredential.Admits(caller)
            ? StatusCode(StatusCodes.Status403Forbidden)
            : null;

    /// <summary>
    /// Returns every tenant the caller belongs to, or with <paramref name="reachableOnly"/> only
    /// those they can go to. A credential that is not a session
    /// (<see cref="SessionCredentials.IsSession"/>) was issued for the one tenant it authenticated on
    /// (<see cref="AuthContext.TenantId"/>), so it lists that tenant only.
    /// </summary>
    /// <param name="reachableOnly">Leaves out inactive tenants.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <seealso cref="ITenantService.GetTenantsForSubjectAsync"/>
    /// <seealso cref="ITenantService.GetReachableTenantsForSubjectAsync"/>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<TenantDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMyTenants(
        [FromQuery] bool reachableOnly = false, CancellationToken ct = default)
    {
        if (ResolveOwnSubject(new List<TenantDto>(), out var caller, out var subjectId) is { } answer)
            return answer;

        var tenants = reachableOnly
            ? await _tenantService.GetReachableTenantsForSubjectAsync(subjectId, ct)
            : await _tenantService.GetTenantsForSubjectAsync(subjectId, ct);
        return Ok(SessionCredentials.IsSession(caller.AuthType)
            ? tenants
            : tenants.Where(t => t.Id == caller.TenantId).ToList());
    }

    /// <summary>
    /// Returns the people the caller may read glucose for that the query keeps, in its order: everyone, as
    /// <see cref="ITenantOverviewService.GetOverviewAsync"/> orders them, or with a group only that group's
    /// (<see cref="ITenantOverviewService.GetGroupOverviewAsync"/>). A read: a POST only so the query travels in the body.
    /// </summary>
    /// <param name="request">The group, the flag rules and the query.</param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpPost("overview")]
    [RemoteQuery]
    [ProducesResponseType(typeof(TenantOverviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TenantOverviewResponse>> GetOverview(
        [FromBody] PeopleOverviewRequest request, CancellationToken ct)
    {
        var caller = HttpContext.GetAuthContext() ?? AuthContext.Unauthenticated();
        if (!caller.IsAuthenticated)
            return Unauthorized();
        if (CrossTenantRefusal(caller) is { } credentialRefusal)
            return credentialRefusal;

        var query = request.Query ?? PeopleQuery.Empty;
        if (FactRefusal(query) is { } refusal)
            return refusal;

        var flagRules = FlagRulesOf(request.Rules);
        if (request.Group is { } groupId)
            return caller.SubjectId is { } member
                && await _overviewService.GetGroupOverviewAsync(
                    member, groupId, flagRules, query,
                    caller.LimitTo24Hours, ct, request.Goals == true)
                    is { } groupOverview
                ? Ok(groupOverview)
                : NoSuchGroup();

        // See ResolveOwnSubject for why a caller without a subject is answered, not refused.
        if (caller.SubjectId is not { } subjectId)
            return Ok(new TenantOverviewResponse([], null, 0, []));

        var overview = await _overviewService.GetOverviewAsync(
            subjectId, flagRules, query,
            caller.LimitTo24Hours, ct, request.Goals == true);
        return Ok(overview);
    }

    /// <inheritdoc cref="ITenantOverviewService.GetGroupsAsync"/>
    /// <param name="ct">Cancels the operation.</param>
    [HttpGet("overview/groups")]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<StaffGroup>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetGroups(CancellationToken ct)
    {
        if (ResolveOwnSubject(new List<StaffGroup>(), out var caller, out var subjectId) is { } answer)
            return answer;
        if (CrossTenantRefusal(caller) is { } credentialRefusal)
            return credentialRefusal;

        return Ok(await _overviewService.GetGroupsAsync(subjectId, ct));
    }

    /// <summary>
    /// Returns the period statistics of every person <see cref="GetOverview"/> lists for the same group, rules and query
    /// (<see cref="ITenantOverviewService.GetReviewAsync"/>). A read: a POST only so the query travels in the body.
    /// </summary>
    /// <param name="request">The group, the period, the flag rules and the query.</param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpPost("overview/review")]
    [RemoteQuery]
    [ProducesResponseType(typeof(TenantReviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TenantReviewResponse>> GetReview(
        [FromBody] PeopleReviewRequest request, CancellationToken ct)
    {
        // A caller without a subject is answered by the service, which states the periods: see
        // ResolveOwnSubject for why it is not refused.
        var caller = HttpContext.GetAuthContext() ?? AuthContext.Unauthenticated();
        if (!caller.IsAuthenticated)
            return Unauthorized();
        if (CrossTenantRefusal(caller) is { } credentialRefusal)
            return credentialRefusal;

        var days = request.Days;
        if (!TenantReviewPeriods.IsSupported(days))
            return UnsupportedPeriod();

        var query = request.Query ?? PeopleQuery.Empty;
        if (FactRefusal(query) is { } refusal)
            return refusal;

        var flagRules = FlagRulesOf(request.Rules);
        if (request.Group is { } groupId)
            return caller.SubjectId is { } subjectId
                && await _overviewService.GetGroupReviewAsync(
                    subjectId, groupId, days, flagRules,
                    query, caller.LimitTo24Hours, ct)
                    is { } groupReview
                ? Ok(groupReview)
                : NoSuchGroup();

        var review = await _overviewService.GetReviewAsync(
            caller.SubjectId, days, flagRules, query,
            caller.LimitTo24Hours, ct);
        return Ok(review);
    }

    /// <summary>Rules are judged only when asked for by name.</summary>
    private static OverviewRuleSet FlagRulesOf(OverviewRuleSet? rules) => rules ?? OverviewRuleSet.Fixed;

    /// <summary>What is wrong with the facts the query's fact filters name (<see cref="IFlagRuleCatalogue.CheckFacts"/>); null when they check.</summary>
    private ActionResult? FactRefusal(PeopleQuery query) =>
        _catalogue.CheckFacts(query) is { Count: > 0 } errors
            ? this.BadRequestValidationProblem(errors)
            : null;

    private ObjectResult UnsupportedPeriod() =>
        this.BadRequestProblem($"The period must be one of {string.Join(", ", TenantReviewPeriods.Days)} days.");

    /// <summary>A group the caller is not in as current staff reads as one that does not exist.</summary>
    private ObjectResult NoSuchGroup() =>
        Problem(detail: "No such group.", statusCode: StatusCodes.Status404NotFound, title: "Not Found");

    /// <inheritdoc cref="ITenantOverviewService.GetPersonAsync"/>
    /// <param name="tenantId">The person's tenant.</param>
    /// <param name="rules">The flag rules judged beside the fixed reasons; the fixed reasons only when not given.</param>
    /// <param name="goals">Whether the person carries their goals in force (<see cref="TenantOverviewItem.Goals"/>).</param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpGet("overview/person")]
    [RemoteQuery]
    [ProducesResponseType(typeof(TenantPersonDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TenantPersonDetail>> GetPerson(
        [FromQuery] Guid tenantId, [FromQuery] OverviewRuleSet? rules, [FromQuery] bool goals = false, CancellationToken ct = default)
    {
        var caller = HttpContext.GetAuthContext() ?? AuthContext.Unauthenticated();
        if (!caller.IsAuthenticated)
            return Unauthorized();
        if (CrossTenantRefusal(caller) is { } credentialRefusal)
            return credentialRefusal;

        if (tenantId == Guid.Empty)
            return this.BadRequestProblem("A tenant id is required.");

        var person = await _overviewService.GetPersonAsync(
            caller.SubjectId, tenantId, FlagRulesOf(rules),
            caller.LimitTo24Hours, ct, goals);
        return person is null
            ? Problem(
                detail: "No such person.",
                statusCode: StatusCodes.Status404NotFound,
                title: "Not Found")
            : Ok(person);
    }

    /// <inheritdoc cref="ITenantOverviewService.GetPersonReviewAsync"/>
    /// <param name="tenantId">The person's tenant.</param>
    /// <param name="days">The length of the period: 14, 30 or 90.</param>
    /// <param name="ct">Cancels the operation.</param>
    [HttpGet("overview/person/review")]
    [RemoteQuery]
    [ProducesResponseType(typeof(TenantReviewResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TenantReviewResponse>> GetPersonReview(
        [FromQuery] Guid tenantId, [FromQuery] int days, CancellationToken ct = default)
    {
        var caller = HttpContext.GetAuthContext() ?? AuthContext.Unauthenticated();
        if (!caller.IsAuthenticated)
            return Unauthorized();
        if (CrossTenantRefusal(caller) is { } credentialRefusal)
            return credentialRefusal;

        if (tenantId == Guid.Empty)
            return this.BadRequestProblem("A tenant id is required.");

        if (!TenantReviewPeriods.IsSupported(days))
            return UnsupportedPeriod();

        var review = await _overviewService.GetPersonReviewAsync(
            caller.SubjectId, tenantId, days,
            caller.LimitTo24Hours, ct);
        return review is null
            ? Problem(
                detail: "No such person.",
                statusCode: StatusCodes.Status404NotFound,
                title: "Not Found")
            : Ok(review);
    }

    /// <inheritdoc cref="ITenantService.CreateAsync"/>
    [HttpPost]
    [DenyDemoSubject]
    [DenyRemoteSession]
    [RemoteCommand(Invalidates = ["GetMyTenants"])]
    [ProducesResponseType(typeof(TenantCreatedDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreateTenant(
        [FromBody] CreateMyTenantRequest request, CancellationToken ct)
    {
        if (!_config.AllowSelfServiceCreation)
            return Forbid();

        var authContext = HttpContext.GetAuthContext();
        if (authContext?.SubjectId == null)
            return Unauthorized();

        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        var validation = await _tenantService.ValidateSlugAsync(request.Slug, ct);
        if (!validation.IsValid)
            return this.BadRequestProblem(validation.Message);

        var tenant = await _tenantService.CreateAsync(
            request.Slug, request.DisplayName, authContext.SubjectId.Value, ct);

        return Created($"/api/v4/me/tenants", tenant);
    }

    /// <inheritdoc cref="ITenantService.ValidateSlugAsync(string, CancellationToken)"/>
    [HttpGet("validate-slug")]
    [AllowAnonymous]
    [AnonymousUntilSetupComplete]
    [DenyDemoSubject]
    [AllowDuringSetup]
    [EnableRateLimiting("name-availability")]
    [RemoteQuery]
    [ProducesResponseType(typeof(SlugValidationResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ValidateSlug([FromQuery] string slug, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return Ok(new SlugValidationResult(false, "Slug is required"));

        var result = await _tenantService.ValidateSlugAsync(slug, ct);
        return Ok(result);
    }
}

public record CreateMyTenantRequest(string Slug, string DisplayName);

/// <summary>A read of the people the caller follows.</summary>
/// <param name="Group">One of the caller's groups (<see cref="MyTenantsController.GetGroups"/>); 404 for any other. Everyone the caller follows when left out.</param>
/// <param name="Rules">The flag rules judged beside the fixed reasons; the fixed reasons only when left out.</param>
/// <param name="Query">The slice of them to read; everyone, in the read's own order, when left out.</param>
public sealed record PeopleOverviewRequest(Guid? Group, OverviewRuleSet? Rules, PeopleQuery? Query)
{
    /// <summary>Whether each person carries their goals in force (<see cref="TenantOverviewItem.Goals"/>); when left out, only for a query that needs them.</summary>
    public bool? Goals { get; init; }
}

/// <summary>A read of the period statistics of the people the caller follows.</summary>
/// <param name="Group">
/// One of the caller's groups (<see cref="MyTenantsController.GetGroups"/>); 404 for any other. Everyone the caller
/// follows when left out.
/// </param>
/// <param name="Days">The length of the period: 14, 30 or 90.</param>
/// <param name="Rules">The flag rules judged beside the fixed reasons; the fixed reasons only when left out.</param>
/// <param name="Query">The slice of them to read; everyone, in the read's own order, when left out.</param>
public sealed record PeopleReviewRequest(
    Guid? Group, [property: Required] int Days, OverviewRuleSet? Rules, PeopleQuery? Query);
