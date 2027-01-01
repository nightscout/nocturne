namespace Nocturne.Core.Models;

/// <summary>
/// The metadata keys a <see cref="NotificationLabel"/> takes its values from. A notification built
/// from values stores the label as its title or subtitle and each value here, unformatted, so every
/// client words and formats it for its own reader: text as it is, a number as a number and an
/// instant as Unix milliseconds. A client that finds a value missing words the label without it.
/// </summary>
public static class NotificationParameters
{
    /// <summary>Who asks to join, for <see cref="NotificationLabel.MembershipRequested"/>.</summary>
    public const string RequesterName = "requesterName";

    /// <summary>The food to confirm, for <see cref="NotificationLabel.MealMatchSuggested"/>.</summary>
    public const string FoodName = "foodName";

    /// <summary>When the food was eaten, in Unix milliseconds, for <see cref="NotificationLabel.MealMatchSuggested"/>.</summary>
    public const string CarbIntakeMills = "carbIntakeMills";

    /// <summary>The meal the food was logged under, for <see cref="NotificationLabel.MealMatchSuggestedSubtitle"/>.</summary>
    public const string MealName = "mealName";

    /// <summary>The grams of carbs logged, for <see cref="NotificationLabel.MealMatchSuggestedSubtitle"/>. Absent when they are unknown.</summary>
    public const string FoodEntryCarbs = "foodEntryCarbs";

    /// <summary>The minutes from an alert's start to its end, for <see cref="NotificationLabel.AlertResolvedAfterSubtitle"/>.</summary>
    public const string ResolvedAfterMinutes = "resolvedAfterMinutes";

    /// <summary>The label of the API key, for each subtitle of <see cref="NotificationLabel.ApiKeyInRecords"/>.</summary>
    public const string KeyName = "keyName";

    /// <summary>How many requests were refused, for <see cref="NotificationLabel.KeyRefusedSubtitle"/>.</summary>
    public const string RefusedCount = "refusedCount";

    /// <summary>
    /// Who sent the refused keys, the latest first, for <see cref="NotificationLabel.KeyRefusedSubtitle"/>.
    /// Each has a <c>count</c>, a <c>key</c> (<see cref="RefusedKeyKind"/>), and an <c>address</c>, an
    /// <c>app</c> and the key's <c>label</c>, null when not known.
    /// </summary>
    public const string RefusedKeys = "refusedKeys";

    /// <summary>Whether a request of <see cref="RefusedCount"/> sent the key of a paused member, whom another key does not help.</summary>
    public const string RefusedPausedMember = "refusedPausedMember";

    /// <summary>Whether every request of <see cref="RefusedCount"/> sent the key of a paused member.</summary>
    public const string RefusedOnlyPausedMembers = "refusedOnlyPausedMembers";

    /// <summary>The brand name of the connector, for a <see cref="InAppNotificationType.ConnectorInsulinUnread"/> or a
    /// <see cref="InAppNotificationType.ConnectorSignInNeeded"/> notice.</summary>
    public const string ConnectorName = "connectorName";

    /// <summary>The number of doses left out, for <see cref="NotificationLabel.DosesUnread"/>.</summary>
    public const string UnreadCount = "unreadCount";

    /// <summary>The program left out, for <see cref="NotificationLabel.BasalProgramUnreadSubtitle"/>.</summary>
    public const string BasalProgramName = "basalProgramName";

    /// <summary>
    /// Whether an earlier version of the program stays in use, for <see cref="NotificationLabel.BasalProgramUnreadSubtitle"/>.
    /// </summary>
    public const string KeepsEarlierVersion = "keepsEarlierVersion";
}
