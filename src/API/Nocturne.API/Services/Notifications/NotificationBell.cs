using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// Which notification types each member's bell shows. A member turns off any type whose template has no
/// <see cref="NotificationTemplate.AlwaysInBell"/>; a type that has one shows whatever is stored.
/// </summary>
public interface INotificationBell
{
    /// <summary>Every notification type, with whether the member's bell shows it and whether they can change that.</summary>
    Task<IReadOnlyList<NotificationBellSetting>> GetSettingsAsync(Guid subjectId, CancellationToken cancellationToken = default);

    /// <summary>Turns <paramref name="type"/> on or off in the member's bell.</summary>
    /// <returns>False, with nothing stored, when the type always shows.</returns>
    Task<bool> SetShownInBellAsync(
        Guid subjectId,
        InAppNotificationType type,
        bool shownInBell,
        CancellationToken cancellationToken = default);

    /// <summary>Whether the bell of the subject <paramref name="userId"/> names shows a notification of a wire type.</summary>
    Task<Func<string, bool>> ForRecipientAsync(string userId, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class NotificationBell(
    INotificationBellMuteRepository mutes,
    INotificationTemplateRegistry templates) : INotificationBell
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
                    template.AlwaysInBell is not null || !muted.Contains(template.Type));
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

        await mutes.SetMutedAsync(subjectId, template.Type, !shownInBell, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task<Func<string, bool>> ForRecipientAsync(string userId, CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(userId, out var subjectId))
            return _ => true;

        var muted = await mutes.GetMutedTypesAsync(subjectId, cancellationToken);
        if (muted.Count == 0)
            return _ => true;

        return type => !muted.Contains(type) || templates.GetTemplate(type)?.AlwaysInBell is not null;
    }

    private NotificationTemplate TemplateOf(InAppNotificationType type) =>
        templates.GetTemplate(type.ToWireString())
        ?? throw new InvalidOperationException($"No template is registered for '{type.ToWireString()}'.");
}
