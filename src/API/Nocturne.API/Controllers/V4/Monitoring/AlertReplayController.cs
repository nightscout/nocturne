using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.RateLimiting;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Monitoring;

/// <summary>
/// Replay of the enabled alert rules over a past time window: the last 24 hours by default, or one
/// calendar day. Each result lists the alerts that would have fired. A dry run adds a rule from the
/// request that is not saved.
/// </summary>
/// <seealso cref="AlertReplayReadScopeGuard"/>
/// <seealso cref="AlertRuleScopeGuard"/>
[ApiController]
[Tags("Monitoring")]
[Authorize]
[RequireScope(Scope.AlertsRead)]
[Route("api/v4/alerts/replay")]
[DenyNoAccountViewer]
public class AlertReplayController : ControllerBase
{
    private readonly IAlertReplayService _replayService;

    public AlertReplayController(IAlertReplayService replayService)
    {
        _replayService = replayService;
    }

    /// <summary>
    /// Replay enabled rules over a window. <c>date=null</c> replays the rolling last 24 hours;
    /// otherwise replays that calendar day in <c>timezone</c> (UTC if omitted).
    /// </summary>
    [HttpPost]
    [LimitPerPerson<AlertReplayLimiter>]
    [RemoteCommand]
    [ProducesResponseType(typeof(AlertReplayResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AlertReplayResult>> Replay(
        [FromBody] AlertReplayRequest request, CancellationToken ct)
    {
        var result = await _replayService.ReplayAsync(
            request.Date, request.Timezone, request.From, request.To, request.ExcludedRuleIds ?? [], ct);
        return Ok(AlertReplayReadScopeGuard.Redact(result, HttpContext.GetGrantedScopes()));
    }

    /// <summary>
    /// Dry-run replay variant for the rule editor. Layers a user-provided rule definition
    /// onto the saved rule set for one call (never persisted), so authors can answer
    /// "would my new/edited rule have woken me last night?" before saving.
    /// </summary>
    [HttpPost("dry-run")]
    [LimitPerPerson<AlertReplayLimiter>]
    [ScopeDecidedBy(typeof(AlertRuleScopeGuard))]
    [RemoteCommand]
    [ProducesResponseType(typeof(AlertReplayResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AlertReplayResult>> ReplayDryRun(
        [FromBody] AlertReplayDryRunRequest request, CancellationToken ct)
    {
        if (Invalid(request.Rule) is { } invalid)
            return invalid;
        var rule = ToOverride(request.Rule);
        if (AlertRuleScopeGuard.FindMissingScope(rule, HttpContext.GetGrantedScopes()) is { } missingScope)
            return this.ForbiddenForScope(missingScope);

        var result = await _replayService.ReplayDryRunAsync(
            request.Date, request.Timezone, request.From, request.To, rule, request.ExcludedRuleIds ?? [], ct);
        return Ok(AlertReplayReadScopeGuard.Redact(result, HttpContext.GetGrantedScopes()));
    }

    /// <summary>
    /// The times an unsaved rule would have fired over the recent past, newest first. Answers
    /// "when would this alert last have gone off?" before the rule is saved.
    /// </summary>
    [HttpPost("dry-run/firings")]
    [LimitPerPerson<AlertReplayLimiter>]
    [ScopeDecidedBy(typeof(AlertRuleScopeGuard))]
    [RemoteCommand]
    [ProducesResponseType(typeof(AlertFiringSearchResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AlertFiringSearchResult>> FindFirings(
        [FromBody] AlertFiringSearchRequest request, CancellationToken ct)
    {
        if (Invalid(request.Rule) is { } invalid)
            return invalid;
        var rule = ToOverride(request.Rule);
        if (AlertRuleScopeGuard.FindMissingScope(rule, HttpContext.GetGrantedScopes()) is { } missingScope)
            return this.ForbiddenForScope(missingScope);

        return Ok(await _replayService.FindFiringsAsync(rule, HttpContext.IsCallerHistoryClamped(), ct));
    }

    /// <summary>
    /// A 400 for an <c>on_unknown</c> naming none of <see cref="AlertRuleOnUnknown"/>, or a
    /// glucose freshness bound outside <see cref="AlertRuleGlucoseFreshness"/>'s range, or conditions past
    /// <see cref="AlertRuleLimits"/>, else null.
    /// </summary>
    private ObjectResult? Invalid(ReplayRuleDefinition rule)
    {
        if (rule.OnUnknown is not null && !AlertRuleOnUnknown.IsKnown(rule.OnUnknown))
            return this.BadRequestProblem(AlertRuleOnUnknown.InvalidMessage);
        if (!AlertRuleGlucoseFreshness.IsValid(rule.GlucoseFreshnessMinutes))
            return this.BadRequestProblem(AlertRuleGlucoseFreshness.InvalidMessage);
        if (AlertRuleLimits.Refusal(rule.ConditionType, rule.ConditionParams, rule.AutoResolveParams) is { } tooLarge)
            return this.BadRequestProblem(tooLarge);
        return null;
    }

    private static ReplayRuleOverride ToOverride(ReplayRuleDefinition rule) => new(
        Id: rule.Id,
        Name: rule.Name,
        ConditionType: rule.ConditionType,
        ConditionParams: rule.ConditionParams,
        Severity: rule.Severity,
        AllowThroughDnd: rule.AllowThroughDnd,
        AutoResolveEnabled: rule.AutoResolveEnabled,
        AutoResolveParams: rule.AutoResolveParams,
        OnUnknown: rule.OnUnknown,
        GlucoseFreshnessMinutes: rule.GlucoseFreshnessMinutes);
}

/// <summary>Request body for the firing search.</summary>
public record AlertFiringSearchRequest(ReplayRuleDefinition Rule);

/// <summary>
/// Request body for the alerts replay endpoint. <paramref name="From"/> and
/// <paramref name="To"/> are absolute UTC instants and take precedence over
/// <paramref name="Date"/> + <paramref name="Timezone"/> when set, allowing replay of an
/// arbitrary window (not just a calendar day). The rules <paramref name="ExcludedRuleIds"/> names
/// are replayed as if they were off.
/// </summary>
public record AlertReplayRequest(
    DateOnly? Date,
    string? Timezone,
    DateTime? From = null,
    DateTime? To = null,
    IReadOnlyList<Guid>? ExcludedRuleIds = null);

/// <summary>
/// Request body for the dry-run replay endpoint. <see cref="ReplayRuleDefinition.Id"/> is
/// optional: when present and matching an existing rule it replaces it for the simulation;
/// otherwise the rule is appended for the call. <paramref name="From"/>/<paramref name="To"/> and
/// <paramref name="ExcludedRuleIds"/>, which can name the rule itself, behave the same as on <see cref="AlertReplayRequest"/>.
/// </summary>
public record AlertReplayDryRunRequest(
    DateOnly? Date,
    string? Timezone,
    ReplayRuleDefinition Rule,
    DateTime? From = null,
    DateTime? To = null,
    IReadOnlyList<Guid>? ExcludedRuleIds = null);

/// <summary>
/// In-memory rule definition used by the dry-run endpoint. Mirrors the editor's pre-save
/// shape — the controller doesn't deserialise the condition tree itself, just the
/// <see cref="ConditionParams"/> JSON blob the rule body would have stored.
/// <see cref="OnUnknown"/> is one of <see cref="AlertRuleOnUnknown"/>; null is the stored rule's
/// word when <see cref="Id"/> names one, else <c>hold</c>. <see cref="GlucoseFreshnessMinutes"/> is
/// in <see cref="AlertRuleGlucoseFreshness"/>'s range; null is the stored rule's bound in the same
/// way, else the engine's default.
/// </summary>
public record ReplayRuleDefinition(
    Guid? Id,
    string Name,
    AlertConditionType ConditionType,
    string ConditionParams,
    AlertRuleSeverity Severity,
    bool AllowThroughDnd,
    bool AutoResolveEnabled,
    string? AutoResolveParams,
    string? OnUnknown = null,
    int? GlucoseFreshnessMinutes = null);
