using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>Why a notification type always shows in the bell, so no member can turn it off there.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlwaysInBellReason>))]
public enum AlwaysInBellReason
{
    /// <summary>A missed notice of this type can leave the person monitored without an alert.</summary>
    Safety,

    /// <summary>The in-app channel of each alert rule decides whether the rule's alerts reach a member.</summary>
    AlertRuleChannel,
}

/// <summary>Whether one notification type shows in the calling member's bell, and whether they can change that.</summary>
/// <param name="Type">The notification type.</param>
/// <param name="Category">The category of the type's template, which the settings group by.</param>
/// <param name="AlwaysInBell">Why the type cannot be turned off, or null when the member can turn it off.</param>
/// <param name="ShownInBell">Whether the member's bell shows notifications of this type.</param>
public sealed record NotificationBellSetting(
    [property: Required] InAppNotificationType Type,
    [property: Required] NotificationCategory Category,
    AlwaysInBellReason? AlwaysInBell,
    [property: Required] bool ShownInBell);

/// <summary>Whether the calling member's bell shows one notification type.</summary>
public sealed record SetNotificationBellRequest(
    [property: Required] InAppNotificationType Type,
    [property: Required] bool ShownInBell);
