using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.Core.Contracts.Auth;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Controllers.V4.Monitoring;

/// <summary>
/// Tenant-wide alert settings, including Do Not Disturb. Read the settings, and update the manual
/// Do Not Disturb toggle and its recurring schedule. Scheduled times use the patient's timezone.
/// </summary>
/// <remarks>
/// The schedule is interpreted in the patient's timezone (<see cref="Nocturne.Core.Models.V4.PatientRecord.Timezone"/>),
/// which is set there, not here. The row is created lazily on first access.
/// The request/response shape is unchanged, but manual DND is now backed by a
/// <c>scope=all</c> row in <c>dnd_windows</c> (ADR 0004 D5) rather than columns on this row:
/// the toggle creates/clears that window and <c>dndManual*</c> is computed from it. Scheduled
/// DND stays here. The per-rule <see cref="AlertRuleSnapshot.AllowThroughDnd"/> bypass and the
/// <c>do_not_disturb</c> condition apply to both paths; critical rules implicitly bypass DND.
/// </remarks>
[ApiController]
[Authorize]
[Route("api/v4/tenant-alert-settings")]
[DenyNoAccountViewer]
[Tags("Monitoring")]
public class TenantAlertSettingsController : ControllerBase
{
    private readonly ITenantAlertSettingsRepository _settings;
    private readonly IDoNotDisturbNow _doNotDisturb;
    private readonly IRelayFallbackChannels _fallbackChannels;
    private readonly ITenantMembershipRepository _members;
    private readonly ITenantAccessor _tenant;
    private readonly TimeProvider _timeProvider;

    public TenantAlertSettingsController(
        ITenantAlertSettingsRepository settings,
        IDoNotDisturbNow doNotDisturb,
        IRelayFallbackChannels fallbackChannels,
        ITenantMembershipRepository members,
        ITenantAccessor tenant,
        TimeProvider timeProvider)
    {
        _settings = settings;
        _doNotDisturb = doNotDisturb;
        _fallbackChannels = fallbackChannels;
        _members = members;
        _tenant = tenant;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// The channels an alert goes to when a chat channel cannot deliver it. The
    /// in-app notifications of the site's owners get it as well, whatever is set. Where each channel
    /// sends is given only to a caller who may change them.
    /// </summary>
    [HttpGet("relay-fallback")]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(RelayFallbackChannelsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<RelayFallbackChannelsResponse>> GetRelayFallback(CancellationToken ct)
    {
        var mayEdit = HttpContext?.HasScope(Scope.AlertsReadWrite) == true;
        return Ok(new RelayFallbackChannelsResponse
        {
            Channels =
            [
                .. (await _fallbackChannels.ReadAsync(ct)).Select(c => new RelayFallbackChannelResponse
                {
                    ChannelType = c.ChannelType,
                    Destination = mayEdit ? c.Destination : null,
                    HasSecret = mayEdit && c.Secret is not null,
                }),
            ],
            AllowedChannelTypes = [.. RelayFallbackChannel.Allowed],
            ThroughWebAppChannelTypes = [.. RelayFallbackChannel.Allowed.Where(ChatBotProvider.SupportedChannelTypes.Contains)],
        });
    }

    /// <summary>
    /// Replace the channels an alert goes to when a chat channel cannot deliver it. An
    /// in-app channel names a member of the site.
    /// </summary>
    [HttpPut("relay-fallback")]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["GetRelayFallback"])]
    [ErrorEnvelope]
    [ProducesResponseType(typeof(RelayFallbackChannelsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<RelayFallbackChannelsResponse>> UpdateRelayFallback(
        [FromBody] UpdateRelayFallbackChannelsRequest request, CancellationToken ct)
    {
        if (request.Channels.Any(c => c.ChannelType == ChannelType.InApp))
        {
            var live = (await _members.ListLivePeopleAsync(_tenant.TenantId, _timeProvider.GetUtcNow().UtcDateTime, ct))
                .Select(m => m.SubjectId)
                .ToHashSet();
            if (request.Channels.Any(c => c.ChannelType == ChannelType.InApp
                                          && (!Guid.TryParse(c.Destination, out var subject) || !live.Contains(subject))))
                return this.BadRequestProblem("An in-app fallback goes to a member of this site.");
        }

        try
        {
            await _fallbackChannels.SaveAsync(
                [.. request.Channels.Select(c => new RelayFallbackChannel(c.ChannelType, c.Destination.Trim(), Secret: c.Secret))],
                HttpContext.GetSubjectId() is { } saver
                    ? new CredentialMaker(saver, HttpContext.CallerAccessEndsAt(), HttpContext.IsCallerMember())
                    : null,
                ct);
        }
        catch (MemberAccessChangedException)
        {
            return this.CallerAccessChangedProblem();
        }

        return await GetRelayFallback(ct);
    }

    /// <summary>
    /// Get the current tenant's alert settings, creating a default row if one does not exist.
    /// Read-only credentials may call it; a repeat call stores nothing further.
    /// </summary>
    /// <remarks>
    /// The get-or-create is a write, but of server-defined defaults and idempotently, so it carries
    /// no <see cref="Scope.AlertsReadWrite"/> gate: a read-only caller cannot choose what it
    /// stores and a repeat call stores nothing further.
    /// </remarks>
    [HttpGet]
    [RequireScope(Scope.AlertsRead)]
    [RemoteQuery]
    [ProducesResponseType(typeof(TenantAlertSettingsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<TenantAlertSettingsResponse>> Get(CancellationToken ct)
    {
        var settings = await _settings.GetOrCreateAsync(ct);

        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var state = await _doNotDisturb.ReadAsync(now, settings, zoneFailure: ZoneFailure.Throw, ct: ct);
        return Ok(MapToResponse(settings, state));
    }

    /// <summary>
    /// Replace the current tenant's alert settings. Upserts on first call. The manual-DND toggle
    /// creates/clears the tenant's <c>scope=all</c> window; scheduled fields persist on the row.
    /// Needs <c>alerts.readwrite</c>: the toggle suppresses delivery of every non-critical alert
    /// tenant-wide, and read-only credentials such as a guest-link session are refused.
    /// </summary>
    /// <remarks>
    /// Requires <see cref="Scope.AlertsReadWrite"/>: this toggles tenant-wide Do not disturb,
    /// which suppresses delivery of every non-critical alert. The class-level <c>[Authorize]</c>
    /// alone is satisfied by read-only credentials such as a guest-link session, which holds
    /// <c>alerts.read</c>.
    /// </remarks>
    [HttpPut]
    [RequireScope(Scope.AlertsReadWrite)]
    [RemoteCommand(Invalidates = ["Get"])]
    [ProducesResponseType(typeof(TenantAlertSettingsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TenantAlertSettingsResponse>> Update(
        [FromBody] UpdateTenantAlertSettingsRequest request, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // A manual mute must end in the future (mirrors DndWindowsController's ends_at
        // guard): a past until would persist a never-active window (EndsAt <= StartedAt)
        // — or retroactively expire the kept one without an audit clear — and the
        // response would report DndManualActive=false despite the request saying true.
        // Only when the request is actually turning the mute on: with the toggle absent the
        // expiry is never read, so rejecting a stale echo of it would 400 a schedule-only save.
        if (request.DndManualActive == true && request.DndManualUntil?.AsUtc() is { } until && until <= now)
            return this.BadRequestProblem("dnd_manual_until must be in the future.");

        var settings = new TenantAlertSettingsSnapshot(
            request.DndScheduleEnabled, request.DndScheduleStart, request.DndScheduleEnd);

        // Manual DND is a scope=all window in a table this controller shares with
        // DndWindowsController (which devices post to directly). An absent dndManualActive
        // therefore means "leave the mute alone", not false: treating it as false would make
        // saving a *schedule* change silently cancel a mute a device had taken out, and would
        // rewrite that window's expiry on the way through.
        var manual = request.DndManualActive is { } manualActive
            ? new ManualDndToggle(manualActive, request.DndManualUntil?.AsUtc())
            : null;

        var proposed = await _doNotDisturb.ReadAsync(now, settings, zoneFailure: ZoneFailure.Throw, ct: ct);

        await _settings.UpdateAsync(settings, manual, ct);

        var saved = await _doNotDisturb.ReadAsync(
            _timeProvider.GetUtcNow().UtcDateTime, settings, new KnownZone(proposed.ZoneId), ct: ct);
        return Ok(MapToResponse(settings, saved));
    }

    private static TenantAlertSettingsResponse MapToResponse(
        TenantAlertSettingsSnapshot e, DoNotDisturbState state) => new()
        {
            DndManualActive = state.ManualActive,
            DndManualUntil = state.ManualWindow?.EndsAt,
            DndManualStartedAt = state.ManualWindow?.StartedAt,
            DndScheduleEnabled = e.DndScheduleEnabled,
            DndScheduleStart = e.DndScheduleStart,
            DndScheduleEnd = e.DndScheduleEnd,
            DndScheduleActiveNow = state.ScheduleActive,
        };
}

#region DTOs

public class TenantAlertSettingsResponse
{
    /// <summary>True when the user has manually toggled DND on.</summary>
    public bool DndManualActive { get; set; }

    /// <summary>UTC instant at which a manually-activated DND auto-expires. Null = indefinite.</summary>
    public DateTime? DndManualUntil { get; set; }

    /// <summary>UTC instant at which DND was most recently activated. Anchors sustained
    /// <c>do_not_disturb</c> conditions.</summary>
    public DateTime? DndManualStartedAt { get; set; }

    /// <summary>True when a recurring scheduled DND window is configured.</summary>
    public bool DndScheduleEnabled { get; set; }

    /// <summary>True when the scheduled window is in effect at this instant, evaluated in the
    /// patient's timezone by <see cref="TenantAlertSettingsSnapshot.Resolve"/>, the rule the alert
    /// engine suppresses by.</summary>
    public bool DndScheduleActiveNow { get; set; }

    /// <summary>Local-time start of the scheduled DND window, interpreted in the patient's timezone.</summary>
    public TimeOnly? DndScheduleStart { get; set; }

    /// <summary>Local-time end of the scheduled DND window. Cross-midnight windows allowed.</summary>
    public TimeOnly? DndScheduleEnd { get; set; }
}

public class UpdateTenantAlertSettingsRequest
{
    /// <summary>
    /// Manual (scope=all) DND toggle. Omit to leave the tenant's manual mute untouched — the
    /// mute lives in <c>dnd_windows</c>, which devices write to independently, so a settings
    /// save that only changes the schedule must not disturb it.
    /// </summary>
    public bool? DndManualActive { get; set; }
    public DateTime? DndManualUntil { get; set; }
    public bool DndScheduleEnabled { get; set; }
    public TimeOnly? DndScheduleStart { get; set; }
    public TimeOnly? DndScheduleEnd { get; set; }
}

public class RelayFallbackChannelDto
{
    public ChannelType ChannelType { get; set; }

    /// <summary>A member's subject id for <c>in_app</c>, a URL for a webhook, an email address, or a chat channel.</summary>
    public string Destination { get; set; } = string.Empty;

    /// <summary>
    /// The signing secret of a webhook. Absent keeps the one stored for the same destination, and an empty one
    /// removes it.
    /// </summary>
    public string? Secret { get; set; }
}

public class RelayFallbackChannelResponse
{
    public ChannelType ChannelType { get; set; }

    /// <summary>
    /// The address as <see cref="RelayFallbackChannelDto.Destination"/> takes it. Absent, not empty,
    /// for a caller who may not edit alert rules, as on a rule's channels
    /// (<see cref="AlertRuleResponses.ChannelFor"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Destination { get; set; }

    /// <summary>Whether a signing secret is stored. It is never sent, and is false for a caller who may not edit alert rules.</summary>
    public bool HasSecret { get; set; }
}

public class RelayFallbackChannelsResponse
{
    public List<RelayFallbackChannelResponse> Channels { get; set; } = [];

    /// <summary>The kinds of channel a fallback may use.</summary>
    public List<ChannelType> AllowedChannelTypes { get; set; } = [];

    /// <summary>
    /// The allowed kinds this server sends through its web app, which may fail together with the
    /// chat channel the alert falls back from.
    /// </summary>
    public List<ChannelType> ThroughWebAppChannelTypes { get; set; } = [];
}

public class UpdateRelayFallbackChannelsRequest
{
    public List<RelayFallbackChannelDto> Channels { get; set; } = [];
}

#endregion
