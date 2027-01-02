using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Models.Responses;
using Nocturne.API.RateLimiting;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.API.Authorization;

namespace Nocturne.API.Controllers.V4.Monitoring;

/// <summary>
/// Alert rules for the tenant. Each rule sets the conditions that trigger an alert and the delivery
/// channels that receive it. Create, read, update, delete, turn on or off, and test-fire rules.
/// </summary>
/// <remarks>
/// <para>
/// Each rule owns a flat list of delivery channels. Time-of-day gating, quiet-hours, and escalation
/// chains are expressed inside the rule's condition tree (<c>time_of_day</c>, <c>do_not_disturb</c>,
/// <c>alert_state</c>) rather than as side-channel schedule/step structures.
/// </para>
/// <para>
/// Every write action requires <see cref="Scope.AlertsReadWrite"/>: a rule decides whether a
/// low-glucose alert reaches anyone, and the class-level <c>[Authorize]</c> alone is satisfied by
/// read-only credentials such as a guest-link session, which holds <c>alerts.read</c>. Both rule
/// reads require <see cref="Scope.AlertsRead"/>, and give a channel's address only to a caller who
/// also holds <see cref="Scope.AlertsReadWrite"/> (<see cref="AlertRuleResponses.ChannelFor"/>).
/// </para>
/// <para>
/// The runtime evaluation pipeline that operates on these rules is documented in
/// <c>docs/diagrams/alert-evaluation-pipeline.mmd</c> — the rendered SVG appears under
/// the Monitoring tag in the Scalar OpenAPI docs (wired via
/// <c>diagrams.yaml</c>'s <c>tags: [Monitoring]</c> entry and
/// <see cref="Configuration.TagDescriptionDocumentTransformer"/>).
/// </para>
/// </remarks>
/// <seealso cref="NocturneDbContext"/>
/// <seealso cref="IAlertReferenceService"/>
/// <seealso cref="Services.Alerts.AlertOrchestrator"/>
[ApiController]
[Tags("Monitoring")]
[Authorize]
[Route("api/v4/alert-rules")]
[DenyNoAccountViewer]
public class AlertRulesController : ControllerBase
{
    /// <summary>The problem code of a save refused because its conditions test data the caller may not read.</summary>
    internal const string RuleDataUnreadableCode = "rule_data_unreadable";

    /// <summary>The code of the 409 for a save of a rule that was changed since it was read (<see cref="AlertRuleVersion"/>).</summary>
    internal const string RuleChangedCode = "rule_changed";

    private readonly INocturneDbContextFactory _contextFactory;
    private readonly ITenantMembershipRepository _members;
    private readonly ISubjectRepository _subjects;
    private readonly IAlertRepository _alerts;
    private readonly IAlertRuleRepository _rules;
    private readonly IDndWindowRepository _dndWindows;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly IAlertReferenceService _referenceService;
    private readonly IAlertDeliveryService _deliveryService;
    private readonly IRuleScopeClassifier _scopeClassifier;
    private readonly IAlertRuleConditionValidator _conditionValidator;
    private readonly AlertRuleChannelWriter _channels;
    private readonly AlertRuleRearm _rearm;
    private readonly AlertRuleRetirement _retirement;
    private readonly ILogger<AlertRulesController> _logger;
    private readonly TimeProvider _time;
    private readonly IRelayChannelGate _relay;

    /// <summary>
    /// Initializes a new instance of <see cref="AlertRulesController"/>.
    /// </summary>
    public AlertRulesController(
        IRelayChannelGate relay,
        INocturneDbContextFactory contextFactory,
        ITenantMembershipRepository members,
        ISubjectRepository subjects,
        IAlertRepository alerts,
        IAlertRuleRepository rules,
        IDndWindowRepository dndWindows,
        ITenantAccessor tenantAccessor,
        IAlertReferenceService referenceService,
        IAlertDeliveryService deliveryService,
        IRuleScopeClassifier scopeClassifier,
        IAlertRuleConditionValidator conditionValidator,
        ISecretEncryptionService encryption,
        AlertRuleRearm rearm,
        AlertRuleRetirement retirement,
        ILogger<AlertRulesController> logger,
        TimeProvider timeProvider)
    {
        _time = timeProvider;
        _relay = relay;
        _contextFactory = contextFactory;
        _members = members;
        _subjects = subjects;
        _alerts = alerts;
        _rules = rules;
        _dndWindows = dndWindows;
        _tenantAccessor = tenantAccessor;
        _referenceService = referenceService;
        _deliveryService = deliveryService;
        _scopeClassifier = scopeClassifier;
        _conditionValidator = conditionValidator;
        _channels = new AlertRuleChannelWriter(encryption);
        _rearm = rearm;
        _retirement = retirement;
        _logger = logger;
    }

    /// <summary>
    /// List all alert rules for the current tenant with their flat channel list.
    /// Prelude reads the <c>alert_state</c> state <c>delivered</c> as <c>firing</c>, unless it sends the header
    /// <c>Nocturne-Alert-States: delivered</c> to say that its engine knows the state.
    /// </summary>
    [HttpGet]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<AlertRuleResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<AlertRuleResponse>>> GetRules(CancellationToken ct)
    {
        var rules = await _alerts.GetRulesAsync(ct);
        return Ok(await ToResponsesAsync(rules, ct));
    }

    /// <summary>
    /// The ready-made alerts, in the order they are offered: what the alert wizard lists and what
    /// the setup hub starts a tenant with.
    /// </summary>
    [HttpGet("presets")]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<AlertPresetResponse>), StatusCodes.Status200OK)]
    public ActionResult<List<AlertPresetResponse>> GetPresets() =>
        Ok(AlertPresets.All
            .Select(p => new AlertPresetResponse
            {
                Id = p.Id,
                Group = p.Group,
                Severity = p.Severity,
                CanWait = p.CanWait,
                ConditionType = p.ConditionType,
                ConditionParams = p.ConditionParams is null ? null : AlertRuleResponses.Json(p.ConditionParams),
                AutoResolve = p.AutoResolve,
                TrackerCategories = [.. p.TrackerCategories],
                TrackerOnlyAgeHours = p.TrackerOnlyAgeHours,
                StarterKind = p.StarterKind,
                Supersedes = [.. p.Supersedes],
            })
            .ToList());

    /// <summary>
    /// The values a rule's missing-data behaviour, glucose freshness bound and repeat may take.
    /// </summary>
    [HttpGet("setting-options")]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ErrorEnvelope]
    [ProducesResponseType(typeof(AlertRuleSettingOptionsResponse), StatusCodes.Status200OK)]
    public ActionResult<AlertRuleSettingOptionsResponse> GetSettingOptions()
    {
        var renotify = RustAlertEngine.RenotifyLimits();
        return Ok(new AlertRuleSettingOptionsResponse
        {
            OnUnknownValues = [.. AlertRuleOnUnknown.All],
            DefaultOnUnknown = AlertRuleOnUnknown.Hold,
            DefaultGlucoseFreshnessMinutes = AlertRuleGlucoseFreshness.DefaultMinutes,
            MinGlucoseFreshnessMinutes = AlertRuleGlucoseFreshness.MinMinutes,
            MaxGlucoseFreshnessMinutes = AlertRuleGlucoseFreshness.MaxMinutes,
            MinRenotifyIntervalMinutes = renotify.MinIntervalMinutes,
            MaxRenotifyIntervalMinutes = renotify.MaxIntervalMinutes,
            MaxRenotifySteps = renotify.MaxSteps,
            MinRenotifyStepAfter = renotify.MinStepAfter,
            MinRenotifyLevel = renotify.MinLevel,
            MaxRenotifyLevel = renotify.MaxLevel,
        });
    }

    /// <summary>
    /// The condition that closes an alert at once: the opposite of the given condition tree. The
    /// answer has no condition when the tree has no opposite.
    /// </summary>
    [HttpPost("auto-resolve-suggestion")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(typeof(AutoResolveSuggestionResponse), StatusCodes.Status200OK)]
    public ActionResult<AutoResolveSuggestionResponse> SuggestAutoResolve([FromBody] AutoResolveSuggestionRequest request)
    {
        var suggestion = request.Condition is null
            ? null
            : AutoResolveSuggestion.For(JsonSerializer.Serialize(request.Condition));
        return Ok(new AutoResolveSuggestionResponse
        {
            Condition = suggestion is null ? null : AlertRuleResponses.Json(suggestion),
        });
    }

    /// <summary>
    /// Whether an alert with the given condition could open and close at once, because the given
    /// auto-resolve condition can be true together with it. It answers for one glucose threshold against
    /// one, with a limit that names a target read from the profile's target ranges, or from the standard one for a
    /// caller who cannot read the profile, and is false for any other pair. A rule whose conditions overlap can still be saved.
    /// </summary>
    [HttpPost("auto-resolve-overlap")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(typeof(AutoResolveOverlapResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AutoResolveOverlapResponse>> CheckAutoResolveOverlap(
        [FromBody] AutoResolveOverlapRequest request,
        [FromServices] ITargetRangeResolver targetRanges,
        CancellationToken ct)
    {
        if (!Scope.Satisfies(HttpContext.GetGrantedScopes(), Scope.TherapyRead))
            return Ok(new AutoResolveOverlapResponse { Overlaps = Overlaps([]) });

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var entries = (await targetRanges.FindPermanentScheduleAsync(now, ct))?.Entries ?? [];
        if (await targetRanges.FindBGTargetEntryAsync(now, ct: ct) is { } current)
            entries = [.. entries, current];
        return Ok(new AutoResolveOverlapResponse
        {
            Overlaps = Overlaps(
                [.. entries.Select(e => new AutoResolveOverlap.TargetRange(e.Low.ToDecimal(), e.High.ToDecimal()))]),
        });

        bool Overlaps(IReadOnlyCollection<AutoResolveOverlap.TargetRange> targets) =>
            AutoResolveOverlap.Between(
                JsonSerializer.Serialize(request.Condition), JsonSerializer.Serialize(request.AutoResolve), targets);
    }

    /// <summary>
    /// How much of the given condition tree, as a rule's body, needs the glucose forecast: whether the
    /// rule cannot fire while the forecast is off, or only its forecast conditions stop.
    /// </summary>
    [HttpPost("forecast-use")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(typeof(ForecastUseResponse), StatusCodes.Status200OK)]
    public ActionResult<ForecastUseResponse> ClassifyForecastUse([FromBody] ForecastUseRequest request) =>
        Ok(new ForecastUseResponse { ForecastUse = RuleForecastUse.OfNode(JsonSerializer.Serialize(request.Condition)) });

    /// <summary>
    /// What a rule with the given condition and severity needs of its channels on Nocturne Relay: an
    /// urgent low rule needs a channel that does not use the relay before one that does, and other
    /// low rules only warn when every channel uses it.
    /// </summary>
    [HttpPost("relay-channel-requirement")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(typeof(RelayChannelRequirementResponse), StatusCodes.Status200OK)]
    public ActionResult<RelayChannelRequirementResponse> ClassifyRelayChannelRequirement(
        [FromBody] RelayChannelRequirementRequest request) =>
        Ok(new RelayChannelRequirementResponse
        {
            Requirement = RelayChannelRequirements.Of(
                request.Severity ?? AlertRuleSeverity.Warning,
                AlertsOnLow(request.ConditionType, RequestTrees.From(request.ConditionParams, null, null).ConditionParams)),
        });

    /// <summary>
    /// Get a single alert rule with its flat channel list.
    /// </summary>
    [HttpGet("{id:guid}")]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(AlertRuleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AlertRuleResponse>> GetRule(Guid id, CancellationToken ct)
    {
        var rule = await _alerts.GetRuleAsync(id, ct);
        if (rule is null)
            return NotFound();

        return Ok(await ToResponseAsync(rule, ct));
    }

    /// <summary>
    /// Create an alert rule with a flat channel list.
    /// </summary>
    [HttpPost]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["GetRules", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(typeof(AlertRuleResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AlertRuleResponse>> CreateRule(
        [FromBody] CreateAlertRuleRequest request, CancellationToken ct)
    {
        var trees = RequestTrees.From(request.ConditionParams, request.AutoResolveParams, request.ClientConfiguration);
        if (RejectInvalidConditions(request.ConditionType, trees, request.AutoResolveEnabled, request.Renotify) is { } invalid)
            return invalid;
        if (RejectChannelLevels(request.Channels?.Select(c => c.FromLevel), request.Renotify) is { } badLevel)
            return badLevel;
        if (RejectUnreadable(
                request.Name, request.ConditionType, trees, request.AutoResolveEnabled, request.Severity) is { } unreadable)
            return unreadable;
        var scopeClass = _scopeClassifier.Classify(request.ConditionType, trees.ConditionParams);
        if (await RejectRelayOnlyUrgentLowAsync(
                request.Severity ?? AlertRuleSeverity.Warning,
                _scopeClassifier.AlertsOnLow(scopeClass, request.ConditionType, trees.ConditionParams),
                request.Channels?.Select(c => (c.ChannelType, c.Destination ?? "", c.FromLevel)) ?? [],
                ct) is { } relayOnly)
            return relayOnly;

        // No cycle detection on create: the new id is server-generated, so the proposed tree
        // cannot reference an id it doesn't yet know. Cycles can only be introduced via PUT.
        await using var unit = await DbUnitOfWork.OpenAsync(_contextFactory, ct);
        var db = unit.Context;

        if (await ResolveAndValidateChannelsAsync(request.Channels, AlertRuleChannelWriter.NoStoredRecipients, db, ct) is { } badChannel)
            return badChannel;

        var leaves = RuleTrees.Leaves(request.ConditionType, trees.ConditionParams);
        if (await RejectInvalidTrackerAgeAsync(new TrackerRepository(_contextFactory, _time), leaves, ct) is { } badTracker)
            return badTracker;

        var conditionParamsJson = trees.ConditionParams;
        var ruleId = Guid.Empty;
        var refused = await unit.CommitAsync<ActionResult?>(async token =>
        {
            var (saver, changed) = await LockSaverAsync(unit, token);
            if (changed is not null)
                return changed;

            var rules = new AlertRuleRepository(unit, _time);
            await rules.LockRelationsAsync(token);
            if (await _referenceService.CheckSupersedesAsync(
                    null, request.Severity ?? AlertRuleSeverity.Warning, request.Supersedes, token) is { } badSupersedes)
                return this.BadRequestProblem(badSupersedes);
            if (request.IsEnabled
                && await RejectMissingTargetsAsync(null, request.ConditionType, conditionParamsJson, token) is { } missingTarget)
                return missingTarget;
            if (request.IsEnabled
                && await RejectMissingAuxiliaryTargetsAsync(
                    request.AutoResolveEnabled ? trees.AutoResolveParams : null, trees.ClientConfiguration, token) is { } missing)
                return missing;

            var channels = await _channels.ToWritesAsync(request.Channels ?? [], saver?.SubjectId, saver?.AccessEndsAt, db, token);
            ruleId = await rules.CreateAsync(
                new NewAlertRule(
                    new AlertRuleWrite(
                        request.Name,
                        request.Description,
                        request.ConditionType,
                        conditionParamsJson,
                        scopeClass,
                        request.Severity ?? AlertRuleSeverity.Warning,
                        request.IsEnabled,
                        request.SortOrder,
                        request.AllowThroughDnd,
                        request.AutoResolveEnabled,
                        trees.AutoResolveParams,
                        trees.ClientConfiguration ?? "{}",
                        OnUnknown: request.OnUnknown ?? AlertRuleOnUnknown.Hold,
                        GlucoseFreshnessMinutes: request.GlucoseFreshnessMinutes,
                        Supersedes: request.Supersedes,
                        Renotify: request.Renotify),
                    channels,
                    Preset: request.Preset),
                token);
            await _rearm.SaveAndClearAsync(unit, ruleId, token);
            return null;
        }, ct: ct);
        if (refused is not null)
            return refused;
        _rearm.Committed();

        return CreatedAtAction(nameof(GetRule), new { id = ruleId }, await ReadBackAsync(ruleId, ct));
    }

    /// <summary>
    /// Update an alert rule. The request replaces the rule and its channels. Send the <c>version</c> that the rule was
    /// read with, so that a rule changed since is refused with <c>409 Conflict</c> and keeps that change.
    /// </summary>
    [HttpPut("{id:guid}")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["GetRules", "GetRule", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(typeof(AlertRuleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<AlertRuleResponse>> UpdateRule(
        Guid id, [FromBody] UpdateAlertRuleRequest request, CancellationToken ct)
    {
        var tenantId = _tenantAccessor.TenantId;
        var rule = await _alerts.GetRuleAsync(id, ct);
        if (rule is null)
            return NotFound();

        var renotify = request.ClearRenotify ? null : request.Renotify ?? rule.Rule.Renotify;
        var trees = RequestTrees.From(request.ConditionParams, request.AutoResolveParams, request.ClientConfiguration);
        if (await AlertStateWords.NeedOlderAsync(HttpContext, ct))
            trees = trees.RestoredFrom(rule.Rule, request.ConditionType);
        if (RejectInvalidConditions(request.ConditionType, trees, request.AutoResolveEnabled, renotify) is { } invalid)
            return invalid;
        if (RejectChannelLevels(
                request.Channels?.Select(c => c.FromLevel) ?? rule.Channels.Select(c => c.FromLevel), renotify) is { } badLevel)
            return badLevel;
        var scopeClass = _scopeClassifier.Classify(request.ConditionType, trees.ConditionParams);
        if (await RejectRelayOnlyUrgentLowAsync(
                request.Severity ?? AlertRuleSeverity.Warning,
                _scopeClassifier.AlertsOnLow(scopeClass, request.ConditionType, trees.ConditionParams),
                request.Channels?.Select(c => (c.ChannelType, c.Destination ?? "", c.FromLevel)) ?? rule.Channels.Select(c => (c.ChannelType, c.Destination, c.FromLevel)),
                ct) is { } relayOnly)
            return relayOnly;

        await using var unit = await DbUnitOfWork.OpenAsync(_contextFactory, ct);
        var db = unit.Context;

        if (await ResolveAndValidateChannelsAsync(request.Channels, AlertRuleChannelWriter.InAppRecipientsOf(rule.Channels), db, ct) is { } badChannel)
            return badChannel;

        var leaves = RuleTrees.Leaves(request.ConditionType, trees.ConditionParams);
        if (await RejectInvalidTrackerAgeAsync(new TrackerRepository(unit, _time), leaves, ct) is { } badTracker)
            return badTracker;

        var conditionParamsJson = trees.ConditionParams;

        var sameBody = ConditionTreeEquality.Same(rule.Rule.ConditionParams, conditionParamsJson);
        var sameAutoResolve = ConditionTreeEquality.Same(rule.Rule.AutoResolveParams, trees.AutoResolveParams);
        var onUnknown = request.OnUnknown ?? rule.Rule.OnUnknown;
        var glucoseFreshnessMinutes = request.ClearGlucoseFreshness
            ? null
            : request.GlucoseFreshnessMinutes ?? rule.Rule.GlucoseFreshnessMinutes;
        // A rule shown with a stand-in is not evaluated, so the save that stores a member makes it
        // evaluable whatever it changes.
        var conditionsChanged = rule.Unreadable != AlertRuleUnreadableValues.None
            || rule.IsEnabled != request.IsEnabled
            || rule.Rule.ConditionType != request.ConditionType
            || !sameBody
            || rule.Rule.GlucoseFreshnessMinutes != glucoseFreshnessMinutes
            || !string.Equals(rule.Rule.OnUnknown, onUnknown, StringComparison.Ordinal)
            || rule.Rule.AutoResolveEnabled != request.AutoResolveEnabled
            || !sameAutoResolve;
        var snoozeChanged = !SmartSnoozeConditions.SameConditions(
            SmartSnoozeConditions.StoredConditions(rule.Rule.ClientConfiguration),
            SmartSnoozeConditions.StoredConditions(trees.ClientConfiguration));
        // What a rule tests already is not judged again, so a member can rename it or change its channels.
        if ((rule.Rule.ConditionType != request.ConditionType || !sameBody || snoozeChanged
                || (request.AutoResolveEnabled && !(rule.Rule.AutoResolveEnabled && sameAutoResolve)))
            && RejectUnreadable(
                request.Name, request.ConditionType, trees, request.AutoResolveEnabled, request.Severity) is { } unreadable)
            return unreadable;
        var wasEnabled = rule.IsEnabled;

        var write = new AlertRuleWrite(
            request.Name,
            request.Description,
            request.ConditionType,
            sameBody ? rule.Rule.ConditionParams : conditionParamsJson,
            scopeClass,
            request.Severity ?? AlertRuleSeverity.Warning,
            request.IsEnabled,
            request.SortOrder,
            request.AllowThroughDnd,
            request.AutoResolveEnabled,
            sameAutoResolve ? rule.Rule.AutoResolveParams : trees.AutoResolveParams,
            trees.ClientConfiguration ?? "{}",
            OnUnknown: onUnknown,
            GlucoseFreshnessMinutes: glucoseFreshnessMinutes,
            Supersedes: request.Supersedes,
            Renotify: renotify);
        string? version = null;
        var refused = await unit.CommitJudgedByCommitAsync<ActionResult?>(async token =>
        {
            var (saver, changed) = await LockSaverAsync(unit, token);
            if (changed is not null)
                return changed;

            var rules = new AlertRuleRepository(unit, _time);
            await rules.LockRelationsAsync(token);
            if (request.Version is { } seen)
            {
                if (await rules.ReadRowAsync(id, token) is not { } stored)
                    return NotFound();
                if (AlertRuleVersion.Of(stored) != seen)
                    return this.ProblemWithCode(
                        RuleChangedCode, "The rule was changed after it was read. Read it again.", StatusCodes.Status409Conflict);
            }

            if (await _referenceService.DetectCycleAsync(id, RuleTrees.AlertStateTargets(leaves).ToList(), token))
                return this.BadRequestProblem("Cyclical alert_state reference detected.");
            if (await _referenceService.CheckSupersedesAsync(id, write.Severity, request.Supersedes, token) is { } badSupersedes)
                return this.BadRequestProblem(badSupersedes);
            if (request.IsEnabled
                && await RejectMissingTargetsAsync(id, request.ConditionType, conditionParamsJson, token) is { } missingTarget)
                return missingTarget;
            if (request.IsEnabled
                && await RejectMissingAuxiliaryTargetsAsync(
                    request.AutoResolveEnabled ? trees.AutoResolveParams : null, trees.ClientConfiguration, token) is { } missing)
                return missing;

            if (!await rules.UpdateAsync(id, write, token))
                return NotFound();
            if (request.Channels is not null)
                await rules.ReplaceChannelsAsync(
                    id, await _channels.ToWritesAsync(request.Channels, saver?.SubjectId, saver?.AccessEndsAt, db, token), kept: null, token);

            // A save without its clear would stand: a retried edit changes nothing, so it would not
            // clear the hold.
            if (conditionsChanged)
                await _rearm.SaveAndClearAsync(unit, id, token);
            else if (snoozeChanged)
                await _rearm.SaveAndPruneAsync(unit, id, token);
            else
                await db.SaveChangesAsync(token);
            version = AlertRuleVersion.Of((await rules.ReadRowAsync(id, token))!);
            return null;
        }, standsWithoutCheck: answer => answer is not null, ct);
        if (refused is not null)
            return refused;
        _rearm.Committed();
        if (wasEnabled && !request.IsEnabled)
            await _retirement.CloseDisabledAsync([id], tenantId, CancellationToken.None);

        // Of this save and not of what is read back, which can hold a change the editor does not show.
        var saved = await ReadBackAsync(id, ct);
        saved.Version = version;
        return Ok(saved);
    }

    /// <summary>
    /// Delete an alert rule (cascades to its channels).
    /// </summary>
    [HttpDelete("{id:guid}")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["GetRules", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ReferencingRulesResponse), StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteRule(Guid id, CancellationToken ct)
    {
        await using var unit = await DbUnitOfWork.OpenAsync(_contextFactory, ct);
        return await unit.CommitAsync<ActionResult>(async token =>
        {
            var rules = new AlertRuleRepository(unit, _time);
            await rules.LockRelationsAsync(token);
            var rule = await _alerts.GetRuleAsync(id, token);
            if (rule is null)
                return NotFound();

            // Managed rules are owned by their source feature's configuration (e.g. a tracker
            // notification threshold) — deleting here would only get re-synthesised by the
            // backfill. Delete the source config instead.
            if (rule.ManagedBy is not null)
                return Conflict(new ReferencingRulesResponse([], rule.ManagedBy));

            // Refuse to break the alert_state graph: if any other rule references this one, the
            // caller must update or delete those first. Returning the offending ids lets the FE
            // either link to them or offer a cascade-delete.
            var referencing = await _referenceService.FindReferencingRulesAsync(id, token);
            if (referencing.Count > 0)
                return Conflict(new ReferencingRulesResponse(referencing));

            await _retirement.CloseForDeleteAsync(unit, [id], token);

            if (!await rules.DeleteAsync(id, token))
                return NotFound();
            await unit.Context.SaveChangesAsync(token);
            return NoContent();
        },
        verifySucceeded: async (answer, token) =>
            answer is not NoContentResult || await _alerts.GetRuleAsync(id, token) is null,
        ct: ct);
    }

    /// <summary>
    /// Turn an alert rule on or off. A rule already in the state asked for is not written again. Every
    /// "off" closes the alert the rule has open, so a repeat finishes a close that failed. A rule is not
    /// turned on with channels that <see cref="RelayChannelRequirements.Refuses"/>, or while its body reads
    /// a rule that is gone.
    /// </summary>
    [HttpPut("{id:guid}/enabled")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["GetRules", "GetRule", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(typeof(AlertRuleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<ActionResult<AlertRuleResponse>> SetRuleEnabled(
        Guid id, [FromBody] SetAlertRuleEnabledRequest request, CancellationToken ct) =>
        SetEnabledAsync(id, _ => request.Enabled, ct);

    /// <summary>
    /// Toggle an alert rule enabled/disabled. Deprecated: a repeated call undoes the first, so send the
    /// state with <c>PUT /api/v4/alert-rules/{id}/enabled</c> instead.
    /// </summary>
    [HttpPatch("{id:guid}/toggle")]
    [Obsolete("Use SetRuleEnabled, which says the state to set.")]
    [RequireScope(Scope.AlertsReadWrite)]
    [ProducesResponseType(typeof(AlertRuleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<ActionResult<AlertRuleResponse>> ToggleRule(Guid id, CancellationToken ct) =>
        SetEnabledAsync(id, rule => !rule.IsEnabled, ct);

    /// <summary>
    /// Keep a channel that stops when the access of the member who added it ends: the caller
    /// becomes the member who added it, so it stops when the caller's own access ends, or never
    /// when the caller's access has no end. Only a channel whose destination was typed in can be
    /// kept; a channel that goes to a member sends again once that member has access.
    /// </summary>
    [HttpPost("{ruleId:guid}/channels/{channelId:guid}/keep")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["GetRules", "GetRule", "SetupHub_GetSetupHub"])]
    [ErrorEnvelope]
    [ProducesResponseType(typeof(AlertRuleResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AlertRuleResponse>> KeepChannel(Guid ruleId, Guid channelId, CancellationToken ct)
    {
        var channel = (await _alerts.GetRuleAsync(ruleId, ct))?.Channels.FirstOrDefault(c => c.Id == channelId);
        if (channel is null)
            return NotFound();

        // Judged as the rule editor shows it: a typed WhatsApp number a member has since linked goes
        // to that member, so its typed-in stamps decide nothing and there is nothing to keep.
        var states = await AlertChannelStates.LoadAsync(
            [channel], _tenantAccessor.TenantId, _time.GetUtcNow().UtcDateTime, _members, _contextFactory, _relay, ct);
        if (!states.Of(channel).TypedIn)
            return this.BadRequestProblem(AlertRuleChannelWriter.KeepMemberChannelDetail);

        if (HttpContext?.GetSubjectId() is null)
            return this.BadRequestProblem(KeepWithoutMemberDetail);

        // Under the lock of a save, which would otherwise write the stop it read over the new one.
        await using var unit = await DbUnitOfWork.OpenAsync(_contextFactory, ct);
        var refused = await unit.CommitAsync<ActionResult?>(async token =>
        {
            var (saver, changed) = await LockSaverAsync(unit, token);
            if (changed is not null)
                return changed;

            var rules = new AlertRuleRepository(unit, _time);
            await rules.LockRelationsAsync(token);
            var found = await rules.RestampChannelAsync(ruleId, channelId, saver!.SubjectId, saver.AccessEndsAt, token);
            await unit.Context.SaveChangesAsync(token);
            return found ? null : NotFound();
        }, ct: ct);
        if (refused is not null)
            return refused;

        return Ok(await ReadBackAsync(ruleId, ct));
    }

    private const string KeepWithoutMemberDetail = "Only a member can keep a channel.";

    /// <summary>
    /// Fire a saved rule through its real channel list as a test. Writes a
    /// <c>is_test=true</c> instance + delivery rows so the user can verify their channels
    /// without polluting the active-alerts surface. The answer lists the channels it did not send
    /// because they do not deliver, with their state, by position in the rule's channels in
    /// <c>sortOrder</c> order.
    /// </summary>
    [HttpPost("{id:guid}/test-fire")]
    [LimitPerPerson<AlertTestFireLimiter>]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(typeof(TestFireResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> TestFire(Guid id, CancellationToken ct)
    {
        var tenantId = _tenantAccessor.TenantId;
        var rule = await _alerts.GetRuleAsync(id, ct);
        if (rule is null) return NotFound();

        var fired = await _deliveryService.TestFireAsync(id, rule.Channels, AlertPayloads.Test(rule.Rule.ConditionType, rule.Rule.Name, rule.Rule.Severity, tenantId, _time.GetUtcNow().UtcDateTime), ct);
        return Accepted(new TestFireResponse { NotSent = [.. fired.NotSent] });
    }

    /// <summary>
    /// Test-fire variant for the editor on an unsaved rule. Same provider chain, no
    /// rule lookup — channels and metadata come straight from the request body. The answer lists
    /// the channels it did not send because they do not deliver, with their state.
    /// </summary>
    [HttpPost("test-fire-dry-run")]
    [LimitPerPerson<AlertTestFireLimiter>]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand]
    [ProducesResponseType(typeof(TestFireResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> TestFireDryRun(
        [FromBody] TestFireDryRunRequest request, CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);

        // Held to the same rules as a save: a preview that accepted a destination the editor
        // would refuse to store would report success for a channel that cannot deliver. The
        // request names no rule, so any in-app recipient stored on this site counts as stored.
        var storedRecipients = await _rules.GetInAppDestinationsAsync(ct);
        if (await ResolveAndValidateChannelsAsync(request.Channels, storedRecipients, db, ct) is { } badChannel)
            return badChannel;

        var tenantId = db.TenantId;

        // Synthesise channel snapshots with provisional ids — none of them point to a
        // saved row, but the delivery service treats them as opaque AlertRuleChannelId
        // values which become AlertDeliveryEntity.AlertRuleChannelId=null on persistence
        // (the FK is SetNull). This is fine because dry-run rules don't have saved
        // channels to back-reference.
        // The snapshot's secret is ciphertext everywhere else, so the preview's plaintext is
        // encrypted here rather than the provider learning a second input shape.
        var channels = request.Channels
            .Select((c, i) => new AlertRuleChannelSnapshot(
                Guid.Empty, Guid.Empty, c.ChannelType, c.Destination ?? string.Empty,
                c.DestinationLabel, i, AlertRuleChannelWriter.SerializeMetadata(c.Metadata), _channels.EncryptSecret(c.Secret)))
            .ToList();

        var payload = AlertPayloads.Test(AlertConditionType.Composite, request.Name, request.Severity, tenantId, _time.GetUtcNow().UtcDateTime);

        var notSent = await _deliveryService.TestFireDryRunAsync(channels, payload, ct);
        return Accepted(new TestFireResponse { NotSent = [.. notSent ?? []] });
    }

    #region Helpers

    private async Task<ActionResult<AlertRuleResponse>> SetEnabledAsync(
        Guid id, Func<AlertRuleRecord, bool> target, CancellationToken ct)
    {
        if (await _alerts.GetRuleAsync(id, ct) is not { } rule)
            return NotFound();

        var enabled = target(rule);
        if (enabled && rule.IsEnabled)
            return Ok(await ToResponseAsync(rule, ct));

        if (enabled
            && await RejectRelayOnlyUrgentLowAsync(
                rule.Rule.Severity, _scopeClassifier.AlertsOnLow(rule.Rule), rule.Channels.Select(c => (c.ChannelType, c.Destination, c.FromLevel)), ct) is { } relayOnly)
            return relayOnly;

        await using var unit = await DbUnitOfWork.OpenAsync(_contextFactory, ct);

        var refused = await unit.CommitAsync<ActionResult?>(async token =>
        {
            var rules = new AlertRuleRepository(unit, _time);
            await rules.LockRelationsAsync(token);
            if (enabled
                && await _alerts.GetRuleAsync(id, token) is { IsEnabled: false } off
                && await RejectMissingTargetsAsync(id, off.Rule.ConditionType, off.Rule.ConditionParams, token) is { } missingTarget)
                return missingTarget;
            if (await rules.SetEnabledAsync(id, enabled, token) is not { } wasEnabled)
                return NotFound();

            if (wasEnabled != enabled)
                await _rearm.SaveAndClearAsync(unit, id, token);
            return null;
        }, ct: ct);
        if (refused is not null)
            return refused;
        _rearm.Committed();

        // Also when the rule was off already: the close of the request that turned it off can have failed.
        if (!enabled)
            await _retirement.CloseDisabledAsync([id], unit.Context.TenantId, CancellationToken.None);

        return Ok(await ReadBackAsync(id, ct));
    }

    /// <inheritdoc cref="AlertRuleChannelWriter.ResolveAndValidateAsync"/>
    /// <returns>A 400 problem on the first offender, or null when all are valid.</returns>
    private async Task<ActionResult?> ResolveAndValidateChannelsAsync(
        List<CreateAlertRuleChannelRequest>? channels,
        IReadOnlySet<string> storedRecipients,
        NocturneDbContext db,
        CancellationToken ct) =>
        await _channels.ResolveAndValidateAsync(
            channels, storedRecipients, db, _members, HttpContext?.GetSubjectId(), _time.GetUtcNow().UtcDateTime, ct) is { } message
            ? this.BadRequestProblem(message)
            : null;

    /// <summary>
    /// The member whose channels the unit is about to stamp, with the end of their access read under their lock
    /// (<see cref="MemberCreations.LockMakerAsync(DbUnitOfWork, CredentialMaker, CancellationToken)"/>), which comes
    /// before the relation lock; null when no member writes. Refused once they are a member no longer.
    /// </summary>
    private async Task<(CredentialMaker? Saver, ActionResult? Refused)> LockSaverAsync(DbUnitOfWork unit, CancellationToken ct)
    {
        if (HttpContext?.GetSubjectId() is not { } subjectId)
            return (null, null);

        try
        {
            return (await MemberCreations.LockMakerAsync(
                unit, new CredentialMaker(subjectId, HttpContext.CallerAccessEndsAt(), HttpContext.IsCallerMember()), ct), null);
        }
        catch (MemberAccessChangedException)
        {
            return (null, this.CallerAccessChangedProblem());
        }
    }

    private async Task<AlertRuleResponse> ToResponseAsync(AlertRuleRecord rule, CancellationToken ct) =>
        (await ToResponsesAsync([rule], ct, await _alerts.GetRulesAsync(ct)))[0];

    /// <summary>The response for a rule this request has just committed.</summary>
    private async Task<AlertRuleResponse> ReadBackAsync(Guid ruleId, CancellationToken ct) =>
        await ToResponseAsync(
            await _alerts.GetRuleAsync(ruleId, ct)
                ?? throw new InvalidOperationException($"Alert rule {ruleId} was not found after it was saved."),
            ct);

    /// <summary>
    /// What a save that turns the stored rule on would reject, given every rule of the tenant. A rule
    /// the engine cannot take at all is logged and listed without issues, so one such rule does not
    /// fail the whole list. The result is null then, which tells a rule that could not be checked from
    /// one with no issues.
    /// </summary>
    private IReadOnlyList<RustValidationIssue>? StoredIssues(AlertRuleSnapshot rule, IReadOnlySet<Guid> tenantRuleIds)
    {
        try
        {
            return
            [
                .. _conditionValidator.Validate(
                    rule.ConditionType, rule.ConditionParams, rule.AutoResolveEnabled,
                    rule.AutoResolveParams, rule.ClientConfiguration, rule.Renotify),
                .. RuleReferenceResolver.MissingTargets(rule.Id, rule.ConditionType, rule.ConditionParams, tenantRuleIds),
                .. RuleReferenceResolver.MissingAuxiliaryTargets(
                    rule.AutoResolveEnabled ? rule.AutoResolveParams : null, rule.ClientConfiguration,
                    id => !tenantRuleIds.Contains(id)),
            ];
        }
        catch (RustAlertEngineException ex)
        {
            _logger.LogError(ex, "The alert engine could not check the conditions of alert rule {AlertRuleId}", rule.Id);
            return null;
        }
    }

    /// <summary>
    /// Maps rules to responses. Every caller is told each channel's state, since a rule whose channel
    /// does not send is wrong for whoever reads it. The names of the people behind a channel, whether
    /// its destination was typed in and when it stops are sent only to a caller who may edit the rules.
    /// So is where the channel goes (<see cref="AlertRuleResponses.ChannelFor"/>). A share or a guest
    /// link gets no rules (<see cref="DenyNoAccountViewerAttribute"/>).
    /// </summary>
    private async Task<List<AlertRuleResponse>> ToResponsesAsync(
        IReadOnlyList<AlertRuleRecord> rules, CancellationToken ct,
        IReadOnlyList<AlertRuleRecord>? tenantRules = null)
    {
        var tenantId = _tenantAccessor.TenantId;
        var now = _time.GetUtcNow().UtcDateTime;
        var allRules = tenantRules ?? rules;
        var ruleIds = allRules.Select(r => r.Rule.Id).ToHashSet();
        var issues = allRules.ToDictionary(r => r.Rule.Id, r => StoredIssues(r.Rule, ruleIds));
        var states = await AlertChannelStates.LoadAsync(
            allRules.Concat(rules).SelectMany(r => r.Channels), tenantId, now, _members, _contextFactory, _relay, ct);
        var covering = LowCoverage.CoveringRuleIds(allRules.Select(r => (r, issues[r.Rule.Id])), states, _scopeClassifier);
        var holds = (await _alerts.GetHeldRuleStatesAsync(ct)).ToDictionary(h => h.AlertRuleId, AlertHold.Of);
        var relation = allRules.ToDictionary(r => r.Rule.Id, r => r.Rule.Supersedes ?? []);
        var mayEdit = HttpContext?.HasScope(Scope.AlertsReadWrite) == true;
        var callerId = HttpContext?.GetSubjectId();
        var sameDestination = AlertRuleResponses.SameDestinationIds(allRules.Concat(rules).SelectMany(r => r.Channels));
        var older = await AlertStateWords.NeedOlderAsync(HttpContext, ct);
        var responses = rules
            .Select(r => MapToResponse(older ? InOlderWords(r) : r, issues.TryGetValue(r.Rule.Id, out var found) ? found : StoredIssues(r.Rule, ruleIds), covering, ruleIds, relation,
                c => AlertRuleResponses.ChannelFor(c, mayEdit, callerId, sameDestination)))
            .ToList();
        var holdBacks = await _alerts.GetHoldBacksAsync(ct);
        foreach (var response in responses.Where(r => r.IsEnabled))
        {
            response.Hold = holds.GetValueOrDefault(response.Id);
            response.HeldBackBy = [.. holdBacks[response.Id]];
        }
        if (mayEdit)
        {
            foreach (var (rule, response) in rules.Zip(responses))
                response.Version = AlertRuleVersion.Of(rule);
        }
        foreach (var (rule, response) in rules.Zip(responses).Where(p => p.Second.IsEnabled))
            response.LeftOnRelay = RelayChannelRequirements.LeftOnRelay(rule.Rule.Severity, _scopeClassifier.AlertsOnLow(rule.Rule), rule.Channels, states);

        var usedMutes = await _dndWindows.GetUsedNarrowScopesAsync(ct);
        foreach (var (rule, response) in rules.Zip(responses))
            response.LeftOnByMutes = [.. _scopeClassifier.MutesThatLeaveOn(rule.Rule, usedMutes)];

        var judged = rules.SelectMany(r => r.Channels)
            .Join(responses.SelectMany(r => r.Channels), c => c.Id, r => r.Id, (channel, response) =>
                new JudgedChannel(channel, response, states.Of(channel)))
            .ToList();
        foreach (var channel in judged)
            channel.Response.State = channel.Verdict.State;

        if (mayEdit)
            await AlertChannelDescriptions.DescribeAsync(judged, tenantId, now, _members, _subjects, ct);

        return responses;
    }

    /// <summary>
    /// The members an in-app channel may be sent to, for the rule editor's recipient picker.
    /// </summary>
    [HttpGet("in-app-recipients")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<InAppRecipientResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<InAppRecipientResponse>>> GetInAppRecipients(CancellationToken ct)
    {
        var members = await InAppRecipients.ListAsync(_members, _tenantAccessor.TenantId, _time.GetUtcNow().UtcDateTime, ct);
        return Ok(members
            .Select(m => new InAppRecipientResponse { SubjectId = m.Key, Name = m.Value, CanReceive = true })
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList());
    }

    private static AlertRuleRecord InOlderWords(AlertRuleRecord record) => record with
    {
        Rule = record.Rule with
        {
            ConditionParams = AlertStateWords.OlderBody(record.Rule.ConditionType, record.Rule.ConditionParams),
            AutoResolveParams = AlertStateWords.OlderNodes(record.Rule.AutoResolveParams),
            ClientConfiguration = AlertStateWords.OlderNodes(record.Rule.ClientConfiguration)!,
        },
    };

    private static AlertRuleResponse MapToResponse(
        AlertRuleRecord record,
        IReadOnlyList<RustValidationIssue>? conditionIssues,
        IReadOnlySet<Guid> lowCoveringRuleIds,
        IReadOnlySet<Guid> tenantRuleIds,
        IReadOnlyDictionary<Guid, IReadOnlyList<Guid>> relation,
        Func<AlertRuleChannelSnapshot, AlertRuleChannelResponse> channel) => new()
    {
        CoversLow = lowCoveringRuleIds.Contains(record.Rule.Id),
        IsLastLowCover = lowCoveringRuleIds.Count == 1 && lowCoveringRuleIds.Contains(record.Rule.Id),
        Id = record.Rule.Id,
        Name = record.Rule.Name,
        Description = record.Description,
        ConditionType = record.Rule.ConditionType,
        ConditionParams = AlertRuleResponses.Json(record.Rule.ConditionParams),
        IsEnabled = record.IsEnabled,
        EnabledAt = record.Rule.EnabledAt,
        SortOrder = record.Rule.SortOrder,
        Severity = record.Rule.Severity,
        AllowThroughDnd = record.Rule.AllowThroughDnd,
        ScopeClass = record.Rule.ScopeClass,
        ManagedBy = record.ManagedBy,
        ReviewReasons = [.. record.ShownReviewReasons],
        ConditionIssues = [.. conditionIssues ?? []],
        AutoResolveEnabled = record.Rule.AutoResolveEnabled,
        AutoResolveParams = record.Rule.AutoResolveParams is null
            ? null
            : AlertRuleResponses.Json(record.Rule.AutoResolveParams),
        OnUnknown = record.Rule.OnUnknown,
        GlucoseFreshnessMinutes = record.Rule.GlucoseFreshnessMinutes,
        Renotify = record.Rule.Renotify,
        ClientConfiguration = AlertRuleResponses.Json(record.Rule.ClientConfiguration),
        Channels = record.Channels
            .Select(channel)
            .ToList(),
        Supersedes = [.. (record.Rule.Supersedes ?? []).Where(tenantRuleIds.Contains)],
        CannotSupersede = [.. tenantRuleIds.Where(id =>
            RuleGraph.Reaches([id], record.Rule.Id, next => relation.GetValueOrDefault(next) ?? []))],
        SupersededBySeverities = [.. SupersedesSeverity.AllowedOver(record.Rule.Severity)],
    };

    /// <summary>
    /// Returns a <c>400 BadRequest</c> when the rule contains a <c>tracker_age</c> leaf whose
    /// <c>tracker_definition_id</c> is missing, malformed, or does not exist for this tenant.
    /// Without this the rule saves fine but the engine fails closed on every reading and sweep
    /// pass, a rule that silently never fires. Returns null when the request is acceptable.
    /// </summary>
    private async Task<ObjectResult?> RejectInvalidTrackerAgeAsync(
        ITrackerRepository trackers, IReadOnlyList<ConditionLeaf> leaves, CancellationToken ct)
    {
        var definitionIds = new List<Guid>();
        foreach (var leaf in leaves.Where(leaf => leaf.Kind == AlertConditionType.TrackerAge))
        {
            if (leaf.GuidParam("tracker_definition_id") is not { } definitionId || definitionId == Guid.Empty)
                return this.BadRequestProblem("tracker_age requires a tracker_definition_id.");
            definitionIds.Add(definitionId);
        }

        foreach (var definitionId in definitionIds)
        {
            if (await trackers.GetDefinitionByIdAsync(definitionId, ct) is null)
                return this.BadRequestProblem($"Unknown tracker definition '{definitionId}'.");
        }

        return null;
    }

    /// <summary>
    /// Returns a <c>400</c> when the trees are past <see cref="AlertRuleLimits"/>, and a <c>400</c>
    /// validation problem when a condition tree the rule evaluates has a
    /// problem (docs/alerts/engine-semantics.md §1.4). Each <c>errors</c> key is
    /// <c>{scope}:{path}</c> and each value a reason code, suffixed <c>:{field}</c> when the
    /// problem is on a field; the <c>issues</c> extension carries the same list structured.
    /// </summary>
    private ActionResult? RejectInvalidConditions(
        AlertConditionType type, RequestTrees trees, bool autoResolveEnabled, AlertRenotify? renotify) =>
        (AlertRuleLimits.Refusal(type, trees.ConditionParams, trees.AutoResolveParams)
            ?? AlertRuleLimits.SnoozeRefusal(trees.ClientConfiguration)) is { } tooLarge
            ? this.BadRequestProblem(tooLarge)
            : ConditionProblem(_conditionValidator.Validate(
            type, trees.ConditionParams, autoResolveEnabled, trees.AutoResolveParams, trees.ClientConfiguration, renotify));

    /// <summary>
    /// <see cref="RejectInvalidConditions"/> for a body that names, through <c>alert_state</c>, a rule
    /// the tenant does not have, so a rule turned on with it would never fire. Called under
    /// <see cref="AlertRuleRepository.LockRelationsAsync"/>, which a delete also takes. A rule left off
    /// is not refused: a client that sends the whole rule back can still turn it off.
    /// </summary>
    private async Task<ActionResult?> RejectMissingTargetsAsync(
        Guid? ruleId, AlertConditionType type, string conditionParams, CancellationToken ct) =>
        await _referenceService.FindMissingTargetsAsync(ruleId, type, conditionParams, ct) is { } missing
            ? ConditionProblem(missing)
            : null;

    /// <summary>
    /// <see cref="RejectInvalidConditions"/> for an auto-resolve tree or smart-snooze conditions that name,
    /// through <c>alert_state</c>, a rule the tenant does not have, so they would do nothing. Called under
    /// <see cref="AlertRuleRepository.LockRelationsAsync"/>. A rule left off is not refused, so a client that
    /// sends the whole rule back can still turn it off.
    /// </summary>
    private async Task<ActionResult?> RejectMissingAuxiliaryTargetsAsync(
        string? autoResolveParams, string? clientConfiguration, CancellationToken ct) =>
        await _referenceService.FindMissingAuxiliaryTargetsAsync(autoResolveParams, clientConfiguration, ct) is { } missing
            ? ConditionProblem(missing)
            : null;

    /// <summary>
    /// Refuses conditions over data the caller may not read, and names the first scope that is missing
    /// (<see cref="AlertRuleScopeGuard"/>) under <see cref="ScopeForbiddenResult.ScopesExtension"/>.
    /// </summary>
    private ActionResult? RejectUnreadable(
        string name, AlertConditionType type, RequestTrees trees, bool autoResolveEnabled, AlertRuleSeverity? severity)
    {
        if (AlertRuleScopeGuard.FindMissingScope(
            new ReplayRuleOverride(
                null, name, type, trees.ConditionParams, severity ?? AlertRuleSeverity.Warning, false, autoResolveEnabled,
                trees.AutoResolveParams),
            trees.ClientConfiguration,
            HttpContext.GetGrantedScopes()) is not { } missing)
            return null;

        var refusal = this.ProblemWithCode(
            RuleDataUnreadableCode, "This alert uses data that your access does not include.", StatusCodes.Status403Forbidden);
        ((ProblemDetails)refusal.Value!).Extensions[ScopeForbiddenResult.ScopesExtension] = new[] { missing };
        return refusal;
    }

    /// <summary>
    /// Returns a <c>400</c> when a channel waits for a level the rule's repeats never reach: each
    /// channel's <see cref="CreateAlertRuleChannelRequest.FromLevel"/> is from 0 to the highest level
    /// of <paramref name="renotify"/>'s steps, which is 0 without steps; or when the rule has channels
    /// and none starts at level 0, which the first alert is sent at.
    /// </summary>
    private ObjectResult? RejectChannelLevels(IEnumerable<int>? fromLevels, AlertRenotify? renotify)
    {
        var levels = fromLevels?.ToList() ?? [];
        var highest = renotify?.HighestLevel ?? 0;
        if (levels.Where(l => l < 0 || l > highest).Select(l => (int?)l).FirstOrDefault() is { } level)
            return this.BadRequestProblem($"A channel cannot start at level {level}: the rule's repeats reach level {highest} at most.");
        return levels.Count > 0 && !levels.Contains(0)
            ? this.BadRequestProblem("At least one channel must start at level 0, or the first alert reaches no channel.")
            : null;
    }

    private bool AlertsOnLow(AlertConditionType conditionType, string conditionParams) =>
        _scopeClassifier.AlertsOnLow(_scopeClassifier.Classify(conditionType, conditionParams), conditionType, conditionParams);

    /// <summary>
    /// Refuses an urgent low rule whose channels at its lowest level all send through Nocturne Relay
    /// (<see cref="RelayChannelRequirements"/>).
    /// </summary>
    private async Task<ObjectResult?> RejectRelayOnlyUrgentLowAsync(
        AlertRuleSeverity severity,
        bool alertsOnLow,
        IEnumerable<(ChannelType Type, string Destination, int FromLevel)> channels,
        CancellationToken ct)
    {
        var requirement = RelayChannelRequirements.Of(severity, alertsOnLow);
        if (requirement == RelayChannelRequirement.None)
            return null;
        var health = await _relay.HealthAsync(ct);
        return RelayChannelRequirements.Refuses(requirement, channels, health.IsRelayed)
            ? this.BadRequestProblem(RelayChannelRequirements.NonRelayFirstDetail)
            : null;
    }

    /// <inheritdoc cref="RejectInvalidConditions"/>
    private ActionResult? ConditionProblem(IReadOnlyList<RustValidationIssue> issues)
    {
        if (issues.Count == 0)
            return null;

        var errors = issues
            .GroupBy(i => $"{i.Scope}:{i.Path}")
            .ToDictionary(
                g => g.Key,
                g => g.Select(i => i.Field is null ? i.Reason : $"{i.Reason}:{i.Field}").ToArray());
        return this.BadRequestValidationProblem(
            errors, "The rule's conditions cannot be saved.", new Dictionary<string, object?> { ["issues"] = issues });
    }

    /// <summary>
    /// A request's condition trees serialised as they are stored. A null tree stays null, except the
    /// body, stored as <c>{}</c>.
    /// </summary>
    private sealed record RequestTrees(string ConditionParams, string? AutoResolveParams, string? ClientConfiguration)
    {
        /// <inheritdoc cref="AlertStateWords.Restore"/>
        public RequestTrees RestoredFrom(AlertRuleSnapshot stored, AlertConditionType type)
        {
            var (body, autoResolve, clientConfiguration) =
                AlertStateWords.Restore(stored, type, ConditionParams, AutoResolveParams, ClientConfiguration);
            return new(body, autoResolve, clientConfiguration);
        }

        public static RequestTrees From(object? conditionParams, object? autoResolveParams, object? clientConfiguration) =>
            new(
                conditionParams is not null ? JsonSerializer.Serialize(conditionParams) : "{}",
                autoResolveParams is not null ? JsonSerializer.Serialize(autoResolveParams) : null,
                clientConfiguration is not null ? WithoutPresentation(JsonSerializer.SerializeToElement(clientConfiguration)) : null);

        private static readonly string[] Presentation = ["audio", "visual"];

        /// <summary>
        /// An alert sounds and looks as the alarm profile of its urgency says (<see cref="AlarmProfileSelection"/>),
        /// so a sound or visual setting an older client sends with a rule is dropped rather than stored for nothing
        /// to read.
        /// </summary>
        private static string WithoutPresentation(JsonElement configuration)
        {
            if (configuration.ValueKind != JsonValueKind.Object || !Presentation.Any(name => configuration.TryGetProperty(name, out _)))
                return JsonSerializer.Serialize(configuration);

            var kept = new Dictionary<string, JsonElement>();
            foreach (var property in configuration.EnumerateObject().Where(p => !Presentation.Contains(p.Name)))
                kept[property.Name] = property.Value;
            return JsonSerializer.Serialize(kept);
        }
    }

    #endregion
}

/// <summary>
/// 409 response body returned by <c>DELETE /api/v4/alert-rules/{id}</c>. Either other rules
/// reference the target via <c>alert_state</c> (<see cref="ReferencingRuleIds"/> is non-empty,
/// and the FE can link to them or offer a cascade-delete confirmation), or the rule is owned
/// by a source feature (<see cref="ManagedBy"/> is non-null) and must be deleted there.
/// </summary>
/// <remarks>
/// <see cref="Status"/> and <see cref="Message"/> are carried in the body because the generated
/// client reads both off the thrown value; a body declaring neither is flattened to a 500.
/// One record covers both branches because an operation declares a single schema per status.
/// </remarks>
public record ReferencingRulesResponse(IReadOnlyList<Guid> ReferencingRuleIds, string? ManagedBy = null)
{
    /// <summary>The status this body is returned with.</summary>
    public int Status => StatusCodes.Status409Conflict;

    /// <summary>The reason, worded for the person who asked for the deletion.</summary>
    public string Message =>
        ManagedBy is not null
            ? $"This rule is managed by '{ManagedBy}'. Delete the tracker notification threshold instead."
            : ReferencingRuleIds.Count <= 1
                ? "Another alert rule's condition refers to this one. Update that rule first."
                : $"{ReferencingRuleIds.Count} other alert rules' conditions refer to this one. Update those rules first.";
}

#region DTOs

public class AutoResolveSuggestionRequest
{
    /// <summary>A condition node as a rule stores it: its type, and its payload under that name.</summary>
    public object? Condition { get; set; }
}

public class AutoResolveOverlapRequest
{
    /// <summary>The rule's condition node: its type, and its payload under that name.</summary>
    public object? Condition { get; set; }

    /// <summary>The auto-resolve condition node, in the same shape.</summary>
    public object? AutoResolve { get; set; }
}

public class AutoResolveOverlapResponse
{
    /// <summary>Whether one glucose value can meet both conditions.</summary>
    public bool Overlaps { get; set; }
}

public class ForecastUseRequest
{
    /// <summary>A condition node as a rule stores it: its type, and its payload under that name.</summary>
    public object? Condition { get; set; }
}

public class RelayChannelRequirementRequest
{
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.Threshold;
    public object? ConditionParams { get; set; }
    public AlertRuleSeverity? Severity { get; set; }
}

public class RelayChannelRequirementResponse
{
    public RelayChannelRequirement Requirement { get; set; }
}

public class ForecastUseResponse
{
    /// <summary>How much of the condition needs the forecast; none when it cannot be read.</summary>
    public AlertForecastUse ForecastUse { get; set; }
}

public class AutoResolveSuggestionResponse
{
    /// <summary>The opposite condition node, or null when the condition has none.</summary>
    public object? Condition { get; set; }
}

/// <summary>The accepted values of <see cref="AlertRuleResponse.OnUnknown"/>, <see cref="AlertRuleResponse.GlucoseFreshnessMinutes"/> and <see cref="AlertRuleResponse.Renotify"/>.</summary>
public class AlertRuleSettingOptionsResponse
{
    public List<string> OnUnknownValues { get; set; } = [];
    /// <summary>What a rule created without a choice gets.</summary>
    public string DefaultOnUnknown { get; set; } = AlertRuleOnUnknown.Hold;
    public int DefaultGlucoseFreshnessMinutes { get; set; }
    public int MinGlucoseFreshnessMinutes { get; set; }
    public int MaxGlucoseFreshnessMinutes { get; set; }
    /// <summary>The shortest repeat interval, in minutes.</summary>
    public int MinRenotifyIntervalMinutes { get; set; }
    /// <summary>The longest repeat interval, in minutes.</summary>
    public int MaxRenotifyIntervalMinutes { get; set; }
    /// <summary>The most escalation steps a repeat declares.</summary>
    public int MaxRenotifySteps { get; set; }
    /// <summary>The fewest interval repeats an escalation step can wait for.</summary>
    public int MinRenotifyStepAfter { get; set; }
    /// <summary>The lowest level an escalation step names.</summary>
    public int MinRenotifyLevel { get; set; }
    /// <summary>The highest level an escalation step names.</summary>
    public int MaxRenotifyLevel { get; set; }
}

/// <summary>An <see cref="AlertPreset"/>, with its condition as a JSON object.</summary>
public class AlertPresetResponse
{
    public string Id { get; set; } = string.Empty;
    public AlertPresetGroup Group { get; set; }
    public AlertRuleSeverity Severity { get; set; }
    public bool CanWait { get; set; }
    public AlertConditionType? ConditionType { get; set; }
    public object? ConditionParams { get; set; }
    public bool AutoResolve { get; set; }
    public List<TrackerCategory> TrackerCategories { get; set; } = [];
    public int? TrackerOnlyAgeHours { get; set; }
    public StarterAlertKind? StarterKind { get; set; }
    /// <summary>The presets whose rules a rule made from this one supersedes; creation links them.</summary>
    public List<string> Supersedes { get; set; } = [];
}

public class AlertRuleResponse
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.Threshold;
    public object ConditionParams { get; set; } = new { };
    public bool IsEnabled { get; set; }
    /// <summary>When the rule was last enabled; null when not recorded. Read-only.</summary>
    public DateTime? EnabledAt { get; set; }
    public int SortOrder { get; set; }
    public AlertRuleSeverity Severity { get; set; } = AlertRuleSeverity.Warning;
    /// <summary>When true, this rule still fires while the tenant is in Do not disturb mode.
    /// Critical rules implicitly bypass DND regardless of this flag.</summary>
    public bool AllowThroughDnd { get; set; }
    /// <summary>Low/high classification for scoped Do not disturb (ADR 0004), derived by the
    /// shared engine from the rule's directional leaves. Read-only — computed server-side on
    /// create/update; a scoped <c>lows</c>/<c>highs</c> window silences a rule only when its
    /// class matches.</summary>
    public RuleScopeClass ScopeClass { get; set; } = RuleScopeClass.Undirected;
    /// <summary>Owner tag when this rule is synthesised from another feature's configuration
    /// (e.g. <c>tracker:{definitionId}</c>). Null for user-authored rules. Managed rules
    /// cannot be deleted here — the owning configuration re-syncs their condition, name and
    /// severity; channels and client configuration remain user-editable.</summary>
    public string? ManagedBy { get; set; }
    /// <summary>Every reason a data repair changed or disabled this rule, or Nocturne cannot read it
    /// (<see cref="AlertRuleReviewReasons"/>); empty when there is none. Cleared by the next edit.</summary>
    public List<string> ReviewReasons { get; set; } = [];
    /// <summary>Every problem that keeps one of the rule's stored condition trees from being
    /// evaluated: with one in its body the rule is skipped, in its auto-resolve tree it never
    /// resolves, and in its smart-snooze conditions the snooze clears.</summary>
    public List<RustValidationIssue> ConditionIssues { get; set; } = [];
    /// <summary>True when this rule alerts for low glucose: it is on, evaluates, has a
    /// condition on low glucose, and has a channel that delivers (<see cref="LowCoverage"/>).</summary>
    public bool CoversLow { get; set; }

    /// <summary>
    /// Whether this enabled urgent low rule has no channel off Nocturne Relay that delivers at its
    /// first level, while a channel there uses the relay (<see cref="RelayChannelRequirements.LeftOnRelay"/>).
    /// </summary>
    public bool LeftOnRelay { get; set; }

    /// <summary>
    /// The mutes of only lows or only highs that this tenant has used and that do not silence this rule,
    /// although it has a condition on that side.
    /// </summary>
    public List<DndScope> LeftOnByMutes { get; set; } = [];

    /// <summary>True when this is the only rule that covers low glucose, so turning it off or
    /// deleting it leaves the tenant with no low alert.</summary>
    public bool IsLastLowCover { get; set; }
    /// <summary>Set while the rule is on and waiting for missing data, so it can neither fire nor
    /// clear: since when, and the facts it waits for (docs/alerts/engine-semantics.md §6.4).</summary>
    public AlertHold? Hold { get; set; }
    /// <summary>The alerts that hold this rule back while it is on: its condition would be true if it did
    /// not wait for them (docs/alerts/engine-semantics.md §7.1). Empty when none does.</summary>
    public List<AlertHoldBack> HeldBackBy { get; set; } = [];
    public bool AutoResolveEnabled { get; set; }
    public object? AutoResolveParams { get; set; }
    /// <summary>What an unknown condition means to the rule's alert: <c>hold</c> keeps it as it
    /// is, <c>met</c> reads it as true, <c>not_met</c> as false (<see cref="AlertRuleOnUnknown"/>).</summary>
    public string OnUnknown { get; set; } = AlertRuleOnUnknown.Hold;
    /// <summary>How many minutes old a reading may be before the rule's glucose conditions read it
    /// unknown; null is the engine's default (docs/alerts/engine-semantics.md §3).</summary>
    public int? GlucoseFreshnessMinutes { get; set; }
    /// <summary>How often the open alert is sent again while nobody answers it, and the level each
    /// repeat reaches (docs/alerts/engine-semantics.md §6.5.7); null repeats nothing.</summary>
    public AlertRenotify? Renotify { get; set; }
    public object ClientConfiguration { get; set; } = new { };
    /// <summary>Flat list of delivery channels. Dispatched in parallel when the rule fires.</summary>
    public List<AlertRuleChannelResponse> Channels { get; set; } = [];
    /// <summary>
    /// Changes with everything a save of the rule replaces, its channels included. Send it with an update
    /// (<see cref="UpdateAlertRuleRequest.Version"/>). Only for a caller that may change rules.
    /// </summary>
    public string? Version { get; set; }
    /// <summary>The rules this rule silences while its alert is open (docs/alerts/engine-semantics.md
    /// §6.5.6). An id whose rule was deleted is left out.</summary>
    public List<Guid> Supersedes { get; set; } = [];
    /// <summary>The tenant's rules this rule cannot supersede: itself, and each rule that supersedes it
    /// directly or through other rules, since that would close a cycle.</summary>
    public List<Guid> CannotSupersede { get; set; } = [];
    /// <summary>The severities a rule may have to supersede this one: a rule never supersedes a more
    /// severe rule.</summary>
    public List<AlertRuleSeverity> SupersededBySeverities { get; set; } = [];
}

public class CreateAlertRuleRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.Threshold;
    public object? ConditionParams { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int SortOrder { get; set; }
    public AlertRuleSeverity? Severity { get; set; }
    public bool AllowThroughDnd { get; set; }
    public bool AutoResolveEnabled { get; set; }
    public object? AutoResolveParams { get; set; }
    /// <summary>One of <see cref="AlertRuleOnUnknown"/>; null is <c>hold</c>.</summary>
    public string? OnUnknown { get; set; }
    /// <summary>In <see cref="AlertRuleGlucoseFreshness"/>'s range; null is the engine's default.</summary>
    public int? GlucoseFreshnessMinutes { get; set; }
    /// <summary>The rule's repeat interval and escalation steps, each starting at a higher repeat
    /// count and level; null repeats nothing. The engine checks it against
    /// <see cref="AlertRuleSettingOptionsResponse"/> (docs/alerts/engine-semantics.md §6.5.7).</summary>
    public AlertRenotify? Renotify { get; set; }
    public object? ClientConfiguration { get; set; }
    public List<CreateAlertRuleChannelRequest>? Channels { get; set; }
    /// <summary>The rules this rule silences while its alert is open; each another rule of the
    /// tenant (docs/alerts/engine-semantics.md §6.5.6).</summary>
    public List<Guid>? Supersedes { get; set; }
    /// <summary>The <see cref="AlertPreset.Id"/> the rule is made from, so that it is linked with
    /// the rules of the presets it supersedes or is superseded by.</summary>
    public string? Preset { get; set; }
}

public class SetAlertRuleEnabledRequest
{
    /// <summary>Whether the rule is on. Required, so that a body without it turns nothing off.</summary>
    [Required]
    [JsonRequired]
    public bool Enabled { get; set; }
}

public class UpdateAlertRuleRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.Threshold;
    public object? ConditionParams { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int SortOrder { get; set; }
    public AlertRuleSeverity? Severity { get; set; }
    public bool AllowThroughDnd { get; set; }
    public bool AutoResolveEnabled { get; set; }
    public object? AutoResolveParams { get; set; }
    /// <summary>One of <see cref="AlertRuleOnUnknown"/>; null keeps the stored value.</summary>
    public string? OnUnknown { get; set; }
    /// <summary>
    /// In <see cref="AlertRuleGlucoseFreshness"/>'s range; null keeps the stored value, so a client
    /// that does not know the bound leaves it as it is. <see cref="ClearGlucoseFreshness"/> clears it.
    /// </summary>
    public int? GlucoseFreshnessMinutes { get; set; }
    /// <summary>Returns the rule to the engine's default bound; not with <see cref="GlucoseFreshnessMinutes"/>.</summary>
    public bool ClearGlucoseFreshness { get; set; }
    /// <summary>As <see cref="CreateAlertRuleRequest.Renotify"/>; null keeps the stored policy.
    /// <see cref="ClearRenotify"/> clears it.</summary>
    public AlertRenotify? Renotify { get; set; }
    /// <summary>Stops the rule's repeats; not with <see cref="Renotify"/>.</summary>
    public bool ClearRenotify { get; set; }
    public object? ClientConfiguration { get; set; }
    public List<CreateAlertRuleChannelRequest>? Channels { get; set; }
    /// <summary>The rules this rule silences while its alert is open; null keeps the stored
    /// relation. Each is another rule of the tenant, and none may supersede this rule, directly or
    /// through other rules (docs/alerts/engine-semantics.md §6.5.6).</summary>
    public List<Guid>? Supersedes { get; set; }
    /// <summary>
    /// The <see cref="AlertRuleResponse.Version"/> of the rule this request was made from. A rule that was changed since
    /// is refused with 409, as the request would undo that change. Without it, the request replaces the rule as it is.
    /// </summary>
    public string? Version { get; set; }
}

/// <summary>
/// Request body for the dry-run test fire endpoint. Mirrors the editor's in-memory rule
/// shape — only the fields needed to render a notification.
/// </summary>
public record TestFireDryRunRequest(
    string Name,
    AlertRuleSeverity Severity,
    List<CreateAlertRuleChannelRequest> Channels);

/// <summary>What a test fire found.</summary>
public class TestFireResponse
{
    /// <summary>The channels that were not sent because they do not deliver.</summary>
    public List<AlertChannelNotSent> NotSent { get; set; } = [];
}

#endregion
