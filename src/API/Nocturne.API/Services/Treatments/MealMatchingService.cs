using System.Globalization;
using Nocturne.API.Services.Profiles;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Matches connector food entries (primarily from MyFitnessPal) to existing carb intake records
/// within a configurable time window, linking them through <see cref="IConnectorFoodEntryRepository"/>. Raises
/// an in-app notification for new matches so users can review auto-linked meals.
/// </summary>
/// <seealso cref="IMealMatchingService"/>
public class MealMatchingService : IMealMatchingService
{
    /// <summary>
    /// The suggestions one food entry gets: the best of its matches. Without it the answer grows with food entries
    /// times carb intakes, when many of each lie at one time.
    /// </summary>
    internal const int MaxSuggestionsPerEntry = 20;

    /// <summary>Cap on carb intake records pulled per matching window.</summary>
    private const int CandidateLimit = 1000;

    /// <summary>The suggestion metadata key for the food entry's time, which says whether the entry moved since.</summary>
    private const string ConsumedAtMillsKey = "consumedAtMills";

    private readonly IConnectorFoodEntryRepository _foodEntryRepository;
    private readonly ICarbIntakeRepository _carbIntakeRepository;
    private readonly IInAppNotificationService _notificationService;
    private readonly IInAppNotificationRepository _notificationRepository;
    private readonly IMyFitnessPalMatchingSettingsService _settingsService;
    private readonly ILogger<MealMatchingService> _logger;

    public MealMatchingService(
        IConnectorFoodEntryRepository foodEntryRepository,
        ICarbIntakeRepository carbIntakeRepository,
        IInAppNotificationService notificationService,
        IInAppNotificationRepository notificationRepository,
        IMyFitnessPalMatchingSettingsService settingsService,
        ILogger<MealMatchingService> logger)
    {
        _foodEntryRepository = foodEntryRepository;
        _carbIntakeRepository = carbIntakeRepository;
        _notificationService = notificationService;
        _notificationRepository = notificationRepository;
        _settingsService = settingsService;
        _logger = logger;
    }

    public async Task ProcessNewFoodEntriesAsync(string userId, IEnumerable<Guid> foodEntryIds, CancellationToken ct = default)
    {
        // The defaults have notifications on and a 30-minute window, neither of which is this
        // tenant's answer when the read failed, so the batch raises no notifications; its entries
        // stay pending and still appear in suggestions. <see cref="SettingsReadFailure"/>.
        MyFitnessPalMatchingSettings settings;
        try
        {
            settings = await _settingsService.GetSettingsAsync(ct);
        }
        catch (Exception ex) when (SettingsReadFailure.Is(ex))
        {
            _logger.LogWarning(
                ex,
                "Could not read MyFitnessPal matching settings; leaving this batch of food entries unprocessed");
            return;
        }

        if (!settings.EnableMatchNotifications)
        {
            _logger.LogDebug("Match notifications disabled, skipping processing");
            return;
        }

        var foodEntries = await _foodEntryRepository.GetByIdsAsync(foodEntryIds, ct);
        var pendingEntries = foodEntries.Where(e => e.Status == ConnectorFoodEntryStatus.Pending).ToList();

        if (pendingEntries.Count == 0)
        {
            return;
        }

        foreach (var entry in pendingEntries)
        {
            // One entry that cannot be processed must not abandon the rest of the batch.
            try
            {
                await ProcessFoodEntryAsync(userId, entry, settings, ct);
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                _logger.LogError(ex, "Failed to process food entry {FoodEntryId} for matching", entry.Id);
            }
        }
    }

    public async Task<DismissMatchOutcome> DismissMatchAsync(Guid foodEntryId, CancellationToken ct = default)
    {
        var outcome = await _foodEntryRepository.DismissAsync(foodEntryId, ct);

        _logger.LogInformation(
            "Dismiss of food entry {FoodEntryId}: {Outcome}",
            foodEntryId,
            outcome);
        return outcome;
    }

    public async Task WithdrawSuggestionAsync(string userId, Guid foodEntryId, CancellationToken ct = default)
    {
        await _notificationService.ArchiveBySourceAsync(
            userId,
            InAppNotificationType.MealMatchingSuggestedMatch,
            foodEntryId.ToString(),
            NotificationArchiveReason.ConditionMet,
            ct);
    }

    public async Task WithdrawSuggestionsAsync(
        string userId, IReadOnlyCollection<Guid> foodEntryIds, CancellationToken ct = default)
    {
        var withdrawn = foodEntryIds.Select(id => id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var type = InAppNotificationType.MealMatchingSuggestedMatch.ToWireString();
        foreach (var suggestion in await _notificationRepository.GetActiveAsync(userId, ct))
        {
            if (suggestion.Type == type && suggestion.SourceId is { } entryId && withdrawn.Contains(entryId))
                await WithdrawSuggestionAsync(userId, Guid.Parse(entryId), ct);
        }
    }

    public async Task<IReadOnlyList<SuggestedMealMatchResult>> GetSuggestionsAsync(
        MyFitnessPalMatchingSettings settings,
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        // Npgsql refuses to write a DateTimeOffset whose offset is not zero to a
        // "timestamp with time zone", and model binding a bare date off the query string produces
        // one carrying the *server's* offset. Converting here changes no instant and keeps every
        // caller — the controller, the Glooko connector — out of that trap.
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();

        // Which entries pair at all is decided by the tenant's own window and tolerances, and
        // every suggestion returned is one the reader can accept into a carb breakdown.
        var timeWindow = TimeSpan.FromMinutes(settings.MatchTimeWindowMinutes);

        // Get pending food entries in the date range
        var pendingEntries = await _foodEntryRepository.GetPendingInTimeRangeAsync(from, to, ct);

        if (pendingEntries.Count == 0)
        {
            return Array.Empty<SuggestedMealMatchResult>();
        }

        // Expand the search window for carb intakes to account for matching window
        var carbIntakes = await GetCarbIntakesInWindowAsync(from - timeWindow, to + timeWindow, ct);

        var results = new List<SuggestedMealMatchResult>();

        foreach (var entry in pendingEntries)
        {
            ct.ThrowIfCancellationRequested();
            var best = carbIntakes
                .Where(carbIntake => IsMatch(entry, carbIntake, settings))
                .Select(carbIntake => (CarbIntake: carbIntake, Score: CalculateMatchScore(entry, carbIntake, settings)))
                .OrderByDescending(match => match.Score)
                .Take(MaxSuggestionsPerEntry);

            results.AddRange(best.Select(match => new SuggestedMealMatchResult(
                FoodEntryId: entry.Id,
                FoodName: entry.FoodName,
                MealName: entry.MealName,
                Carbs: entry.Carbs,
                ConsumedAt: entry.ConsumedAt,
                CarbIntakeId: match.CarbIntake.Id,
                CarbIntakeCarbs: match.CarbIntake.Carbs.ToDecimal(),
                CarbIntakeMills: match.CarbIntake.Mills,
                MatchScore: match.Score
            )));
        }

        // Sort by score descending, then by consumed time
        return results
            .OrderByDescending(r => r.MatchScore)
            .ThenByDescending(r => r.ConsumedAt)
            .ToList();
    }

    private async Task ProcessFoodEntryAsync(
        string userId,
        ConnectorFoodEntry entry,
        MyFitnessPalMatchingSettings settings,
        CancellationToken ct)
    {
        // The notification store does not dedupe on source, and an entry reaches this more than once
        // — re-imported with a corrected consumed time, or restored after a withdrawal — so without
        // this check the same suggestion stacks up until the source's active-notification cap trips
        // and starts throwing.
        var active = await _notificationRepository.FindBySourceAsync(
            userId,
            InAppNotificationType.MealMatchingSuggestedMatch.ToWireString(),
            entry.Id.ToString(),
            ct);

        if (active.Count > 0)
        {
            if (active.Any(suggestion => WasRaisedFor(suggestion, entry)))
            {
                _logger.LogDebug(
                    "Match notification for food entry {FoodEntryId} is already active; not raising another",
                    entry.Id);
                return;
            }

            // It names the carb intake that fitted the old time or carbs, and to accept it would attribute the food there.
            await WithdrawSuggestionAsync(userId, entry.Id, ct);
        }

        var timeWindow = TimeSpan.FromMinutes(settings.MatchTimeWindowMinutes);
        var carbIntakes = await GetCarbIntakesInWindowAsync(
            entry.ConsumedAt - timeWindow,
            entry.ConsumedAt + timeWindow,
            ct);

        var bestMatch = FindBestMatch(entry, carbIntakes, settings);
        if (bestMatch != null)
        {
            await CreateMatchNotificationAsync(userId, entry, bestMatch, ct);
        }
    }

    private static bool WasRaisedFor(InAppNotification suggestion, ConnectorFoodEntry entry) =>
        suggestion.Metadata?.GetValueOrDefault(ConsumedAtMillsKey) is { } mills
        && Convert.ToString(mills, CultureInfo.InvariantCulture)
            == entry.ConsumedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
        && suggestion.Metadata.ContainsKey(NotificationParameters.FoodEntryCarbs) == entry.Carbs.HasValue;

    private async Task<IReadOnlyList<CarbIntake>> GetCarbIntakesInWindowAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct)
    {
        // Newest-first: a window wider than CandidateLimit is truncated by the database, and
        // the pending food entries being matched are the recent ones. Fetching oldest-first
        // would spend the budget on the far end of the range and find nothing.
        var carbIntakes = await _carbIntakeRepository.GetAsync(
            from: from.UtcDateTime,
            to: to.UtcDateTime,
            device: null,
            source: null,
            limit: CandidateLimit,
            offset: 0,
            descending: true,
            ct: ct);

        return carbIntakes.Where(c => !FoodLogCarbs.IsFoodLog(c.SyncIdentifier)).ToList();
    }

    private CarbIntake? FindBestMatch(
        ConnectorFoodEntry entry,
        IReadOnlyList<CarbIntake> carbIntakes,
        MyFitnessPalMatchingSettings settings)
    {
        CarbIntake? bestMatch = null;
        double bestScore = 0;

        foreach (var carbIntake in carbIntakes)
        {
            if (!IsMatch(entry, carbIntake, settings))
            {
                continue;
            }

            var score = CalculateMatchScore(entry, carbIntake, settings);
            if (bestMatch is null || score > bestScore)
            {
                bestScore = score;
                bestMatch = carbIntake;
            }
        }

        return bestMatch;
    }

    /// <summary>How far apart a food entry and a carb intake are; the carbs are null when those of the entry are unknown.</summary>
    private readonly record struct MatchDifferences(double Minutes, double? CarbGrams)
    {
        public static MatchDifferences Between(ConnectorFoodEntry entry, CarbIntake carbIntake) => new(
            Math.Abs((entry.ConsumedAt - CarbIntakeTime(carbIntake)).TotalMinutes),
            entry.Carbs is { } carbs ? Math.Abs((double)carbs - carbIntake.Carbs) : null);
    }

    private static bool IsMatch(ConnectorFoodEntry entry, CarbIntake carbIntake, MyFitnessPalMatchingSettings settings)
    {
        if (!ValueLimits.IsWithin(carbIntake.Carbs, ValueLimits.Grams))
        {
            return false;
        }

        var (minutes, carbDifference) = MatchDifferences.Between(entry, carbIntake);

        if (minutes > settings.MatchTimeWindowMinutes)
        {
            return false;
        }

        // An intake of 0 g is no meal, and only grams that agree can tie a food to it.
        if (carbDifference is not { } carbGrams)
        {
            return carbIntake.Carbs > 0;
        }

        // A percentage of zero grams is undefined, so a 0 g treatment can match on grams alone.
        return carbGrams <= settings.MatchCarbToleranceGrams ||
               (carbIntake.Carbs > 0 && carbGrams / carbIntake.Carbs * 100 <= settings.MatchCarbTolerancePercent);
    }

    private static double CalculateMatchScore(
        ConnectorFoodEntry entry,
        CarbIntake carbIntake,
        MyFitnessPalMatchingSettings settings)
    {
        var (minutes, carbGrams) = MatchDifferences.Between(entry, carbIntake);

        var timeScore = 1 - (minutes / settings.MatchTimeWindowMinutes);
        var carbScore = carbGrams switch
        {
            null => 0,
            0 => 1,
            { } grams when carbIntake.Carbs > 0 => 1 - Math.Min(grams / carbIntake.Carbs, 1),
            _ => 0,
        };

        return (timeScore * 0.6) + (carbScore * 0.4);
    }

    private static DateTimeOffset CarbIntakeTime(CarbIntake carbIntake) =>
        DateTimeOffset.FromUnixTimeMilliseconds(carbIntake.Mills);

    private async Task CreateMatchNotificationAsync(
        string userId,
        ConnectorFoodEntry entry,
        CarbIntake carbIntake,
        CancellationToken ct)
    {
        var actions = new List<NotificationActionDto>
        {
            new() { ActionId = NotificationActionId.Accept.ToWireString(), Label = NotificationLabel.Accept.ToWireString(), Variant = "default" },
            new() { ActionId = NotificationActionId.Review.ToWireString(), Label = NotificationLabel.Review.ToWireString(), Variant = "outline" },
            new() { ActionId = NotificationActionId.Dismiss.ToWireString(), Label = NotificationLabel.Dismiss.ToWireString(), Variant = "outline" },
        };

        var metadata = new Dictionary<string, object>
        {
            ["carbIntakeId"] = carbIntake.Id,
            ["carbIntakeCarbs"] = carbIntake.Carbs,
            [NotificationParameters.CarbIntakeMills] = carbIntake.Mills,
            [NotificationParameters.FoodName] = entry.FoodName ?? entry.MealName,
            [NotificationParameters.MealName] = entry.MealName,
            [ConsumedAtMillsKey] = entry.ConsumedAt.ToUnixTimeMilliseconds(),
        };
        if (entry.Carbs is { } carbs)
            metadata[NotificationParameters.FoodEntryCarbs] = carbs;

        await _notificationService.CreateNotificationAsync(
            userId,
            InAppNotificationType.MealMatchingSuggestedMatch,
            NotificationLabel.MealMatchSuggested.ToWireString(),
            subtitle: NotificationLabel.MealMatchSuggestedSubtitle.ToWireString(),
            sourceId: entry.Id.ToString(),
            actions: actions,
            metadata: metadata,
            cancellationToken: ct);

        _logger.LogInformation(
            "Created meal match notification for food entry {FoodEntryId} and carb intake {CarbIntakeId}",
            entry.Id,
            carbIntake.Id);
    }
}
