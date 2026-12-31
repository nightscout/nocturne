using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Notifications.External;

/// <summary>
/// Puts notices from senders outside Nocturne in the notification trays of a tenant's members, and
/// withdraws them. The operator and connected apps both send through here.
/// </summary>
/// <remarks>
/// A notice is <see cref="NotificationUrgency.Info"/> and
/// <see cref="NotificationCategory.Informational"/>, which <c>DeviceNotificationMirror.Qualifies</c>
/// does not mirror to a device: it stays in the tray, with no banner and no push. The one exception
/// is the operator's <see cref="ExternalNotificationUrgency.Warn"/>, stored as
/// <see cref="NotificationUrgency.Warn"/> and <see cref="NotificationCategory.Reminder"/>, which the
/// mirror sends to the member's registered devices like any other notification of that urgency. An
/// app's notice is always information (<see cref="ExternalNotificationSender.HighestUrgency"/>). The
/// only actions of a notice are
/// <c>navigate</c>, when it has a link, and <c>dismiss</c>, which the notification service runs as
/// built-in archives because no handler is registered for its type.
/// <para>
/// Each member's notice is claimed in <see cref="IExternalNotificationLedger"/> before it is created
/// so a key reaches a member once. A send that fails releases the claims it has not served, and a repeat
/// of the key serves those of a send that stopped (<see cref="ExternalNotificationLedger.ClaimBound"/>).
/// </para>
/// <para>
/// A member who muted the sender (<see cref="IExternalNoticeMutes"/>) gets no notice of it; their row says so
/// (<see cref="ExternalNotificationEntry.IsMuted"/>). The one exception is a reminder of the operator, which can be about
/// the account of the site, so it reaches whoever owns the site as it is sent
/// (<see cref="ExternalNotificationService.RemindsInSpiteOfAMute"/>).
/// </para>
/// <para>
/// The notices are written in a <see cref="TenantJobScope"/> for the tenant, which the operator's
/// request has none of; it reads as no one and returns only the notices it wrote.
/// </para>
/// </remarks>
public interface IExternalNotificationService
{
    /// <summary>
    /// Sends the notice to members of <paramref name="tenant"/>. <paramref name="grantingSubjectId"/> is, for an app,
    /// the member who granted it: the default audience, and whose owner or administrator role allows naming an
    /// audience. It is null for the operator.
    /// </summary>
    Task<ExternalNotificationOutcome<ExternalNotificationSendResult>> SendAsync(
        ExternalNotificationSender sender,
        TenantContext tenant,
        ExternalNotificationRequest request,
        Guid? grantingSubjectId,
        CancellationToken ct);

    /// <summary>
    /// Archives the notices of <paramref name="key"/> for every member that has one, as
    /// <see cref="NotificationArchiveReason.Withdrawn"/>. The key stays used: sending it again sends
    /// nothing.
    /// </summary>
    /// <remarks>
    /// For an app, <paramref name="grantingSubjectId"/> is the member who granted it, and null for the operator. As
    /// for a send, only an owner's or an administrator's app reaches the other members' notices; for anyone else's
    /// they are not there.
    /// </remarks>
    Task<ExternalNotificationOutcome<ExternalNotificationWithdrawResult>> WithdrawAsync(
        ExternalNotificationSender sender,
        TenantContext tenant,
        string key,
        Guid? grantingSubjectId,
        CancellationToken ct);
}

public sealed class ExternalNotificationService(
    IServiceScopeFactory scopes,
    IExternalNotificationLedger ledger,
    ITenantMembershipRepository memberships,
    ISubjectRepository subjects,
    TimeProvider clock,
    ILogger<ExternalNotificationService> logger) : IExternalNotificationService
{
    internal const string AuditEndpoint = "service:external-notifications";

    public const string Icon = "message-square";

    public async Task<ExternalNotificationOutcome<ExternalNotificationSendResult>> SendAsync(
        ExternalNotificationSender sender,
        TenantContext tenant,
        ExternalNotificationRequest request,
        Guid? grantingSubjectId,
        CancellationToken ct)
    {
        if (!tenant.IsActive)
            return Refused<ExternalNotificationSendResult>(ExternalNotificationRefusal.TenantInactive);

        var now = clock.GetUtcNow().UtcDateTime;
        if (ExternalNotificationRules.Validate(request, sender.LinkDomains, now, out var expiresAt) is { } invalid)
            return Refused<ExternalNotificationSendResult>(invalid);
        if (ExternalNotificationRules.ValidateUrgency(request.Urgency, sender.HighestUrgency, out var urgency) is { } notAllowed)
            return Refused<ExternalNotificationSendResult>(notAllowed);

        var people = await memberships.ListLivePeopleAsync(tenant.TenantId, now, ct);
        await using var scope = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
        var mutedBy = await scope.ServiceProvider.GetRequiredService<IExternalNoticeMuteRepository>()
            .GetMembersWhoMutedAsync(sender.KindName, sender.MuteId, ct);
        if (urgency >= ExternalNotificationUrgency.Warn)
            mutedBy = mutedBy.Except(people.Where(p => RemindsInSpiteOfAMute(sender.Kind, p)).Select(p => p.SubjectId)).ToHashSet();

        var audience = ResolveAudience(sender, request.Audience, grantingSubjectId, people);
        if (audience.Refusal is { } refusal)
            return Refused<ExternalNotificationSendResult>(refusal);

        var languages = await LanguagesAsync(request, audience.Recipients, ct);
        var claim = await ledger.ClaimAsync(
            sender, tenant.TenantId, request.Key, audience.Recipients, mutedBy, sender.DailyLimit, now, ct);
        if (claim.RetryAfter is { } retryAfter)
        {
            return Refused<ExternalNotificationSendResult>(new ExternalNotificationRefusal(
                StatusCodes.Status429TooManyRequests,
                "rate_limited",
                $"An app may send {sender.DailyLimit} new notices to a site in a day.",
                retryAfter));
        }

        var unserved = claim.Entries.Where(e => e is { IsNew: true, IsMuted: false }).Select(e => e.Id).ToHashSet();
        var results = new List<ExternalNotificationRecipient>();
        try
        {
            var notifications = scope.ServiceProvider.GetRequiredService<IInAppNotificationService>();
            var stored = scope.ServiceProvider.GetRequiredService<IInAppNotificationRepository>();

            foreach (var entry in audience.Recipients.Join(claim.Entries, r => r, e => e.SubjectId, (_, e) => e))
            {
                if (entry.IsMuted)
                {
                    results.Add(Muted(entry));
                    continue;
                }

                results.Add(entry.IsNew
                    ? await CreateAsync(notifications, stored, sender, tenant, request, languages.GetValueOrDefault(entry.SubjectId), urgency, expiresAt, entry, ct)
                    : await ExistingAsync(stored, entry, ct));
                unserved.Remove(entry.Id);
            }
        }
        catch
        {
            await ReleaseAsync(unserved);
            throw;
        }

        return ExternalNotificationOutcome<ExternalNotificationSendResult>.Done(
            new ExternalNotificationSendResult(
                results.Count(r => r.Status != ExternalNotificationDelivery.Muted), results));
    }

    public async Task<ExternalNotificationOutcome<ExternalNotificationWithdrawResult>> WithdrawAsync(
        ExternalNotificationSender sender,
        TenantContext tenant,
        string key,
        Guid? grantingSubjectId,
        CancellationToken ct)
    {
        if (!ExternalNotificationRules.IsValidKey(key))
        {
            return Refused<ExternalNotificationWithdrawResult>(ExternalNotificationRefusal.BadRequest(
                "invalid_key",
                $"The key must be 1 to {ExternalNotificationRules.MaxKeyLength} letters, digits, '.', '_', ':' or '-'."));
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var entries = await ledger.ListAsync(sender, tenant.TenantId, key, ct);
        if (sender.Kind == ExternalSenderKind.App && entries.Any(e => e.SubjectId != grantingSubjectId))
        {
            var people = await memberships.ListLivePeopleAsync(tenant.TenantId, now, ct);
            if (!ReachesOtherMembers(people.FirstOrDefault(p => p.SubjectId == grantingSubjectId)))
                entries = [.. entries.Where(e => e.SubjectId == grantingSubjectId)];
        }

        if (entries.Count == 0)
        {
            return Refused<ExternalNotificationWithdrawResult>(new ExternalNotificationRefusal(
                StatusCodes.Status404NotFound, "unknown_key", "This sender sent no notice with this key to this site."));
        }

        await using var scope = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
        var notifications = scope.ServiceProvider.GetRequiredService<IInAppNotificationService>();

        var withdrawn = 0;
        foreach (var entry in entries.Where(e => e.WithdrawnAt is null))
        {
            if (entry.NotificationId is { } notificationId)
            {
                await notifications.ArchiveNotificationAsync(
                    notificationId, NotificationArchiveReason.Withdrawn, entry.SubjectId.ToString(), ct);
            }

            // One held back by a mute is marked too, so that the key reaches no one else, and was taken from no one.
            if (await ledger.MarkWithdrawnAsync(entry.Id, now, ct) && !entry.IsMuted)
                withdrawn++;
        }

        logger.LogInformation(
            "{SenderKind} {SenderId} withdrew notice {Key} from {Count} members of tenant {TenantId}",
            sender.KindName, sender.Id, key, withdrawn, tenant.TenantId);

        return ExternalNotificationOutcome<ExternalNotificationWithdrawResult>.Done(
            new ExternalNotificationWithdrawResult(withdrawn));
    }

    private static (IReadOnlyList<Guid> Recipients, ExternalNotificationRefusal? Refusal) ResolveAudience(
        ExternalNotificationSender sender,
        ExternalNotificationAudience? audience,
        Guid? grantingSubjectId,
        IReadOnlyList<TenantMemberRecord> people)
    {
        if (sender.Kind == ExternalSenderKind.Operator && audience is null)
        {
            return ([], ExternalNotificationRefusal.BadRequest(
                "audience_required", "Name the audience: owners or members."));
        }

        if (sender.Kind == ExternalSenderKind.App)
        {
            var granter = people.FirstOrDefault(p => p.SubjectId == grantingSubjectId);
            if (audience is null)
                return (granter is null ? [] : [granter.SubjectId], null);

            if (!ReachesOtherMembers(granter))
            {
                return ([], new ExternalNotificationRefusal(
                    StatusCodes.Status403Forbidden,
                    "audience_not_allowed",
                    "Only an app that an owner or an administrator connected may send to the owners or the members."));
            }
        }

        var recipients = audience == ExternalNotificationAudience.Owners
            ? people.Where(p => p.IsOwner)
            : people;
        return (recipients.Select(p => p.SubjectId).Distinct().ToList(), null);
    }

    /// <summary>Runs after a failure, which a failed release does not replace: the claims then lapse by their bound.</summary>
    private async Task ReleaseAsync(IReadOnlyCollection<Guid> unserved)
    {
        try
        {
            await ledger.ReleaseAsync(unserved, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not release {Count} claims of a notice that failed", unserved.Count);
        }
    }

    /// <summary>The language each recipient set, read only for a notice that has more than one.</summary>
    private async Task<Dictionary<Guid, string?>> LanguagesAsync(
        ExternalNotificationRequest request, IReadOnlyList<Guid> recipients, CancellationToken ct)
    {
        LocalizedText?[] texts = [request.Title, request.Body, request.Link?.Label];
        if (recipients.Count == 0 || texts.All(t => t is null or { Plain: not null }))
            return [];

        return (await subjects.GetManyAsync(recipients, ct)).ToDictionary(s => s.Id, s => s.PreferredLanguage);
    }

    /// <summary>Whether an app <paramref name="granter"/> connected reaches members other than them.</summary>
    internal static bool ReachesOtherMembers(TenantMemberRecord? granter) =>
        granter is not null
        && TenantOwnership.HoldsAnyOf(granter.SubjectKind, granter.Roles.Select(r => r.Slug), RoleSeeds.Owner, RoleSeeds.Admin);

    /// <summary>Whether a notice of <see cref="ExternalNotificationUrgency.Warn"/> or higher reaches a member who muted its sender.</summary>
    internal static bool RemindsInSpiteOfAMute(ExternalSenderKind sender, TenantMemberRecord member) =>
        sender == ExternalSenderKind.Operator && member.IsOwner;

    private async Task<ExternalNotificationRecipient> CreateAsync(
        IInAppNotificationService notifications,
        IInAppNotificationRepository stored,
        ExternalNotificationSender sender,
        TenantContext tenant,
        ExternalNotificationRequest request,
        string? language,
        ExternalNotificationUrgency urgency,
        DateTime expiresAt,
        ExternalNotificationEntry entry,
        CancellationToken ct)
    {
        if (!await ledger.RenewAsync(entry.Id, clock.GetUtcNow().UtcDateTime, ct))
            return new ExternalNotificationRecipient(entry.SubjectId, ExternalNotificationDelivery.Created, null);

        var userId = entry.SubjectId.ToString();
        var (category, storedUrgency) = Presentation(urgency);

        // An earlier send can have stored the notice and stopped before it recorded it.
        var createdId = (await stored.GetActiveBySourceAsync(userId, sender.NotificationSource, ct))
            .FirstOrDefault(n => n.SourceId == request.Key)?.Id;
        createdId ??= (await notifications.CreateNotificationAsync(
            userId: userId,
            type: sender.NotificationType,
            title: request.Title.For(language),
            category: category,
            urgency: storedUrgency,
            icon: Icon,
            source: sender.NotificationSource,
            subtitle: request.Body.For(language),
            sourceId: request.Key,
            actions: Actions(request.Link, language),
            resolutionConditions: new ResolutionConditions { ExpiresAt = expiresAt },
            metadata: Metadata(sender, request.Link, language),
            cancellationToken: ct)).Id;

        if (!await ledger.RecordNotificationAsync(entry.Id, createdId.Value, CancellationToken.None))
        {
            await notifications.ArchiveNotificationAsync(
                createdId.Value, NotificationArchiveReason.Withdrawn, userId, CancellationToken.None);
        }

        logger.LogInformation(
            "{SenderKind} {SenderId} sent notice {Key} to a member of tenant {TenantId}",
            sender.KindName, sender.Id, request.Key, tenant.TenantId);

        return new ExternalNotificationRecipient(entry.SubjectId, ExternalNotificationDelivery.Created, createdId);
    }

    /// <summary>
    /// A row an earlier send claimed. Its notification is reported while it exists, archived or not;
    /// a claim still being created by a concurrent send has no notification yet and is reported as created.
    /// </summary>
    private static async Task<ExternalNotificationRecipient> ExistingAsync(
        IInAppNotificationRepository stored, ExternalNotificationEntry entry, CancellationToken ct)
    {
        if (entry.NotificationId is not { } notificationId)
            return new ExternalNotificationRecipient(entry.SubjectId, ExternalNotificationDelivery.Created, null);

        return await stored.GetByIdAsync(notificationId, ct) is null
            ? new ExternalNotificationRecipient(entry.SubjectId, ExternalNotificationDelivery.AlreadySent, null)
            : new ExternalNotificationRecipient(entry.SubjectId, ExternalNotificationDelivery.Created, notificationId);
    }

    /// <summary>
    /// The category and urgency a notice is stored with. A reminder is
    /// <see cref="NotificationCategory.Reminder"/>, not <see cref="NotificationCategory.ActionRequired"/>
    /// or <see cref="NotificationCategory.Alert"/>: nothing in Nocturne resolves it, and it is no alarm.
    /// </summary>
    internal static (NotificationCategory Category, NotificationUrgency Urgency) Presentation(
        ExternalNotificationUrgency urgency) => urgency switch
        {
            ExternalNotificationUrgency.Warn => (NotificationCategory.Reminder, NotificationUrgency.Warn),
            _ => (NotificationCategory.Informational, NotificationUrgency.Info),
        };

    private static List<NotificationActionDto> Actions(ExternalNotificationLink? link, string? language)
    {
        var actions = new List<NotificationActionDto>();
        if (link is not null)
            actions.Add(new NotificationActionDto { ActionId = NotificationActionId.Navigate.ToWireString(), Label = link.Label.For(language), Variant = "default" });
        actions.Add(new NotificationActionDto { ActionId = NotificationActionId.Dismiss.ToWireString(), Label = NotificationLabel.Dismiss.ToWireString(), Variant = "outline" });
        return actions;
    }

    private static Dictionary<string, object> Metadata(ExternalNotificationSender sender, ExternalNotificationLink? link, string? language)
    {
        var metadata = new Dictionary<string, object>
        {
            [ExternalNotificationSender.SenderKindKey] = sender.KindName,
            [ExternalNotificationSender.SenderNameKey] = sender.Name,
        };
        if (link is not null)
        {
            metadata[ExternalNotificationSender.LinkUrlKey] = link.Url;
            metadata[ExternalNotificationSender.LinkLabelKey] = link.Label.For(language);
        }

        return metadata;
    }

    private static ExternalNotificationRecipient Muted(ExternalNotificationEntry entry) =>
        new(entry.SubjectId, ExternalNotificationDelivery.Muted, null);

    private static ExternalNotificationOutcome<T> Refused<T>(ExternalNotificationRefusal refusal) where T : class =>
        ExternalNotificationOutcome<T>.Refused(refusal);
}
