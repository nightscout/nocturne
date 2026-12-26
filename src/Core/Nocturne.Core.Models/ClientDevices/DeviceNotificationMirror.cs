namespace Nocturne.Core.Models.ClientDevices;

/// <summary>
/// An in-app notification mirrored to a subject's registered devices, for a type whose template is
/// <see cref="NotificationTemplate.MirroredToDevices"/>. It carries every notice that
/// <see cref="Qualifies"/>, among them the warnings about a rule that cannot run; an alert that fires goes
/// through <c>device_action</c> instead.
/// </summary>
/// <remarks>
/// Sent to the connections of the subject that owns it and to the server's own relay group; the owning
/// <see cref="UserId"/> is included so a device mirrors only its own owner's notifications.
/// </remarks>
public class DeviceNotificationMirror
{
    /// <summary>The subject the notification belongs to — a device filters to its own owner.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>The notification to surface on the device.</summary>
    public InAppNotificationDto Notification { get; set; } = new();

    private static readonly HashSet<string> TitlesInAPersonsWords =
    [
        InAppNotificationType.AlertUnevaluable.ToWireString(),
        InAppNotificationType.AlertHeld.ToWireString(),
        InAppNotificationType.ExternalApp.ToWireString(),
        InAppNotificationType.ExternalOperator.ToWireString(),
    ];

    private static readonly HashSet<string> SubtitlesInAPersonsWords =
    [
        InAppNotificationType.MembershipRequested.ToWireString(),
        InAppNotificationType.ExternalApp.ToWireString(),
        InAppNotificationType.ExternalOperator.ToWireString(),
    ];

    /// <summary>
    /// Whether the title of a notice of this type is text a person wrote (the name of a rule, the title an
    /// app sent), which can look like a label key and is none.
    /// </summary>
    public static bool TitleIsAPersonsWords(string type) => TitlesInAPersonsWords.Contains(type);

    /// <summary>As <see cref="TitleIsAPersonsWords"/>, for the subtitle.</summary>
    public static bool SubtitleIsAPersonsWords(string type) => SubtitlesInAPersonsWords.Contains(type);

    /// <summary>
    /// Whether an in-app notification, in the text a device is sent, should mirror to devices: never one
    /// whose type is not mirrored (<paramref name="typeMirrored"/>, see
    /// <see cref="NotificationTemplate.MirroredToDevices"/>), never one whose title or subtitle is a label
    /// key (see <see cref="IsLabelKey"/>) in a field that does not hold a person's words,
    /// and only when it's worth interrupting: urgency <see cref="NotificationUrgency.Warn"/>+
    /// or an <see cref="NotificationCategory.Alert"/>/<see cref="NotificationCategory.ActionRequired"/> category.
    /// Bare informational notifications are not mirrored.
    /// </summary>
    public static bool Qualifies(InAppNotificationDto notification, bool typeMirrored)
        => typeMirrored
           && (TitleIsAPersonsWords(notification.Type) || !IsLabelKey(notification.Title))
           && (SubtitleIsAPersonsWords(notification.Type) || !IsLabelKey(notification.Subtitle))
           && (notification.Urgency >= NotificationUrgency.Warn
               || notification.Category is NotificationCategory.Alert or NotificationCategory.ActionRequired);

    /// <summary>
    /// Whether <paramref name="text"/> has the shape of a label key: lowercase letters, digits and
    /// underscores only, starting with a letter. The desktop app has no translations, so it must not show one.
    /// </summary>
    public static bool IsLabelKey(string? text)
    {
        if (string.IsNullOrEmpty(text) || text[0] is < 'a' or > 'z')
            return false;

        foreach (var c in text)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
                return false;
        }

        return true;
    }
}
