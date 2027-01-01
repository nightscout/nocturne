using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Notifications;

/// <summary>What a credential's run of a notification action does.</summary>
public enum NotificationActionGrant
{
    /// <summary>The action is dispatched through <see cref="IInAppNotificationService.ExecuteActionAsync"/>.</summary>
    Run,

    /// <summary>The notification is only archived, with <see cref="NotificationActionAdmission.ArchiveReason"/>.</summary>
    Archive,

    /// <summary>The action is refused for <see cref="NotificationActionAdmission.RefusedScope"/>.</summary>
    Refused,
}

public readonly record struct NotificationActionAdmission(
    NotificationActionGrant Grant,
    NotificationArchiveReason? ArchiveReason = null,
    string? RefusedScope = null);

/// <summary>
/// The one rule for which actions on an in-app notification a credential can run, and what each is
/// labelled for it. <see cref="IInAppNotificationService.ExecuteActionAsync"/> admits every run
/// through <see cref="Admit"/> where it loads the notification, and every read that hands a client a
/// notification's actions serves them through
/// <see cref="ServeAsync(AlertAcknowledgementAuthority, IReadOnlyList{InAppNotificationDto}, CancellationToken)"/>,
/// so a client is never shown an action the server would refuse it.
/// </summary>
/// <remarks>
/// <para>
/// A caller with neither <see cref="Scope.AlertsReadWrite"/> nor <see cref="Scope.DeviceNotify"/>, the
/// action endpoint's gate, runs nothing. With <see cref="Scope.DeviceNotify"/> alone, a caller runs any
/// action on an <c>alert.firing</c> notification and only <c>dismiss</c> on another type, where
/// <c>dismiss</c> is the archive and reaches no handler: the handlers write their own domains, and
/// <c>device.notify</c> reaches none of them but the alert's.
/// </para>
/// <para>
/// A handler's <see cref="INotificationActionHandler.RequiredScope"/> is checked for every caller the
/// first rules let through.
/// </para>
/// <para>
/// An <c>ack</c> is labelled <see cref="NotificationLabel.Acknowledge"/> or
/// <see cref="NotificationLabel.MuteForMe"/> by <see cref="IAlertAcknowledgementService.AcknowledgesForEveryoneAsync"/>,
/// the decision the acknowledgement itself applies. An alert screen that may not answer an alert
/// (<see cref="IAlertAcknowledgementService.IsScreenThatOnlyShowsAsync"/>) is served none.
/// </para>
/// </remarks>
public sealed class NotificationActionAccess(
    NotificationActionHandlerTable handlers,
    IAlertAcknowledgementService acknowledgementService,
    ITenantAccessor tenantAccessor)
{
    public static NotificationActionAdmission Admit(
        AlertAcknowledgementAuthority caller,
        string type,
        string actionId,
        INotificationActionHandler? handler)
    {
        var action = actionId.ParseNotificationActionId();

        if (!Scope.Satisfies(caller.GrantedScopes, Scope.AlertsReadWrite))
        {
            if (!Scope.Satisfies(caller.GrantedScopes, Scope.DeviceNotify))
                return new(NotificationActionGrant.Refused, RefusedScope: Scope.AlertsReadWrite);

            if (action == NotificationActionId.Dismiss)
                return new(NotificationActionGrant.Archive, NotificationArchiveReason.Dismissed);

            if (type != InAppNotificationType.AlertFiring.ToWireString())
                return new(NotificationActionGrant.Refused, RefusedScope: Scope.AlertsReadWrite);
        }

        if (handler?.RequiredScope(actionId) is { } required
            && !Scope.Satisfies(caller.GrantedScopes, required))
        {
            return action.BuiltInArchive() is { } reason
                ? new(NotificationActionGrant.Archive, reason)
                : new(NotificationActionGrant.Refused, RefusedScope: required);
        }

        return new(NotificationActionGrant.Run);
    }

    /// <summary>
    /// Copies of <paramref name="notifications"/> that carry only the actions <paramref name="caller"/>
    /// can run, and those that open something in the client (<see cref="NotificationDestinations.Of"/>),
    /// each with its destination and the label it has for the caller.
    /// </summary>
    public async Task<List<InAppNotificationDto>> ServeAsync(
        AlertAcknowledgementAuthority caller,
        IReadOnlyList<InAppNotificationDto> notifications,
        CancellationToken ct)
    {
        NotificationLabel? ackLabel = null;
        bool? onlyShows = null;
        var served = new List<InAppNotificationDto>(notifications.Count);

        foreach (var notification in notifications)
        {
            var copy = notification.WithoutActions();
            foreach (var action in LinksFromMetadata(caller, notification).Concat(notification.Actions).DistinctBy(a => a.ActionId))
            {
                var id = action.ActionId.ParseNotificationActionId();
                var destination = NotificationDestinations.Of(notification.Type, id);
                if (destination is null
                    && Admit(caller, notification.Type, action.ActionId, handlers.For(notification.Type)).Grant
                        == NotificationActionGrant.Refused)
                {
                    continue;
                }

                if (id == NotificationActionId.Ack)
                {
                    if (onlyShows ??= await acknowledgementService.IsScreenThatOnlyShowsAsync(tenantAccessor.TenantId, caller, ct))
                        continue;
                    ackLabel ??= await acknowledgementService.AcknowledgesForEveryoneAsync(
                        tenantAccessor.TenantId, caller, ct)
                        ? NotificationLabel.Acknowledge
                        : NotificationLabel.MuteForMe;
                    copy.Actions.Add(Served(action, ackLabel.Value.ToWireString(), destination));
                }
                else
                {
                    copy.Actions.Add(Served(action, action.Label, destination));
                }
            }

            served.Add(copy);
        }

        return served;
    }

    /// <inheritdoc cref="ServeAsync(AlertAcknowledgementAuthority, IReadOnlyList{InAppNotificationDto}, CancellationToken)"/>
    public async Task<InAppNotificationDto> ServeAsync(
        AlertAcknowledgementAuthority caller,
        InAppNotificationDto notification,
        CancellationToken ct) =>
        (await ServeAsync(caller, [notification], ct))[0];

    /// <summary>
    /// The link to the rule or the team a notification's metadata names, for a caller who can open it.
    /// </summary>
    private static IEnumerable<NotificationActionDto> LinksFromMetadata(
        AlertAcknowledgementAuthority caller, InAppNotificationDto notification)
    {
        if (Names(NotificationDestinations.AlertRuleIdKey, NotificationActionId.OpenRule)
            && Scope.Satisfies(caller.GrantedScopes, Scope.AlertsRead))
        {
            yield return Link(NotificationActionId.OpenRule, NotificationLabel.EditAlert);
        }

        if (Names(NotificationDestinations.TeamIdKey, NotificationActionId.OpenTeam))
            yield return Link(NotificationActionId.OpenTeam, NotificationLabel.OpenTeam);

        bool Names(string key, NotificationActionId action) =>
            NotificationDestinations.Of(notification.Type, action) is not null
            && !string.IsNullOrEmpty(notification.Metadata?.GetValueOrDefault(key)?.ToString());

        static NotificationActionDto Link(NotificationActionId action, NotificationLabel label) =>
            new() { ActionId = action.ToWireString(), Label = label.ToWireString(), Variant = "outline" };
    }

    private static NotificationActionDto Served(
        NotificationActionDto action, string label, NotificationDestination? destination) => new()
        {
            ActionId = action.ActionId,
            Label = label,
            Destination = destination,
            Icon = action.Icon,
            Variant = action.Variant,
        };
}
