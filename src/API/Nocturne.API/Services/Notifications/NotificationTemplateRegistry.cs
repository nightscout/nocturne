using Nocturne.Core.Models;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// Registry that maps notification types to their default <see cref="NotificationTemplate"/>
/// (title, message, action labels, icons, etc.). Templates are registered at startup by
/// <see cref="NotificationTemplates.BuiltInNotificationTemplates"/>.
/// </summary>
public interface INotificationTemplateRegistry
{
    /// <summary>Returns the template for the specified notification type, or <see langword="null"/> if not registered.</summary>
    NotificationTemplate? GetTemplate(InAppNotificationType type);
}

public static class NotificationTemplateRegistryExtensions
{
    /// <summary>
    /// The template of a wire type read back from a stored row or a bell mute, or null when no
    /// <see cref="InAppNotificationType"/> member names it or none is registered.
    /// </summary>
    public static NotificationTemplate? GetStoredTemplate(this INotificationTemplateRegistry registry, string storedType) =>
        EnumWireNames<InAppNotificationType>.Parse(storedType) is { } type ? registry.GetTemplate(type) : null;
}

/// <summary>
/// Default in-memory implementation of <see cref="INotificationTemplateRegistry"/>.
/// Templates are keyed by <see cref="NotificationTemplate.Type"/> and registered via <see cref="Register"/>.
/// </summary>
/// <seealso cref="INotificationTemplateRegistry"/>
public class NotificationTemplateRegistry : INotificationTemplateRegistry
{
    private readonly Dictionary<InAppNotificationType, NotificationTemplate> _templates = new();

    public IReadOnlyCollection<NotificationTemplate> Templates => _templates.Values;

    public void Register(NotificationTemplate template)
    {
        if (!_templates.TryAdd(template.Type, template))
            throw new InvalidOperationException($"A template for '{template.Type.ToWireString()}' is already registered.");
    }

    public NotificationTemplate? GetTemplate(InAppNotificationType type)
    {
        return _templates.GetValueOrDefault(type);
    }
}
