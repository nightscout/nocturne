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

    /// <summary>The grams of carbs logged, for <see cref="NotificationLabel.MealMatchSuggestedSubtitle"/>.</summary>
    public const string FoodEntryCarbs = "foodEntryCarbs";

    /// <summary>The minutes from an alert's start to its end, for <see cref="NotificationLabel.AlertResolvedAfterSubtitle"/>.</summary>
    public const string ResolvedAfterMinutes = "resolvedAfterMinutes";

    /// <summary>The brand name of the connector, for <see cref="NotificationLabel.ConnectorSignInNeeded"/> and
    /// <see cref="NotificationLabel.ConnectorSignInExpiring"/>.</summary>
    public const string ConnectorName = "connectorName";

    /// <summary>When the sign-in ends, in Unix milliseconds, for <see cref="NotificationLabel.ConnectorSignInExpiringSubtitle"/>.</summary>
    public const string SignInExpiresMills = "signInExpiresMills";
}
