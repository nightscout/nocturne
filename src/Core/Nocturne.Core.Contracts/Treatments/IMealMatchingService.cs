using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// Service for matching connector food entries to treatments.
/// </summary>
/// <seealso cref="IConnectorFoodEntryService"/>
/// <seealso cref="ITreatmentFoodService"/>
/// <seealso cref="Notifications.IInAppNotificationService"/>
public interface IMealMatchingService
{
    /// <summary>
    /// Process newly imported food entries and create match notifications.
    /// </summary>
    Task ProcessNewFoodEntriesAsync(string userId, IEnumerable<Guid> foodEntryIds, CancellationToken ct = default);

    /// <summary>
    /// Dismiss a match, marking the pending food entry as standalone
    /// </summary>
    /// <returns>
    /// What the dismiss did. See <see cref="IConnectorFoodEntryRepository.DismissAsync"/> for the outcomes.
    /// </returns>
    Task<DismissMatchOutcome> DismissMatchAsync(Guid foodEntryId, CancellationToken ct = default);

    /// <summary>
    /// Withdraws any live match suggestion for a food entry that no longer exists upstream.
    /// </summary>
    Task WithdrawSuggestionAsync(string userId, Guid foodEntryId, CancellationToken ct = default);

    /// <summary>
    /// <see cref="WithdrawSuggestionAsync"/> for many entries, most of which have none: it reads the user's active
    /// suggestions once.
    /// </summary>
    Task WithdrawSuggestionsAsync(string userId, IReadOnlyCollection<Guid> foodEntryIds, CancellationToken ct = default);

    /// <summary>
    /// Get suggested matches for pending food entries in a date range
    /// </summary>
    /// <param name="settings">The tenant's matching settings, which decide what pairs: its window and tolerances.</param>
    /// <param name="from">Start of date range</param>
    /// <param name="to">End of date range</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>List of suggested matches with scores</returns>
    Task<IReadOnlyList<SuggestedMealMatchResult>> GetSuggestionsAsync(MyFitnessPalMatchingSettings settings, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
}

/// <summary>
/// A suggested meal match pairing a connector food entry with a carb intake.
/// </summary>
/// <param name="FoodEntryId">The ID of the pending <see cref="ConnectorFoodEntry"/>.</param>
/// <param name="FoodName">Individual food item name, if available.</param>
/// <param name="MealName">Meal name from the connector, if available.</param>
/// <param name="Carbs">Carbohydrate amount in grams from the food entry, or null when unknown, which matches by time only.</param>
/// <param name="ConsumedAt">When the food was consumed according to the connector.</param>
/// <param name="CarbIntakeId">The ID of the candidate matching carb intake.</param>
/// <param name="CarbIntakeCarbs">Carbohydrate amount in grams recorded on the carb intake.</param>
/// <param name="CarbIntakeMills">Carb intake timestamp in Unix milliseconds.</param>
/// <param name="MatchScore">Computed match score (higher is a better match).</param>
public record SuggestedMealMatchResult(
    Guid FoodEntryId,
    string? FoodName,
    string? MealName,
    decimal? Carbs,
    DateTimeOffset ConsumedAt,
    Guid CarbIntakeId,
    decimal CarbIntakeCarbs,
    long CarbIntakeMills,
    double MatchScore
);
