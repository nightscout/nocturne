using Microsoft.EntityFrameworkCore;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.ClientDevices;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.ClientDevices;

/// <summary>
/// Persists client device registrations. The tenant is the scope's reader's; the subject is passed in
/// from the authenticated request.
/// </summary>
/// <seealso cref="IClientDeviceService"/>
public class ClientDeviceService : IClientDeviceService
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly IOAuthGrantRepository _grants;
    private readonly IOAuthGrantService _grantService;
    private readonly ITenantMembershipRepository _members;
    private readonly IRelayChannelGate _relay;
    private readonly IAlertDeliveryService _deliveries;
    private readonly TimeProvider _time;
    private readonly ILogger<ClientDeviceService> _logger;

    /// <summary>Initializes a new instance of the <see cref="ClientDeviceService"/> class.</summary>
    /// <param name="contexts">Opens the context each operation reads and writes device registrations on.</param>
    /// <param name="grants">The grants devices registered under, for the app name a device is shown with.</param>
    /// <param name="grantService">Ends the grant of an alert screen that its owner removes.</param>
    /// <param name="members">The members a rule's channels go to, for the level its alert is sent at.</param>
    /// <param name="relay">Whether a rule's relayed channels deliver, for the level its alert is sent at.</param>
    /// <param name="deliveries">Records that a device took an alert.</param>
    /// <param name="timeProvider">The clock for last-seen and update stamps, and for which excursions are still active.</param>
    /// <param name="logger">Logs registrations, dropped capabilities and concurrent registrations.</param>
    public ClientDeviceService(
        INocturneDbContextFactory contexts,
        IOAuthGrantRepository grants,
        IOAuthGrantService grantService,
        ITenantMembershipRepository members,
        IRelayChannelGate relay,
        IAlertDeliveryService deliveries,
        TimeProvider timeProvider,
        ILogger<ClientDeviceService> logger)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        _grantService = grantService ?? throw new ArgumentNullException(nameof(grantService));
        _members = members ?? throw new ArgumentNullException(nameof(members));
        _relay = relay ?? throw new ArgumentNullException(nameof(relay));
        _deliveries = deliveries ?? throw new ArgumentNullException(nameof(deliveries));
        _time = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<ClientDeviceDto> RegisterAsync(
        Guid subjectId,
        RegisterDeviceRequest request,
        IReadOnlySet<string> grantedScopes,
        Guid? grantId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(request.InstallId))
        {
            throw new InputRefusedException("InstallId is required.");
        }

        if (!DeviceKinds.IsValid(request.Kind))
        {
            throw new InputRefusedException($"Unknown device kind '{LogText.Quote(request.Kind)}'.");
        }

        var accepted = DeviceCapabilities
            .Accept(request.Kind, request.Capabilities, grantedScopes)
            .ToArray();

        var advertisedCount = request.Capabilities.Distinct().Count();
        if (accepted.Length < advertisedCount)
        {
            _logger.LogDebug(
                "Device {InstallId} ({Kind}) advertised {Advertised} capabilities; {Accepted} accepted after kind/scope filtering.",
                request.InstallId, request.Kind, advertisedCount, accepted.Length);
        }

        // Idempotent upsert on (tenant, install_id). Tenant scoping is applied by the global query
        // filter; the unique index backs the race path below if two registrations collide.
        var existing = await db.ClientDevices
            .FirstOrDefaultAsync(d => d.InstallId == request.InstallId, cancellationToken);

        if (existing is not null)
        {
            return await UpdateExistingAsync(db, existing, subjectId, request, accepted, grantId, cancellationToken);
        }

        var entity = new ClientDeviceEntity { InstallId = request.InstallId };
        Apply(entity, subjectId, request, accepted, grantId);
        db.ClientDevices.Add(entity);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation(
                "Registered {Kind} device {DeviceId} (install {InstallId}) for subject {SubjectId}.",
                entity.Kind, entity.Id, entity.InstallId, subjectId);
            return ToDto(entity);
        }
        catch (DbUpdateException)
        {
            // A concurrent registration may have won the insert (unique install id); fold this call
            // into an update against the winning row if one now exists, otherwise rethrow.
            db.Entry(entity).State = EntityState.Detached;
            var raced = await db.ClientDevices
                .FirstOrDefaultAsync(d => d.InstallId == request.InstallId, cancellationToken);
            if (raced is null)
            {
                throw;
            }

            _logger.LogWarning(
                "Concurrent registration for install {InstallId}; folding into an update.",
                request.InstallId);
            return await UpdateExistingAsync(db, raced, subjectId, request, accepted, grantId, cancellationToken);
        }
    }

    /// <summary>
    /// Updates an existing device row after confirming it belongs to the caller. An install id is
    /// unique per tenant but not per subject, so this guards against one member re-registering — and
    /// thereby hijacking — another member's device. An alert screen keeps its install id for as long as its
    /// grant, and pairs again under a new one. So another grant that registers it is another app, which would
    /// silence the screen until the screen registers again.
    /// </summary>
    /// <exception cref="ConflictRefusedException">
    /// The install id belongs to a different subject, or to an alert screen under another grant.
    /// </exception>
    private async Task<ClientDeviceDto> UpdateExistingAsync(
        NocturneDbContext db,
        ClientDeviceEntity existing,
        Guid subjectId,
        RegisterDeviceRequest request,
        string[] capabilities,
        Guid? grantId,
        CancellationToken cancellationToken)
    {
        if (existing.SubjectId != subjectId)
        {
            throw new ConflictRefusedException(
                $"Install id '{request.InstallId}' is already registered to another user.");
        }

        if (DeviceKinds.IsAlertScreen(existing.Kind) && existing.GrantId is { } screenGrant && screenGrant != grantId)
        {
            throw new ConflictRefusedException(
                $"Install id '{request.InstallId}' is already registered to an alert screen with its own access.");
        }

        Apply(existing, subjectId, request, capabilities, grantId);
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(existing);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ClientDeviceDto>> GetForSubjectAsync(
        Guid subjectId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var devices = await db.ClientDevices
            .AsNoTracking()
            .Where(d => d.SubjectId == subjectId)
            .OrderByDescending(d => d.LastSeenAt)
            .ToListAsync(cancellationToken);

        var appNames = await _grants.GetClientDisplayNamesAsync(
            devices.Where(d => d.GrantId is not null).Select(d => d.GrantId!.Value).Distinct().ToList(),
            cancellationToken);

        return devices
            .Select(d => ToDto(d, d.GrantId is { } grantId ? appNames.GetValueOrDefault(grantId) : null))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<Guid, int>> GetDeviceCountsByGrantAsync(
        IReadOnlyCollection<Guid> grantIds,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        if (grantIds.Count == 0)
        {
            return new Dictionary<Guid, int>();
        }

        return await db.ClientDevices
            .Where(d => d.GrantId != null && grantIds.Contains(d.GrantId.Value))
            .GroupBy(d => d.GrantId!.Value)
            .Select(g => new { GrantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.GrantId, x => x.Count, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ClientDeviceDto?> RenameAsync(
        Guid deviceId,
        Guid subjectId,
        string? label,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var device = await db.ClientDevices
            .FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken);
        if (device is null || device.SubjectId != subjectId)
        {
            return null;
        }

        device.Label = label;
        device.UpdatedAt = _time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
        return ToDto(device);
    }

    /// <inheritdoc />
    public async Task<DeviceRemoval> DeleteAsync(
        Guid deviceId,
        Guid subjectId,
        Guid? callerGrantId,
        bool isAccountHolder,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var device = await db.ClientDevices
            .FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken);
        if (device is null || device.SubjectId != subjectId)
        {
            return DeviceRemoval.NotFound;
        }

        if (DeviceKinds.IsAlertScreen(device.Kind) && device.GrantId is { } grantId)
        {
            if (!isAccountHolder && callerGrantId != grantId)
            {
                return DeviceRemoval.NeedsAccountHolder;
            }

            await _grantService.RevokeGrantAsync(grantId, cancellationToken);
            return DeviceRemoval.Removed;
        }

        db.ClientDevices.Remove(device);
        await db.SaveChangesAsync(cancellationToken);
        return DeviceRemoval.Removed;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeviceActionIntent>?> GetActiveIntentsAsync(
        Guid deviceId,
        Guid subjectId,
        bool readsAlerts = false,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contexts.CreateAsync(cancellationToken);
        var device = await db.ClientDevices
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == deviceId, cancellationToken);

        // Not found, not owned by the caller, or a local-engine device (actuates from synced rules).
        if (device is null || device.SubjectId != subjectId || DeviceKinds.HasLocalEngine(device.Kind))
        {
            return [];
        }

        var deviceCaps = new HashSet<string>(device.Capabilities);
        var screen = DeviceKinds.IsAlertScreen(device.Kind);
        if (screen && !readsAlerts)
            return null;

        // EndedAt > now admits test fires: AlertDeliveryService.TestFireAsync gives a
        // device_action test excursion a short future end so it appears here for the window
        // and then self-withdraws. Real excursions always end in the past.
        var now = _time.GetUtcNow().UtcDateTime;
        var excursions = await db.AlertExcursions
            .AsNoTracking()
            .Include(e => e.AlertRule)
                .ThenInclude(r => r!.Channels)
            .Include(e => e.Instances)
            .OfCondition(includeTest: true)
            .NotEndedBy(e => e.EndedAt, now)
            .Where(e => e.AlertRule!.IsEnabled
                && (screen || e.AlertRule.Channels.Any(c =>
                    c.ChannelType == ChannelType.DeviceAction && c.Destination == device.Kind)))
            .OrderByDescending(e => e.StartedAt)
            .ToListAsync(cancellationToken);

        var mutedByOwner = await db.AlertExcursionMutes
            .AsNoTracking()
            .Where(m => m.SubjectId == subjectId)
            .Select(m => m.AlertExcursionId)
            .ToHashSetAsync(cancellationToken);

        var kind = device.Kind;
        bool IsForDevice(AlertRuleChannelSnapshot c) =>
            c.ChannelType == ChannelType.DeviceAction && c.Destination == kind;

        var channelsOf = excursions.ToDictionary(
            e => e.Id, e => e.AlertRule!.Channels.Select(c => AlertRuleMapper.ToSnapshot(c)).ToList());
        // Only a device channel above its alert's level needs the states, which can move a send above its
        // own level, and the rows, which tell where it went before a channel or a member changed.
        var aboveLevel = excursions
            .Where(e => channelsOf[e.Id].Any(c => IsForDevice(c) && c.FromLevel > LevelOf(e)))
            .Select(e => e.Id)
            .ToList();
        var states = aboveLevel.Count > 0
            ? await AlertChannelStates.LoadOrUnreadAsync(
                aboveLevel.SelectMany(id => channelsOf[id]), db.TenantId, now, _members, _contexts, _relay, _logger,
                cancellationToken)
            : null;
        // Matched on the kind, not the channel's id, which a rule save replaces.
        var latestSendWentToKind = aboveLevel.Count > 0
            ? await db.AlertDeliveries
                .AsNoTracking()
                .Where(d => d.ChannelType == ChannelType.DeviceAction && d.Destination == kind
                    && aboveLevel.Contains(d.AlertInstance!.AlertExcursionId)
                    && (d.AlertInstance!.RenotifiedAt == null || d.CreatedAt >= d.AlertInstance!.RenotifiedAt))
                .Select(d => d.AlertInstance!.AlertExcursionId)
                .Distinct()
                .ToHashSetAsync(cancellationToken)
            : [];

        var intents = new List<DeviceActionIntent>(excursions.Count);
        foreach (var e in excursions)
        {
            var level = LevelOf(e);
            var sentAt = states is null ? level : AlertSendLevel.SentAt(channelsOf[e.Id], level, states);
            var forDevice = channelsOf[e.Id].Where(IsForDevice).ToList();
            if (latestSendWentToKind.Contains(e.Id))
            {
                sentAt = Math.Max(sentAt, forDevice.Min(c => c.FromLevel));
            }

            var reached = forDevice.Where(c => c.FromLevel <= sentAt).ToList();
            var requested = reached.Count > 0;
            if (!requested && (!screen || !readsAlerts || e.Instances.Any(i => i.IsTest)))
            {
                continue;
            }

            var effective = (requested
                    ? reached.SelectMany(c => DeviceCapabilities.ParseRequestedCapabilities(c.Metadata))
                    : [DeviceCapabilities.Notify])
                .Distinct()
                .Where(deviceCaps.Contains)
                .ToList();

            // A mute is the owner's own acknowledgement, so their devices read it as one.
            // An alert screen shows an info alert its rule asks for, so the acknowledgement such an alert
            // gets with its send is no answer there.
            var acknowledged = mutedByOwner.Contains(e.Id)
                || (e.AcknowledgedAt is not null
                    && !(screen && e.AcknowledgedBy == AlertExcursion.AutoAcknowledgedBy));
            var unresolved = e.Instances.Where(i => i.ResolvedAt == null).ToList();
            var snoozed = unresolved.Any(i => AlertSnooze.IsSnoozed(i.SnoozedUntil, now));
            var silenced = e.SilencedAt is not null
                || (unresolved.Count > 0 && unresolved.All(i => i.SuppressionReason != null));

            intents.Add(new DeviceActionIntent
            {
                Intent = acknowledged ? "acknowledged" : snoozed ? "snoozed" : silenced ? "silenced" : "opened",
                ExcursionId = e.Id,
                RuleName = e.AlertRule!.Name,
                Severity = AlertRuleMapper.Readable(e.AlertRule.Severity),
                TargetKind = device.Kind,
                RequestedByRule = requested,
                Capabilities = effective,
                Acknowledged = acknowledged,
                StartedAt = e.StartedAt,
            });
        }

        await RecordReachedAsync(
            db, kind,
            [.. intents.Where(i => i.Intent == "opened" && i.Capabilities.Count > 0).Select(i => i.ExcursionId)],
            cancellationToken);
        return intents;
    }

    /// <summary>
    /// How long recording that a device took its alerts may take. The device waits for it, and gives up on
    /// the whole snapshot after 30 seconds.
    /// </summary>
    private static readonly TimeSpan RecordReachedLimit = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Records the latest send of each alert the device now alerts for as delivered, when it was recorded as
    /// <see cref="DeviceActionProvider.NotConnected"/> or <see cref="DeviceActionProvider.RateLimited"/>, or has no
    /// outcome yet. A device that was away, or one
    /// that polls because its live connection failed, takes the alert here. Nothing that fails or is slow
    /// here keeps the alert from the device: the next snapshot records it.
    /// </summary>
    private async Task RecordReachedAsync(
        NocturneDbContext db, string kind, IReadOnlyCollection<Guid> opened, CancellationToken ct)
    {
        if (opened.Count == 0)
            return;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(RecordReachedLimit);
        try
        {
            var unrecorded = await db.AlertDeliveries
                .Where(d => d.ChannelType == ChannelType.DeviceAction && d.Destination == kind
                    && (d.Status == "pending"
                        || (d.Status == "failed" && (d.LastError == DeviceActionProvider.NotConnected
                            || d.LastError == DeviceActionProvider.RateLimited)))
                    && opened.Contains(d.AlertInstance!.AlertExcursionId)
                    && (d.AlertInstance!.RenotifiedAt == null || d.CreatedAt >= d.AlertInstance!.RenotifiedAt))
                .Select(d => d.Id)
                .ToListAsync(limit.Token);
            foreach (var delivery in unrecorded)
                await _deliveries.MarkDeliveredAsync(delivery, null, null, limit.Token);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            _logger.LogWarning(ex, "Could not record that a {Kind} device took {Count} alerts", kind, opened.Count);
        }
    }

    /// <summary>
    /// The level of the latest send of <paramref name="excursion"/>, 0 before its first
    /// re-notification. A test fire goes to every channel, whatever its level.
    /// </summary>
    private static int LevelOf(AlertExcursionEntity excursion)
    {
        if (excursion.Instances.Any(i => i.IsTest))
        {
            return int.MaxValue;
        }

        var instance = excursion.Instances
            .Where(i => i.ResolvedAt == null)
            .OrderBy(i => i.TriggeredAt)
            .FirstOrDefault();
        return instance?.RenotifiedAt is null ? 0 : instance.RenotifyLevel;
    }

    private void Apply(
        ClientDeviceEntity entity,
        Guid subjectId,
        RegisterDeviceRequest request,
        string[] capabilities,
        Guid? grantId)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        entity.SubjectId = subjectId;
        entity.Kind = request.Kind;
        entity.Label = request.Label ?? entity.Label;
        entity.Capabilities = capabilities;
        entity.GrantId = grantId;
        entity.LastSeenAt = now;
        entity.UpdatedAt = now;
    }

    internal static ClientDeviceDto ToDto(ClientDeviceEntity e, string? appName = null) => new()
    {
        Id = e.Id,
        InstallId = e.InstallId,
        Kind = e.Kind,
        Label = e.Label,
        AppName = appName,
        LinkedToApp = e.GrantId is not null,
        Capabilities = [.. e.Capabilities],
        LastSeenAt = e.LastSeenAt,
        CreatedAt = e.CreatedAt,
    };
}
