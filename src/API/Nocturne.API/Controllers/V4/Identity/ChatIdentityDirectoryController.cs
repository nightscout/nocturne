using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Chat;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Widget;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// Routing lookups that connect chat platform accounts to tenants. Only the instance key can call
/// these endpoints. A caller can resolve a chat account to its tenant, create a pending link and
/// delete a link. It can also read the latest glucose and the active alerts, and acknowledge alert
/// excursions, for a chat account.
/// </summary>
/// <remarks>
/// Called server-to-server by the Discord bot from the apex host (no subdomain).
/// </remarks>
/// <seealso cref="ChatIdentityDirectoryService"/>
/// <seealso cref="ChatIdentityPendingLinkService"/>
[ApiController]
[Tags("Identity")]
[Route("api/v4/chat-identity/directory")]
[RequireInstanceKeyAuth]
public class ChatIdentityDirectoryController : ControllerBase
{
    private readonly ChatIdentityDirectoryService _directory;
    private readonly ChatIdentityPendingLinkService _pending;
    private readonly INocturneDbContextFactory _contextFactory;
    private readonly ITenantRepository _tenants;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly IAlertAcknowledgementService _acknowledgementService;
    private readonly ITenantMemberService _members;
    private readonly IWidgetSummaryService _summary;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of <see cref="ChatIdentityDirectoryController"/>.
    /// </summary>
    /// <param name="directory">Service for cross-tenant directory candidate lookups.</param>
    /// <param name="pending">Service for pending link token generation and resolution.</param>
    /// <param name="contextFactory">Factory for creating database context instances.</param>
    /// <param name="tenants">Repository for looking up the slug of each candidate's tenant.</param>
    /// <param name="tenantAccessor">Accessor for the request's resolved tenant.</param>
    /// <param name="acknowledgementService">The one alert acknowledgement decision.</param>
    /// <param name="members">What the linked member may read now.</param>
    /// <param name="summary">The current reading.</param>
    /// <param name="time">Clock.</param>
    public ChatIdentityDirectoryController(
        ChatIdentityDirectoryService directory,
        ChatIdentityPendingLinkService pending,
        INocturneDbContextFactory contextFactory,
        ITenantRepository tenants,
        ITenantAccessor tenantAccessor,
        IAlertAcknowledgementService acknowledgementService,
        ITenantMemberService members,
        IWidgetSummaryService summary,
        TimeProvider time)
    {
        _directory = directory;
        _pending = pending;
        _contextFactory = contextFactory;
        _tenants = tenants;
        _tenantAccessor = tenantAccessor;
        _acknowledgementService = acknowledgementService;
        _members = members;
        _summary = summary;
        _time = time;
    }

    /// <summary>
    /// Returns ALL directory candidates for a (platform, platformUserId).
    /// Caller is responsible for label disambiguation.
    /// Each candidate includes the tenantSlug (joined from tenants table).
    /// </summary>
    /// <param name="platform">Chat platform identifier (e.g., "discord", "telegram").</param>
    /// <param name="platformUserId">Unique user identifier on the specified platform.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// <see cref="DirectoryCandidatesResponse"/> with all matching tenant candidates,
    /// or 404 if no candidates are found.
    /// </returns>
    [HttpGet("resolve")]
    public async Task<ActionResult<DirectoryCandidatesResponse>> Resolve(
        [FromQuery] string platform,
        [FromQuery] string platformUserId,
        CancellationToken ct)
    {
        var rows = await _directory.GetCandidatesAsync(platform, platformUserId, ct);
        if (rows.Count == 0) return NotFound();

        var tenantIds = rows.Select(r => r.TenantId).Distinct().ToList();
        var tenants = await _tenants.GetManyAsync(tenantIds, ct);
        var slugByTenant = tenants.ToDictionary(t => t.Id, t => t.Slug);

        return Ok(new DirectoryCandidatesResponse
        {
            Candidates = rows.Select(r => new DirectoryCandidate
            {
                Id = r.Id,
                TenantId = r.TenantId,
                TenantSlug = slugByTenant.GetValueOrDefault(r.TenantId, ""),
                NocturneUserId = r.NocturneUserId,
                Label = r.Label,
                DisplayName = r.DisplayName,
                IsDefault = r.IsDefault,
            }).ToList(),
        });
    }

    /// <inheritdoc cref="ChatIdentityPendingLinkService.CreateAsync"/>
    [HttpPost("pending-links")]
    public async Task<ActionResult<PendingLinkResponse>> CreatePending(
        [FromBody] CreatePendingLinkRequest request, CancellationToken ct)
    {
        var token = await _pending.CreateAsync(
            request.Platform, request.PlatformUserId, request.PlatformUserName, request.TenantSlug, request.Source, ct);
        return Ok(new PendingLinkResponse { Token = token });
    }

    /// <summary>
    /// Revoke a link by id, verifying the (platform, platformUserId) on the row matches
    /// the body. Used by /disconnect from the bot.
    /// </summary>
    [HttpDelete("links/{id:guid}")]
    public async Task<ActionResult> RevokeByPlatformUser(
        Guid id,
        [FromBody] RevokeByPlatformUserRequest body,
        CancellationToken ct)
    {
        // Cross-tenant by design: the bot authenticates with the instance key from the apex host
        // and identifies the row by the chat account on it, not by a tenant.
        var row = await _directory.GetByIdAsync(id, ChatLinkScope.Unscoped, ct);
        if (row is null) return NotFound();
        if (row.Platform != body.Platform || row.PlatformUserId != body.PlatformUserId)
            return Forbid();
        await _directory.RevokeAsync(id, ChatLinkScope.Unscoped, ct);
        return NoContent();
    }

    /// <summary>
    /// How the bot writes glucose and times in its answer to the member the link belongs to, or, with
    /// <paramref name="forGroup"/>, in an answer that a whole group reads. Must be called on the link's tenant host.
    /// </summary>
    [HttpGet("links/{id:guid}/display")]
    [ProducesResponseType(typeof(ChatDisplay), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ChatDisplay>> GetLinkDisplay(
        Guid id,
        [FromQuery] string platform,
        [FromQuery] string platformUserId,
        [FromServices] ChatDisplays displays,
        CancellationToken ct,
        [FromQuery] bool forGroup = false)
    {
        var (row, refusal) = await FindLinkAsync(id, platform, platformUserId, ct);
        return row is null ? refusal! : Ok(await displays.ResolveAsync(forGroup ? null : row.NocturneUserId, ct));
    }

    /// <summary>
    /// The current glucose reading of the summary, as the member the link belongs to may read it. The
    /// reading is null when there is none. Refused with 403 when that member may not read glucose.
    /// Must be called on the link's tenant host.
    /// </summary>
    [HttpGet("links/{id:guid}/glucose")]
    [ProducesResponseType(typeof(ChatGlucoseResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ChatGlucoseResponse>> GetGlucoseAsLinkedMember(
        Guid id,
        [FromQuery] string platform,
        [FromQuery] string platformUserId,
        CancellationToken ct)
    {
        var (link, refusal) = await FindLinkAsync(id, platform, platformUserId, ct);
        if (link is null) return refusal!;
        if (!await ReadAsLinkedMemberAsync(link, Scope.GlucoseRead, ct)) return Forbid();

        return Ok(new ChatGlucoseResponse { Reading = await _summary.GetCurrentReadingAsync(ct) });
    }

    /// <summary>
    /// The active alert excursions of the tenant, as the member the link belongs to may read them.
    /// Refused with 403 when that member may not read alerts. Must be called on the link's tenant host.
    /// </summary>
    [HttpGet("links/{id:guid}/alerts")]
    [ProducesResponseType(typeof(List<ChatActiveAlert>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<List<ChatActiveAlert>>> GetActiveAlertsAsLinkedMember(
        Guid id,
        [FromQuery] string platform,
        [FromQuery] string platformUserId,
        CancellationToken ct)
    {
        var (link, refusal) = await FindLinkAsync(id, platform, platformUserId, ct);
        if (link is null) return refusal!;
        if (!await ReadAsLinkedMemberAsync(link, Scope.AlertsRead, ct)) return Forbid();

        await using var db = await _contextFactory.CreateAsync(ct);
        var excursions = await db.AlertExcursions
            .AsNoTracking()
            .Include(e => e.AlertRule)
            .Include(e => e.Instances)
            .OfCondition(includeTest: true)
            .Where(e => e.EndedAt == null)
            .OrderByDescending(e => e.StartedAt)
            .ToListAsync(ct);

        var now = _time.GetUtcNow().UtcDateTime;
        return Ok(excursions.Select(e => new ChatActiveAlert
        {
            Id = e.Id,
            RuleName = e.AlertRule?.Name ?? string.Empty,
            StartedAt = e.StartedAt,
            AcknowledgedAt = e.AcknowledgedAt,
            SnoozedUntil = e.Instances
                .Where(i => i.ResolvedAt == null)
                .Select(i => AlertSnooze.ActiveUntil(i.SnoozedUntil, now))
                .Max(),
        }).ToList());
    }

    /// <summary>
    /// The link, when it is of this chat account, of the request's tenant and of an active person;
    /// otherwise the answer that refuses it.
    /// </summary>
    private async Task<(ChatIdentityDirectoryEntry? Link, ActionResult? Refusal)> FindLinkAsync(
        Guid id, string platform, string platformUserId, CancellationToken ct)
    {
        var row = await _directory.GetByIdAsync(id, ChatLinkScope.Unscoped, ct);
        if (row is null) return (null, NotFound());
        if (row.Platform != platform || row.PlatformUserId != platformUserId)
            return (null, Forbid());
        if (!_tenantAccessor.IsResolved || _tenantAccessor.TenantId != row.TenantId)
            return (null, NotFound());
        return await _directory.HasActiveSubjectAsync(row.Id, ct) ? (row, null) : (null, NotFound());
    }

    /// <summary>
    /// Whether the linked member holds <paramref name="scope"/> now. The instance key reads
    /// everything, so the member's own access decides, and every read after this call is clamped to
    /// the last 24 hours when theirs is.
    /// </summary>
    private async Task<bool> ReadAsLinkedMemberAsync(
        ChatIdentityDirectoryEntry link, string scope, CancellationToken ct)
    {
        if (await _members.GetMemberAccessAsync(link.NocturneUserId, link.TenantId, ct) is not { } access
            || !Scope.Satisfies(MemberScopeResolver.ResolveForMember(access.EffectivePermissions), scope))
            return false;

        if (MemberScopeResolver.IsHistoryClamped(
                credentialLimitTo24Hours: false, access.LimitTo24Hours, access.EffectivePermissions))
            HttpContext.ClampMemberHistory();
        return true;
    }

    /// <summary>
    /// Acknowledges an alert from chat as the member the link belongs to, not as the bot. The
    /// instance key holds <c>*</c>, so handing it to
    /// <see cref="IAlertAcknowledgementService.AcknowledgeExcursionAsync"/> would let every linked
    /// chat user acknowledge for everyone. The authority carries the linked subject and no scopes
    /// of its own, so the decision rests on that member's membership: with <c>alerts.readwrite</c>
    /// the excursion is acknowledged for everyone, otherwise it is muted for that member alone.
    /// Must be called on the link's tenant host. Without an excursion ID, the decision applies to every active excursion of the tenant, and the outcome is <c>muted</c> if any was muted, else <c>acknowledged</c> if any was, else <c>closed</c>.
    /// If someone else had already acknowledged the excursion, the response names them rather than the chat user.
    /// </summary>
    /// <remarks>
    /// Must be called on the link's tenant host, because the acknowledgement's realtime broadcasts
    /// go to the request's tenant. Without an <see cref="ChatAcknowledgeRequest.ExcursionId"/> the
    /// same decision is applied to every active excursion of the tenant, and the outcome reads
    /// <c>muted</c> if any was muted, else <c>acknowledged</c> if any was, else <c>closed</c>.
    /// <see cref="IAlertAcknowledgementService.AcknowledgeExcursionAsync"/> reports an excursion
    /// someone else already acknowledged as <c>acknowledged</c> whoever asks, so the response names
    /// who is recorded on it instead of crediting the chat user. The answer is recorded with the link's
    /// platform as the app that sent it.
    /// </remarks>
    [HttpPost("links/{id:guid}/acknowledge")]
    [ProducesResponseType(typeof(ChatAcknowledgeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ChatAcknowledgeResponse>> AcknowledgeAsLinkedMember(
        Guid id,
        [FromBody] ChatAcknowledgeRequest body,
        CancellationToken ct)
    {
        var (row, refusal) = await FindLinkAsync(id, body.Platform, body.PlatformUserId, ct);
        if (row is null) return refusal!;

        await using var db = await _contextFactory.CreateAsync(ct);
        List<Guid> excursionIds;
        if (body.ExcursionId is { } requested)
        {
            if (!await db.AlertExcursions.AsNoTracking().OfCondition(includeTest: true).AnyAsync(e => e.Id == requested, ct))
                return NotFound();
            excursionIds = [requested];
        }
        else
        {
            var now = DateTime.UtcNow;
            excursionIds = await db.AlertExcursions.AsNoTracking()
                .OfCondition(includeTest: true)
                .NotEndedBy(e => e.EndedAt, now)
                .Select(e => e.Id)
                .ToListAsync(ct);
        }

        var authority = new AlertAcknowledgementAuthority(
            row.NocturneUserId, new HashSet<string>(StringComparer.Ordinal));
        var acknowledgedBy = string.IsNullOrWhiteSpace(body.AcknowledgedBy)
            ? row.NocturneUserId.ToString()
            : body.AcknowledgedBy;

        var startedAt = DateTime.UtcNow;
        var outcomes = new Dictionary<Guid, AlertAcknowledgementOutcome>(excursionIds.Count);
        foreach (var excursionId in excursionIds)
        {
            outcomes[excursionId] = await _acknowledgementService.AcknowledgeExcursionAsync(
                row.TenantId, excursionId, acknowledgedBy, authority, broadcast: true, ct,
                new AcknowledgementOrigin(row.Platform, GivenAt: null));
        }

        if (outcomes.ContainsValue(AlertAcknowledgementOutcome.Muted))
            return Ok(new ChatAcknowledgeResponse { Outcome = AlertAcknowledgementOutcome.Muted });

        var acknowledgedIds = outcomes
            .Where(o => o.Value == AlertAcknowledgementOutcome.Acknowledged)
            .Select(o => o.Key)
            .ToList();
        if (acknowledgedIds.Count == 0)
            return Ok(new ChatAcknowledgeResponse { Outcome = AlertAcknowledgementOutcome.Closed });

        var recorded = await db.AlertExcursions.AsNoTracking()
            .OfCondition(includeTest: true)
            .Where(e => acknowledgedIds.Contains(e.Id))
            .Select(e => new { e.AcknowledgedAt, e.AcknowledgedBy })
            .ToListAsync(ct);
        var earlier = recorded.Where(e => e.AcknowledgedAt < startedAt).ToList();
        if (earlier.Count < acknowledgedIds.Count)
        {
            return Ok(new ChatAcknowledgeResponse
            {
                Outcome = AlertAcknowledgementOutcome.Acknowledged,
                AcknowledgedBy = acknowledgedBy,
            });
        }

        return Ok(new ChatAcknowledgeResponse
        {
            Outcome = AlertAcknowledgementOutcome.Acknowledged,
            AlreadyAcknowledged = true,
            AcknowledgedBy = earlier.MaxBy(e => e.AcknowledgedAt)!.AcknowledgedBy,
        });
    }
}

public class DirectoryCandidatesResponse
{
    public List<DirectoryCandidate> Candidates { get; set; } = new();
}

public class DirectoryCandidate
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string TenantSlug { get; set; } = string.Empty;
    public Guid NocturneUserId { get; set; }
    public string Label { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
}

public class CreatePendingLinkRequest
{
    public string Platform { get; set; } = string.Empty;
    public string PlatformUserId { get; set; } = string.Empty;
    public string? PlatformUserName { get; set; }
    public string? TenantSlug { get; set; }
    public string Source { get; set; } = "connect-slash";
}

public class PendingLinkResponse
{
    public string Token { get; set; } = string.Empty;
}

public class ChatGlucoseResponse
{
    /// <summary>As the current reading of <see cref="V4SummaryResponse"/>, or null when there is none.</summary>
    public V4GlucoseReading? Reading { get; set; }
}

public class ChatActiveAlert
{
    public Guid Id { get; set; }
    public string RuleName { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public DateTime? AcknowledgedAt { get; set; }

    /// <inheritdoc cref="ActiveExcursionResponse.SnoozedUntil"/>
    public DateTime? SnoozedUntil { get; set; }
}

public class ChatAcknowledgeRequest
{
    /// <summary>The chat platform on the link, checked against the row.</summary>
    public string Platform { get; set; } = string.Empty;

    /// <summary>The chat account on the link, checked against the row.</summary>
    public string PlatformUserId { get; set; } = string.Empty;

    /// <summary>The excursion to acknowledge, or null for every active excursion of the tenant.</summary>
    public Guid? ExcursionId { get; set; }

    /// <summary>The chat user's display name, recorded as who acknowledged.</summary>
    public string? AcknowledgedBy { get; set; }
}

public class ChatAcknowledgeResponse
{
    /// <inheritdoc cref="AcknowledgeExcursionResponse.Outcome"/>
    public AlertAcknowledgementOutcome Outcome { get; set; }

    /// <summary>
    /// With an <c>acknowledged</c> outcome, who is recorded as having acknowledged: the chat user
    /// when this request did it, else whoever had already.
    /// </summary>
    public string? AcknowledgedBy { get; set; }

    /// <summary>
    /// True when every excursion reported <c>acknowledged</c> had been acknowledged before this
    /// request, so <see cref="AcknowledgedBy"/> is someone else's acknowledgement.
    /// </summary>
    public bool AlreadyAcknowledged { get; set; }
}

public class RevokeByPlatformUserRequest
{
    public string Platform { get; set; } = string.Empty;
    public string PlatformUserId { get; set; } = string.Empty;
}
