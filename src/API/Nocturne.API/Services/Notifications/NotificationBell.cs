using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// Which notification types each member's bell shows. A member turns off any type whose template has no
/// <see cref="NotificationTemplate.AlwaysInBell"/>; a type that has one shows whatever is stored.
/// </summary>
public interface INotificationBell
{
    /// <summary>Every notification type, with whether the member's bell shows it and whether they can change that.</summary>
    Task<IReadOnlyList<NotificationBellSetting>> GetSettingsAsync(Guid subjectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Turns <paramref name="type"/> on or off in the member's bell, and sends the member's active notifications
    /// of that type again with the new flag, so every open tab and device of theirs follows.
    /// </summary>
    /// <returns>False, with nothing stored or sent, when the type always shows.</returns>
    Task<bool> SetShownInBellAsync(
        Guid subjectId,
        InAppNotificationType type,
        bool shownInBell,
        CancellationToken cancellationToken = default);

    /// <summary>The wire types the bell of the subject <paramref name="userId"/> names hides: the types its member turned off, bar those that always show.</summary>
    Task<IReadOnlySet<string>> HiddenTypesAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>Whether the bell of the subject <paramref name="userId"/> names shows a notification of a wire type.</summary>
    Task<Func<string, bool>> ForRecipientAsync(string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="ForRecipientAsync"/> for one notification. A type that always shows is answered from its
    /// template, without reading the member's switches, so a failed read cannot hold back a safety notice.
    /// </summary>
    Task<bool> ShowsAsync(string userId, string type, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class NotificationBell(
    INotificationBellMuteRepository mutes,
    INotificationTemplateRegistry templates,
    IInAppNotificationRepository notifications,
    ISignalRBroadcastService broadcast,
    ILogger<NotificationBell> logger) : INotificationBell
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<NotificationBellSetting>> GetSettingsAsync(
        Guid subjectId,
        CancellationToken cancellationToken = default)
    {
        var muted = await mutes.GetMutedTypesAsync(subjectId, cancellationToken);
        return
        [
            .. Enum.GetValues<InAppNotificationType>().Select(type =>
            {
                var template = TemplateOf(type);
                return new NotificationBellSetting(
                    type,
                    template.Category,
                    template.AlwaysInBell,
                    template.AlwaysInBell is not null || !muted.Contains(type.ToWireString()));
            }),
        ];
    }

    /// <inheritdoc />
    public async Task<bool> SetShownInBellAsync(
        Guid subjectId,
        InAppNotificationType type,
        bool shownInBell,
        CancellationToken cancellationToken = default)
    {
        var template = TemplateOf(type);
        if (template.AlwaysInBell is not null)
            return false;

        var wireType = type.ToWireString();
        await mutes.SetMutedAsync(subjectId, wireType, !shownInBell, cancellationToken);

        var userId = subjectId.ToString();
        foreach (var notification in await ActiveNotificationsAsync(userId, wireType, cancellationToken))
        {
            if (notification.Type == wireType)
                await broadcast.BroadcastNotificationUpdatedAsync(
                    userId, notification.ToDto(shownInBell, template.RaisedOnDevice));
        }

        return true;
    }

    /// <summary>
    /// The member's active notifications, or none when the read fails: the switch is stored by then, and
    /// their tabs take the new flag on their next load.
    /// </summary>
    private async Task<IReadOnlyList<InAppNotification>> ActiveNotificationsAsync(
        string userId,
        string type,
        CancellationToken cancellationToken)
    {
        try
        {
            return await notifications.GetActiveAsync(userId, cancellationToken);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "The bell switch for {NotificationType} is stored, but its active notifications were not sent again", type);
            return [];
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> HiddenTypesAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(userId, out var subjectId))
            return new HashSet<string>();

        var muted = await mutes.GetMutedTypesAsync(subjectId, cancellationToken);
        return muted.Where(type => templates.GetStoredTemplate(type)?.AlwaysInBell is null).ToHashSet();
    }

    /// <inheritdoc />
    public async Task<Func<string, bool>> ForRecipientAsync(string userId, CancellationToken cancellationToken = default)
    {
        var hidden = await HiddenTypesAsync(userId, cancellationToken);
        return type => !hidden.Contains(type);
    }

    /// <inheritdoc />
    public async Task<bool> ShowsAsync(string userId, string type, CancellationToken cancellationToken = default) =>
        templates.GetStoredTemplate(type)?.AlwaysInBell is not null
        || (await ForRecipientAsync(userId, cancellationToken))(type);

    private NotificationTemplate TemplateOf(InAppNotificationType type) =>
        templates.GetTemplate(type)
        ?? throw new InvalidOperationException($"No template is registered for '{type.ToWireString()}'.");
}
