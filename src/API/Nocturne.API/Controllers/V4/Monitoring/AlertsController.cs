using Nocturne.API.Models.Relay;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Relay;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Controllers.V4.Monitoring;

/// <summary>
/// Active alerts, alert history, and acknowledgement of alerts. Snooze an alert, record delivery
/// outcomes, and list deliveries waiting to be sent.
/// </summary>
/// <remarks>
/// <para>
/// Acknowledging, snoozing and recording a delivery outcome all silence or close an excursion, so
/// every write action here requires <see cref="Scope.AlertsReadWrite"/>, as does
/// <see cref="GetPendingDeliveries"/>, which returns other recipients' destinations and payloads
/// to the delivery adapters; a guest-link session, which may hold <c>alerts.read</c>, reaches none
/// of them. <see cref="AcknowledgeExcursion"/> additionally accepts
/// <see cref="Scope.DeviceNotify"/>, because for a caller without <c>alerts.readwrite</c> it mutes
/// the excursion for that caller alone. See the note on that action.
/// </para>
/// <para>
/// The one alert controller without a class <c>[Authorize]</c>: a public share link is an
/// unauthenticated principal that may hold <c>alerts.read</c> to show the alarm that is firing and
/// record that it saw it, and <c>[Authorize]</c> would answer it 401. The actions a share never
/// reaches carry <c>[Authorize]</c> themselves, so they keep the authenticated default policy rather
/// than the permission-trie fallback. The other alert controllers keep <c>[Authorize]</c> and
/// <see cref="DenyNoAccountViewerAttribute"/>: they serve configuration.
/// </para>
/// </remarks>
/// <seealso cref="IAlertAcknowledgementService"/>
/// <seealso cref="IAlertDeliveryService"/>
[ApiController]
[Tags("Monitoring")]
[Route("api/v4/alerts")]
public class AlertsController : ControllerBase
{
    private readonly INocturneDbContextFactory _contextFactory;
    private readonly IAlertAcknowledgementService _acknowledgementService;
    private readonly IAlertDeliveryService _deliveryService;
    private readonly IAlertSnoozeService _snoozeService;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly ILogger<AlertsController> _logger;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of <see cref="AlertsController"/>.
    /// </summary>
    public AlertsController(
        INocturneDbContextFactory contextFactory,
        IAlertAcknowledgementService acknowledgementService,
        IAlertDeliveryService deliveryService,
        IAlertSnoozeService snoozeService,
        ITenantAccessor tenantAccessor,
        ILogger<AlertsController> logger,
        TimeProvider time)
    {
        _contextFactory = contextFactory;
        _acknowledgementService = acknowledgementService;
        _deliveryService = deliveryService;
        _snoozeService = snoozeService;
        _tenantAccessor = tenantAccessor;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// List active (unresolved) excursions for the current tenant.
    /// </summary>
    [HttpGet("active")]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<ActiveExcursionResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<ActiveExcursionResponse>>> GetActiveAlerts(CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);

        var excursions = await db.AlertExcursions
            .AsNoTracking()
            .Include(e => e.AlertRule)
            .Include(e => e.Instances)
            .OfCondition(includeTest: true)
            .Where(e => e.EndedAt == null)
            .OrderByDescending(e => e.StartedAt)
            .ToListAsync(ct);

        var subjectId = HttpContext.GetSubjectId();
        var mutesOfCaller = subjectId is { } id
            ? await db.AlertExcursionMutes
                .AsNoTracking()
                .Where(m => m.SubjectId == id)
                .ToDictionaryAsync(m => m.AlertExcursionId, ct)
            : [];

        var caller = HttpContext.GetAlertAcknowledgementAuthority();
        var acknowledgesForEveryone = excursions.Count > 0
            && await _acknowledgementService.AcknowledgesForEveryoneAsync(_tenantAccessor.TenantId, caller, ct);

        var ruleIds = excursions.Select(e => e.AlertRuleId).ToList();
        var holds = await db.AlertTrackerState
            .AsNoTracking()
            .Where(s => ruleIds.Contains(s.AlertRuleId) && s.HeldSince != null)
            .Select(s => new Core.Models.HeldRuleState(s.AlertRuleId, s.HeldSince!.Value, s.UpdatedAt, s.HeldFacts, s.State))
            .ToDictionaryAsync(s => s.AlertRuleId, AlertHold.Of, ct);

        var namesAcknowledger = NamesMembers();
        var scopes = HttpContext.GetGrantedScopes();
        var receipts = await AlertReceiptService.ReadAsync(
            db, excursions.Select(e => e.Id).ToList(), ReceiptsVisibleOnlyFor(), ct);
        var now = _time.GetUtcNow().UtcDateTime;
        var result = excursions.Select(e => new ActiveExcursionResponse
        {
            Hold = holds.GetValueOrDefault(e.AlertRuleId),
            Id = e.Id,
            AlertRuleId = e.AlertRuleId,
            RuleName = e.AlertRule?.Name ?? string.Empty,
            ConditionType = AlertRuleMapper.Readable(e.AlertRule?.ConditionType ?? AlertConditionType.Threshold),
            Severity = AlertRuleMapper.Readable(e.AlertRule?.Severity ?? AlertRuleSeverity.Warning),
            StartedAt = e.StartedAt,
            AcknowledgedAt = e.AcknowledgedAt,
            AcknowledgedBy = namesAcknowledger ? e.AcknowledgedBy : null,
            AcknowledgedApp = namesAcknowledger ? e.AcknowledgedApp : null,
            AcknowledgementGivenAt = namesAcknowledger ? e.AcknowledgementGivenAt : null,
            MutedByCaller = mutesOfCaller.ContainsKey(e.Id),
            MutedAt = mutesOfCaller.GetValueOrDefault(e.Id)?.CreatedAt,
            MutedApp = mutesOfCaller.GetValueOrDefault(e.Id)?.App,
            MuteGivenAt = mutesOfCaller.GetValueOrDefault(e.Id)?.GivenAt,
            AcknowledgesForEveryone = acknowledgesForEveryone,
            MetBy = AlertMetByReadScopeGuard.Redact(
                AlertMetPoints.Read(e.Instances.Where(i => i.MetBy != null).MinBy(i => i.TriggeredAt)?.MetBy), scopes),
            Receipts = AlertReceiptResponse.From(receipts[e.Id]),
            HysteresisStartedAt = e.HysteresisStartedAt,
            SnoozedUntil = e.Instances
                .Where(i => i.ResolvedAt == null)
                .Select(i => AlertSnooze.ActiveUntil(i.SnoozedUntil, now))
                .Max(),
            SilencedAt = e.SilencedAt,
            ActiveInstances = e.Instances
                .Where(i => i.ResolvedAt == null)
                .Select(i => new ActiveInstanceResponse
                {
                    Id = i.Id,
                    Status = i.Status,
                    TriggeredAt = i.TriggeredAt,
                    SuppressionReason = i.SuppressionReason,
                    SnoozedUntil = AlertSnooze.ActiveUntil(i.SnoozedUntil, now),
                    SnoozeCount = i.SnoozeCount,
                })
                .ToList(),
        }).ToList();

        return Ok(result);
    }

    /// <summary>
    /// Get paginated history of resolved excursions. Test fires are excluded
    /// by default; pass <paramref name="includeTest"/> = true to include them. An oversized
    /// <c>pageSize</c> or <c>page</c> is clamped to the largest allowed value rather than rejected.
    /// With <paramref name="from"/> or <paramref name="to"/>, only the excursions that started at or after
    /// the one and before the other, which the counts and the pages then cover.
    /// </summary>
    /// <remarks>
    /// <paramref name="pageSize"/> is capped at <see cref="V4ReadLimits.MaxOrdinalPageSize"/> and
    /// <paramref name="page"/> at the page that reaches the last record within
    /// <see cref="V4ReadLimits.MaxPageSize"/>; both are clamped rather than rejected.
    /// </remarks>
    [HttpGet("history")]
    [DenyNoAccountViewer]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(AlertHistoryResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AlertHistoryResponse>> GetAlertHistory(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] Guid? alertRuleId = null,
        [FromQuery] bool includeTest = false,
        [FromQuery] DateTimeOffset? from = null,
        [FromQuery] DateTimeOffset? to = null,
        CancellationToken ct = default)
    {
        pageSize = V4ReadLimits.ClampPageSize(pageSize);
        page = V4ReadLimits.ClampPageNumber(page, pageSize);

        await using var db = await _contextFactory.CreateAsync(ct);

        // EndedAt <= now: history is completed excursions only. device_action test fires carry
        // a short future EndedAt (AlertDeliveryService.TestFireAsync) so they read as live in
        // the active-intents snapshot; they join history once that window lapses.
        var now = _time.GetUtcNow().UtcDateTime;
        var started = db.AlertExcursions
            .AsNoTracking()
            .Include(e => e.AlertRule)
            .OfCondition(includeTest);

        if (alertRuleId.HasValue)
            started = started.Where(e => e.AlertRuleId == alertRuleId.Value);
        if (from is { } start)
            started = started.Where(e => e.StartedAt >= start.UtcDateTime);
        if (to is { } end)
            started = started.Where(e => e.StartedAt < end.UtcDateTime);

        var startedCount = await started.CountAsync(ct);
        var query = started.Where(e => e.EndedAt != null && e.EndedAt <= now);

        var ordered = query.OrderByDescending(e => e.EndedAt);

        var totalCount = await ordered.CountAsync(ct);

        var items = await ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(e => new
            {
                e.Id,
                e.AlertRuleId,
                RuleName = e.AlertRule != null ? e.AlertRule.Name : string.Empty,
                ConditionType = e.AlertRule != null ? e.AlertRule.ConditionType : AlertConditionType.Threshold,
                Severity = e.AlertRule != null ? e.AlertRule.Severity : AlertRuleSeverity.Warning,
                e.StartedAt,
                EndedAt = e.EndedAt!.Value,
                e.AcknowledgedAt,
                e.AcknowledgedBy,
                e.AcknowledgedApp,
                e.AcknowledgementGivenAt,
                IsTest = e.Instances.Any(i => i.IsTest) && !e.Instances.Any(i => !i.IsTest),
                ResolutionReason = e.Instances
                    .Where(i => i.ResolutionReason != null)
                    .OrderBy(i => i.TriggeredAt)
                    .Select(i => i.ResolutionReason)
                    .FirstOrDefault(),
                MetBy = e.Instances
                    .Where(i => i.MetBy != null)
                    .OrderBy(i => i.TriggeredAt)
                    .Select(i => i.MetBy)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct);

        var namesAcknowledger = NamesMembers();
        var scopes = HttpContext.GetGrantedScopes();
        var excursionIds = items.Select(e => e.Id).ToList();
        var receipts = await AlertReceiptService.ReadAsync(db, excursionIds, onlyFor: null, ct);
        var timelines = await AlertTimeline.ReadAsync(db, excursionIds, receipts, ct);
        var fallbacks = await RelayFallbacksAsync(db, excursionIds, ct);
        var result = new AlertHistoryResponse
        {
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
            StartedCount = startedCount,
            TotalPages = (int)Math.Ceiling((double)totalCount / pageSize),
            Items = items.Select(e => new HistoryExcursionResponse
            {
                Id = e.Id,
                AlertRuleId = e.AlertRuleId,
                RuleName = e.RuleName,
                ConditionType = AlertRuleMapper.Readable(e.ConditionType),
                Severity = AlertRuleMapper.Readable(e.Severity),
                StartedAt = e.StartedAt,
                EndedAt = e.EndedAt,
                AcknowledgedAt = e.AcknowledgedAt,
                AcknowledgedBy = namesAcknowledger ? e.AcknowledgedBy : null,
                AcknowledgedApp = namesAcknowledger ? e.AcknowledgedApp : null,
                AcknowledgementGivenAt = namesAcknowledger ? e.AcknowledgementGivenAt : null,
                IsTest = e.IsTest,
                ResolutionReason = e.ResolutionReason,
                MetBy = AlertMetByReadScopeGuard.Redact(AlertMetPoints.Read(e.MetBy), scopes),
                Receipts = AlertReceiptResponse.From(receipts[e.Id]),
                Timeline = AlertTimelineEntryResponse.From(timelines[e.Id]),
                Fallbacks = fallbacks[e.Id].ToList(),
            }).ToList(),
        };

        return Ok(result);
    }

    /// <summary>
    /// The periods in which another alert held a rule back (docs/alerts/engine-semantics.md §7.1), the newest
    /// first, with those that still last. Paged as <see cref="GetAlertHistory"/> is.
    /// </summary>
    [HttpGet("hold-backs")]
    [DenyNoAccountViewer]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(AlertHoldBackHistoryResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<AlertHoldBackHistoryResponse>> GetHoldBacks(
        [FromServices] IAlertRepository alerts,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] Guid? alertRuleId = null,
        CancellationToken ct = default)
    {
        pageSize = V4ReadLimits.ClampPageSize(pageSize);
        page = V4ReadLimits.ClampPageNumber(page, pageSize);

        var (items, totalCount) = await alerts.GetHoldBackPeriodsAsync(alertRuleId, (page - 1) * pageSize, pageSize, ct);

        return Ok(new AlertHoldBackHistoryResponse
        {
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount,
            TotalPages = (int)Math.Ceiling((double)totalCount / pageSize),
            Items = items.Select(h => new AlertHoldBackResponse
            {
                Id = h.Id,
                AlertRuleId = h.AlertRuleId,
                RuleName = h.RuleName,
                HeldBackById = h.HeldBackById,
                HeldBackByName = h.HeldBackByName,
                StartedAt = h.StartedAt,
                EndedAt = h.EndedAt,
            }).ToList(),
        });
    }

    /// <summary>
    /// The sends of each excursion that went to a fallback channel because a channel on Nocturne
    /// Relay did not deliver, oldest first. Channel types only: a destination is not read here.
    /// </summary>
    private static async Task<ILookup<Guid, AlertFallbackResponse>> RelayFallbacksAsync(
        NocturneDbContext db, IReadOnlyCollection<Guid> excursionIds, CancellationToken ct)
    {
        if (excursionIds.Count == 0)
            return Array.Empty<(Guid, AlertFallbackResponse)>().ToLookup(x => x.Item1, x => x.Item2);

        var rows = await db.AlertDeliveries
            .AsNoTracking()
            .Where(d => d.FallbackForDeliveryId != null && excursionIds.Contains(d.AlertInstance!.AlertExcursionId))
            .OrderBy(d => d.CreatedAt)
            .ThenBy(d => d.Id)
            .Select(d => new
            {
                d.AlertInstance!.AlertExcursionId,
                Response = new AlertFallbackResponse
                {
                    At = d.CreatedAt,
                    ChannelType = d.ChannelType,
                    Status = d.Status,
                    Reason = RelayFallbackReasons.Read(d.FallbackReason),
                    FromChannelType = db.AlertDeliveries
                        .Where(f => f.Id == d.FallbackForDeliveryId)
                        .Select(f => (ChannelType?)f.ChannelType)
                        .FirstOrDefault(),
                },
            })
            .ToListAsync(ct);
        return rows.ToLookup(r => r.AlertExcursionId, r => r.Response);
    }

    /// <summary>
    /// Whether the caller may see which member acknowledged an alert. A share or a guest link may see
    /// that an alert was acknowledged, not by whom.
    /// </summary>
    private bool NamesMembers() => !DenyNoAccountViewerAttribute.Refuses(HttpContext);

    /// <summary>
    /// The actor whose receipts alone the caller may see: a share or guest link sees its own and no
    /// one else's, a member sees all of them (null).
    /// </summary>
    private AlertActor? ReceiptsVisibleOnlyFor() =>
        NamesMembers()
            ? null
            : AlertRequestActor.Of(HttpContext) ?? new AlertActor(AlertActorKind.PublicLink, Guid.Empty);

    /// <summary>
    /// Record that the caller saw an alarm that is firing. It changes nothing about the alert: it
    /// is not an acknowledgement and mutes nothing, for the caller or anyone else, and recording it
    /// again keeps the first. Members with an account see who recorded one, and when. It is the one
    /// write a public share link may make, when the link shares alerts; who recorded it comes from
    /// the credential, not the request.
    /// </summary>
    /// <remarks>
    /// The one write a public share link may make. <see cref="RequireScopeAttribute"/> admits an
    /// unauthenticated caller to a read requirement, and the share principal holds
    /// <see cref="Scope.AlertsRead"/> only when its owner shared alerts. Who recorded it comes from
    /// the credential (<see cref="AlertRequestActor.Of"/>), never from the request.
    /// </remarks>
    [HttpPost("excursions/{excursionId:guid}/seen")]
    [RequireScope(Scope.AlertsRead)]
    [EnableRateLimiting(ServiceRegistrationExtensions.NoAccountAlertsRateLimitPolicy)]
    [RemoteCommand(Invalidates = ["GetActiveAlerts"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> MarkSeen(
        Guid excursionId, [FromServices] AlertReceiptService receipts, CancellationToken ct)
    {
        if (AlertRequestActor.Of(HttpContext) is not { } actor)
            return Forbid();

        return await receipts.RecordAsync(excursionId, actor, ct) ? NoContent() : NotFound();
    }

    /// <summary>
    /// Acknowledge every open alert for everyone, which stops its escalation. With <c>givenAt</c>, an alert
    /// that opened after that time is left open, because nobody has answered it. So is an alert whose earlier
    /// acknowledgement or mute a long gap in the data ended after that time.
    /// </summary>
    [HttpPost("acknowledge")]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["GetActiveAlerts"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult> Acknowledge(
        [FromBody] AcknowledgeRequest request,
        [FromServices] AlertReceiptService receipts, CancellationToken ct)
    {
        var answered = await _acknowledgementService.AcknowledgeAllAsync(
            _tenantAccessor.TenantId,
            User.ResolveAcknowledger(request.AcknowledgedBy),
            ct,
            request.Origin());

        // As for one excursion: acknowledging an alarm is also seeing it.
        if (AlertRequestActor.Of(HttpContext) is { Kind: AlertActorKind.Member } member)
        {
            foreach (var excursionId in answered)
                await receipts.RecordAsync(excursionId, member, ct);
        }

        return NoContent();
    }

    /// <summary>
    /// Acknowledge a single alert excursion. A caller with <c>alerts.readwrite</c> acknowledges it
    /// for everyone; anyone else mutes it for themselves. The response says which applied, or that a
    /// <c>givenAt</c> from before a long gap in the data left the alert open.
    /// Returns 404 when the excursion does not exist for the current tenant. Also accepts
    /// <c>device.notify</c>, which a registered client device and every member holding a permission
    /// has, but not a guest link.
    /// </summary>
    /// <remarks>
    /// Accepts <see cref="Scope.DeviceNotify"/> as well as <see cref="Scope.AlertsReadWrite"/>:
    /// this is the endpoint behind the action on a device toast, and a registered client device's
    /// grant carries the device capability scopes rather than the alert data scope. Every member
    /// holding a permission reaches it (see <see cref="Scope.MemberPersonalScopes"/>); what the
    /// call does is decided by <see cref="IAlertAcknowledgementService.AcknowledgeExcursionAsync"/>.
    /// A guest link reaches neither scope, its grant being capped at
    /// <see cref="Scope.AllowedGuestScopes"/>.
    /// </remarks>
    [HttpPost("excursions/{excursionId:guid}/acknowledge")]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite, Scope.DeviceNotify)]
    [RemoteCommand(Invalidates = ["GetActiveAlerts"])]
    [ProducesResponseType(typeof(AcknowledgeExcursionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<AcknowledgeExcursionResponse>> AcknowledgeExcursion(
        Guid excursionId, [FromBody] AcknowledgeRequest request,
        [FromServices] AlertReceiptService receipts, CancellationToken ct)
    {
        var tenantId = _tenantAccessor.TenantId;

        // The acknowledgement service silently no-ops on an unknown excursion, so
        // resolve existence here (tenant-scoped context — another tenant's
        // excursion is invisible and yields 404).
        await using var db = await _contextFactory.CreateAsync(ct);
        var exists = await db.AlertExcursions
            .AsNoTracking()
            .OfCondition(includeTest: true)
            .AnyAsync(e => e.Id == excursionId, ct);

        if (!exists)
            return NotFound();

        var outcome = await _acknowledgementService.AcknowledgeExcursionAsync(
            tenantId,
            excursionId,
            User.ResolveAcknowledger(request.AcknowledgedBy),
            HttpContext.GetAlertAcknowledgementAuthority(),
            broadcast: true,
            ct,
            request.Origin());

        // Acknowledging is also seeing it, so the receipts list everyone who did either. An answer from before
        // the alert was sent again did not see that send.
        if (outcome != AlertAcknowledgementOutcome.SentAgain
            && AlertRequestActor.Of(HttpContext) is { Kind: AlertActorKind.Member } member)
            await receipts.RecordAsync(excursionId, member, ct);

        return Ok(new AcknowledgeExcursionResponse { Outcome = outcome });
    }

    /// <summary>
    /// Snooze an alert instance: no notification is sent for it, on any channel, until
    /// <see cref="SnoozeRequest.Minutes"/> from now. The alert stays active and unacknowledged,
    /// and re-notifies when the snooze lapses if it is still firing. Snoozing again replaces the
    /// window. Returns 409 when the instance is already resolved or has used the rule's
    /// <c>snooze.maxCount</c> (docs/alerts/engine-semantics.md §6.5), a count
    /// shared with the sweep's smart-snooze extensions. Also accepts <c>alerts.acknowledge</c>, which
    /// a Nightscout token holding <c>notifications:*:ack</c> carries.
    /// </summary>
    /// <remarks>
    /// Accepts <see cref="Scope.AlertsAcknowledge"/> as well as <see cref="Scope.AlertsReadWrite"/>:
    /// a snooze silences the alert for everyone and changes nothing else, which is all a Nightscout
    /// token holding <c>notifications:*:ack</c> may do.
    /// </remarks>
    /// <seealso cref="AlertSnooze"/>
    [HttpPost("instances/{instanceId:guid}/snooze")]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite, Scope.AlertsAcknowledge)]
    [RemoteCommand(Invalidates = ["GetActiveAlerts"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> SnoozeInstance(
        Guid instanceId, [FromBody] SnoozeRequest request, CancellationToken ct)
    {
        var outcome = await _snoozeService.SnoozeAsync(instanceId, request.Minutes, ct);

        return outcome.Result switch
        {
            SnoozeResult.Snoozed => NoContent(),
            SnoozeResult.NotFound => NotFound(),
            SnoozeResult.NotActive => Problem(detail: "Alert is no longer active", statusCode: 409, title: "Conflict"),
            _ => Problem(detail: "Maximum snooze count reached", statusCode: 409, title: "Conflict"),
        };
    }

    /// <inheritdoc cref="IAlertDeliveryService.MarkDeliveredAsync"/>
    [HttpPost("deliveries/{deliveryId:guid}/delivered")]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult> MarkDelivered(
        Guid deliveryId, [FromBody] MarkDeliveredRequest request, [FromServices] IRelayDiscordNotice relayDiscord, CancellationToken ct)
    {
        await _deliveryService.MarkDeliveredAsync(
            deliveryId, request.PlatformMessageId, request.PlatformThreadId, ct);
        await relayDiscord.ClearAsync(deliveryId, ct);
        return NoContent();
    }

    /// <inheritdoc cref="IAlertDeliveryService.MarkFailedAsync"/>
    [HttpPost("deliveries/{deliveryId:guid}/failed")]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<ActionResult> MarkFailed(
        Guid deliveryId, [FromBody] MarkFailedRequest request, [FromServices] IRelayDiscordNotice relayDiscord, CancellationToken ct)
    {
        if (request.PlatformMessageId is { Length: > 0 } messageId)
            await _deliveryService.MarkSentMessageFailedAsync(deliveryId, messageId, request.Error, ct);
        else if (request.RelayFault)
            await _deliveryService.MarkRelayFailedAsync(deliveryId, request.Error, ct);
        else
            await _deliveryService.MarkFailedAsync(deliveryId, request.Error, ct);
        if (request.RelayError == RelayProtocol.ChatErrors.NotLinked)
            await relayDiscord.RaiseAsync(deliveryId, ct);
        return NoContent();
    }

    /// <summary>
    /// Get pending deliveries for the specified channel types.
    /// Used by bot/adapter services to poll for work.
    /// </summary>
    [HttpGet("deliveries/pending")]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite)]
    [ProducesResponseType(typeof(List<PendingDeliveryResponse>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<PendingDeliveryResponse>>> GetPendingDeliveries(
        [FromQuery] ChannelType[] channelType, CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);

        var query = db.AlertDeliveries
            .AsNoTracking()
            .Where(d => d.Status == "pending");

        if (channelType.Length > 0)
            query = query.Where(d => channelType.Contains(d.ChannelType));

        var deliveries = await query
            .OrderBy(d => d.CreatedAt)
            .Select(d => new PendingDeliveryResponse
            {
                Id = d.Id,
                AlertInstanceId = d.AlertInstanceId,
                ChannelType = d.ChannelType,
                Destination = d.Destination,
                Payload = d.Payload,
                CreatedAt = d.CreatedAt,
                RetryCount = d.RetryCount,
            })
            .ToListAsync(ct);

        return Ok(deliveries);
    }

    /// <summary>
    /// The payload a delivery was dispatched with, for a delivery adapter that sends the alert again
    /// in another form after the platform refused the first, such as a WhatsApp template outside the
    /// customer service window. The adapter keeps only the delivery's id, so the payload, which holds
    /// health data, is read here rather than kept in the adapter's own state.
    /// </summary>
    [HttpGet("deliveries/{id:guid}/payload")]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite)]
    [ProducesResponseType(typeof(Nocturne.Core.Models.AlertPayload), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Nocturne.Core.Models.AlertPayload>> GetDeliveryPayload(Guid id, CancellationToken ct)
    {
        await using var db = await _contextFactory.CreateAsync(ct);
        var json = await db.AlertDeliveries
            .AsNoTracking()
            .Where(d => d.Id == id)
            .Select(d => d.Payload)
            .FirstOrDefaultAsync(ct);
        var payload = json is null ? null : JsonSerializer.Deserialize<Nocturne.Core.Models.AlertPayload>(json);
        return payload is null ? NotFound() : Ok(payload);
    }
}

#region DTOs

public class ActiveExcursionResponse
{
    public Guid Id { get; set; }
    public Guid AlertRuleId { get; set; }
    public string RuleName { get; set; } = string.Empty;
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.Threshold;
    public AlertRuleSeverity Severity { get; set; } = AlertRuleSeverity.Warning;
    public DateTime StartedAt { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public string? AcknowledgedBy { get; set; }

    /// <summary>The app that sent the acknowledgement. Null when it did not name itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcknowledgedApp { get; set; }

    /// <summary>
    /// When the person gave the acknowledgement. <see cref="AcknowledgedAt"/> is when the server received
    /// it, which is later when it was given offline. Null when the client did not say, or said a time in
    /// the future or before the alert opened.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? AcknowledgementGivenAt { get; set; }

    /// <summary>
    /// True when the caller muted this excursion for themselves. It is still unacknowledged for
    /// everyone else.
    /// </summary>
    public bool MutedByCaller { get; set; }

    /// <summary>When the server received the caller's mute. Null when the caller did not mute it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? MutedAt { get; set; }

    /// <summary>The app that sent the caller's mute. Null when it did not name itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MutedApp { get; set; }

    /// <summary>
    /// When the caller gave the mute, which is before <see cref="MutedAt"/> when it was given offline. Null
    /// under the same conditions as <see cref="AcknowledgementGivenAt"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? MuteGivenAt { get; set; }

    /// <summary>
    /// Whether the caller's acknowledgement acknowledges it for everyone rather than muting it for the
    /// caller (<see cref="IAlertAcknowledgementService.AcknowledgesForEveryoneAsync"/>). False for a share
    /// or guest link, which has no subject to mute for and cannot acknowledge.
    /// </summary>
    public bool AcknowledgesForEveryone { get; set; }

    public DateTime? HysteresisStartedAt { get; set; }

    /// <summary>
    /// Set while the rule waits for missing data, so this alert is held open: since when, and the
    /// facts it waits for. After 24 hours of it the alert closes (docs/alerts/engine-semantics.md §6.4).
    /// </summary>
    public AlertHold? Hold { get; set; }

    /// <summary>
    /// Latest <see cref="ActiveInstanceResponse.SnoozedUntil"/> among the active instances; null
    /// when none is snoozed.
    /// </summary>
    public DateTime? SnoozedUntil { get; set; }

    /// <summary>
    /// Since when nothing is sent for it while a rule that supersedes its rule is open, or null when
    /// it is not silent (docs/alerts/engine-semantics.md §6.5.6).
    /// </summary>
    public DateTime? SilencedAt { get; set; }

    /// <summary>
    /// What each true forecast and loop condition of the rule, and each true glucose condition whose limit
    /// names a fact, met its comparison with when the alert started. Null when there is none, or the caller
    /// cannot read those values.
    /// </summary>
    public IReadOnlyList<AlertMetPoint>? MetBy { get; set; }

    public List<ActiveInstanceResponse> ActiveInstances { get; set; } = [];

    /// <summary>
    /// Who has recorded seeing it, oldest first: every viewer for a caller with an account, only its
    /// own for a share or guest link.
    /// </summary>
    public List<AlertReceiptResponse> Receipts { get; set; } = [];
}

/// <summary>One viewer's record that they saw an alarm.</summary>
public class AlertReceiptResponse
{
    public AlertActorKind ActorKind { get; set; }

    /// <summary>
    /// The member's name, the guest link's label or the clock face's name; null for the public link.
    /// </summary>
    public string? ActorLabel { get; set; }

    public DateTime SeenAt { get; set; }

    internal static List<AlertReceiptResponse> From(IEnumerable<AlertReceipt> receipts) =>
        receipts.Select(r => new AlertReceiptResponse
        {
            ActorKind = r.ActorKind,
            ActorLabel = r.ActorLabel,
            SeenAt = r.SeenAt,
        }).ToList();
}

public class ActiveInstanceResponse
{
    public Guid Id { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime TriggeredAt { get; set; }
    /// <summary>One of <c>"dnd"</c> when delivery was suppressed at fire time, otherwise null.</summary>
    public string? SuppressionReason { get; set; }

    /// <summary>
    /// End of the snooze in force, or null when the instance is not snoozed — including a snooze
    /// that has lapsed and not yet been swept (<see cref="AlertSnooze.ActiveUntil"/>).
    /// </summary>
    public DateTime? SnoozedUntil { get; set; }

    public int SnoozeCount { get; set; }
}

public class AlertHistoryResponse
{
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }

    /// <summary>How many alerts started in the range, those still open included, which the items and <see cref="TotalCount"/> leave out.</summary>
    public int StartedCount { get; set; }

    public int TotalPages { get; set; }
    public List<HistoryExcursionResponse> Items { get; set; } = [];
}

public class HistoryExcursionResponse
{
    public Guid Id { get; set; }
    public Guid AlertRuleId { get; set; }
    public string RuleName { get; set; } = string.Empty;
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.Threshold;

    /// <summary>
    /// The rule's severity, so a history row can be read the same way as a live
    /// one rather than showing every past fire identically.
    /// </summary>
    public AlertRuleSeverity Severity { get; set; } = AlertRuleSeverity.Warning;

    public DateTime StartedAt { get; set; }
    public DateTime EndedAt { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public string? AcknowledgedBy { get; set; }

    /// <inheritdoc cref="ActiveExcursionResponse.AcknowledgedApp"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcknowledgedApp { get; set; }

    /// <inheritdoc cref="ActiveExcursionResponse.AcknowledgementGivenAt"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? AcknowledgementGivenAt { get; set; }

    /// <summary>True when every instance of this excursion was a test fire.</summary>
    public bool IsTest { get; set; }

    /// <summary>
    /// Why it closed, as <see cref="ExcursionCloseReasonExtensions.ToWireString"/> writes it:
    /// <c>hysteresis</c>, <c>auto</c>, <c>manual</c>, <c>rule-disabled</c> or <c>hold-bound</c> (its
    /// data had been missing for 24 hours); null when none was recorded.
    /// </summary>
    public string? ResolutionReason { get; set; }

    /// <inheritdoc cref="ActiveExcursionResponse.MetBy"/>
    public IReadOnlyList<AlertMetPoint>? MetBy { get; set; }

    /// <inheritdoc cref="ActiveExcursionResponse.Receipts"/>
    public List<AlertReceiptResponse> Receipts { get; set; } = [];

    /// <summary>
    /// What was done to it and who did it (snoozed, acknowledged, muted, seen), oldest first: every
    /// actor's entries for a caller with an account, only its own for a share or guest link.
    /// </summary>
    public List<AlertTimelineEntryResponse> Timeline { get; set; } = [];

    /// <summary>The sends that went to a fallback channel because a channel on Nocturne Relay did not deliver.</summary>
    public List<AlertFallbackResponse> Fallbacks { get; set; } = [];
}

public class AlertHoldBackHistoryResponse
{
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalCount { get; set; }
    public int TotalPages { get; set; }
    public List<AlertHoldBackResponse> Items { get; set; } = [];
}

/// <summary>A period in which one alert held a rule back.</summary>
public class AlertHoldBackResponse
{
    public Guid Id { get; set; }
    public Guid AlertRuleId { get; set; }
    public string RuleName { get; set; } = string.Empty;

    /// <summary>The rule whose alert held it back, which can be deleted since.</summary>
    public Guid HeldBackById { get; set; }
    public string HeldBackByName { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }

    /// <summary>Null while it lasts.</summary>
    public DateTime? EndedAt { get; set; }
}

/// <summary>A send to a fallback channel, for an alert a channel on Nocturne Relay did not deliver.</summary>
public class AlertFallbackResponse
{
    public DateTime At { get; set; }

    /// <summary>The channel the alert went to instead.</summary>
    public ChannelType ChannelType { get; set; }

    /// <summary>The channel on the relay that did not deliver it; null when that delivery is gone.</summary>
    public ChannelType? FromChannelType { get; set; }

    /// <summary><c>pending</c>, <c>delivered</c> or <c>failed</c>.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Why the alert fell back; null for a row whose reason this build does not know.</summary>
    public RelayFallbackReason? Reason { get; set; }
}

/// <summary>One entry of an alarm's timeline.</summary>
public class AlertTimelineEntryResponse
{
    public AlertTimelineEntryKind Kind { get; set; }

    public DateTime At { get; set; }

    public AlertActorKind ActorKind { get; set; }

    /// <summary>
    /// The member's name, the guest link's or app's label, the clock face's name or the credential's
    /// fingerprint; null for the public link, a Nightscout client, the system, and a credential with
    /// no fingerprint.
    /// </summary>
    public string? ActorName { get; set; }

    /// <inheritdoc cref="AlertTimelineEntry.SnoozedUntil"/>
    public DateTime? SnoozedUntil { get; set; }

    /// <summary>For a <c>superseded</c> entry, the name the rule that silenced the alarm had then, or null
    /// when it was gone; null for any other entry.</summary>
    public string? SupersededBy { get; set; }

    internal static List<AlertTimelineEntryResponse> From(IEnumerable<AlertTimelineEntry> entries) =>
        entries.Select(e => new AlertTimelineEntryResponse
        {
            Kind = e.Kind,
            At = e.At,
            ActorKind = e.ActorKind,
            ActorName = e.ActorName,
            SnoozedUntil = e.SnoozedUntil,
            SupersededBy = e.SupersededBy,
        }).ToList();
}

public class AcknowledgeExcursionResponse
{
    /// <summary>
    /// <c>acknowledged</c> when escalation stopped for everyone, <c>muted</c> when it stopped for
    /// the caller only, <c>closed</c> when the excursion had already ended, <c>sent_again</c> when nothing
    /// changed because the acknowledgement was given before a long gap in the data ended an earlier one: the
    /// alert is open and needs a new answer.
    /// </summary>
    public AlertAcknowledgementOutcome Outcome { get; set; }
}

public class SnoozeRequest
{
    public int Minutes { get; set; }
}

public class MarkDeliveredRequest
{
    public string? PlatformMessageId { get; set; }
    public string? PlatformThreadId { get; set; }
}

public class MarkFailedRequest
{
    [MaxLength(ColumnLengths.AlertDelivery.LastError)]
    public string Error { get; set; } = string.Empty;

    /// <summary>
    /// The message the platform failed after accepting it; see
    /// <see cref="IAlertDeliveryService.MarkSentMessageFailedAsync"/>.
    /// </summary>
    public string? PlatformMessageId { get; set; }

    /// <summary>
    /// Whether Nocturne Relay, not the destination, could not send it: its transport or the relay
    /// failed, or the send timed out there (<see cref="IAlertDeliveryService.MarkRelayFailedAsync"/>).
    /// </summary>
    public bool RelayFault { get; set; }

    /// <summary>The error code Nocturne Relay answered the send with, when it refused it.</summary>
    [MaxLength(64)]
    public string? RelayError { get; set; }
}

public class PendingDeliveryResponse
{
    public Guid Id { get; set; }
    public Guid AlertInstanceId { get; set; }
    public ChannelType ChannelType { get; set; }
    public string Destination { get; set; } = string.Empty;
    public string Payload { get; set; } = "{}";
    public DateTime CreatedAt { get; set; }
    public int RetryCount { get; set; }
}

#endregion
