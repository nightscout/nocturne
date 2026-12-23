using System.Globalization;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Profiles;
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
    /// <summary>Cap on carb intake records pulled per matching window.</summary>
    private const int CandidateLimit = 1000;

    /// <summary>The suggestion metadata key for the food entry's time, which says whether the entry moved since.</summary>
    private const string ConsumedAtMillsKey = "consumedAtMills";

    private readonly IConnectorFoodEntryRepository _foodEntryRepository;
    private readonly ICarbIntakeRepository _carbIntakeRepository;
    private readonly IInAppNotificationService _notificationService;
    private readonly IInAppNotificationRepository _notificationRepository;
    private readonly IMyFitnessPalMatchingSettingsService _settingsService;
    private readonly TenantClockResolver _tenantClock;
    private readonly TimeProvider _time;
    private readonly ILogger<MealMatchingService> _logger;

    public MealMatchingService(
        IConnectorFoodEntryRepository foodEntryRepository,
        ICarbIntakeRepository carbIntakeRepository,
        IInAppNotificationService notificationService,
        IInAppNotificationRepository notificationRepository,
        IMyFitnessPalMatchingSettingsService settingsService,
        TenantClockResolver tenantClock,
        TimeProvider timeProvider,
        ILogger<MealMatchingService> logger)
    {
        _foodEntryRepository = foodEntryRepository;
        _carbIntakeRepository = carbIntakeRepository;
        _notificationService = notificationService;
        _notificationRepository = notificationRepository;
        _settingsService = settingsService;
        _tenantClock = tenantClock;
        _time = timeProvider;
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
            foreach (var carbIntake in carbIntakes)
            {
                if (!IsMatch(entry, carbIntake, settings))
                {
                    continue;
                }

                results.Add(new SuggestedMealMatchResult(
                    FoodEntryId: entry.Id,
                    FoodName: entry.Food?.Name,
                    MealName: entry.MealName,
                    Carbs: entry.Carbs,
                    ConsumedAt: entry.ConsumedAt,
                    CarbIntakeId: carbIntake.Id,
                    CarbIntakeCarbs: carbIntake.Carbs.ToDecimal(),
                    CarbIntakeMills: carbIntake.Mills,
                    MatchScore: CalculateMatchScore(entry, carbIntake, settings)
                ));
            }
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

        if (active != null)
        {
            if (WasRaisedFor(active, entry.ConsumedAt))
            {
                _logger.LogDebug(
                    "Match notification for food entry {FoodEntryId} is already active; not raising another",
                    entry.Id);
                return;
            }

            // It names the carb intake nearest to the old time, and to accept it would attribute the food there.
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

    private static bool WasRaisedFor(InAppNotification suggestion, DateTimeOffset consumedAt) =>
        suggestion.Metadata?.GetValueOrDefault(ConsumedAtMillsKey) is { } mills
        && Convert.ToString(mills, CultureInfo.InvariantCulture)
            == consumedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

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

        return carbIntakes.ToList();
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
            if (score > bestScore)
            {
                bestScore = score;
                bestMatch = carbIntake;
            }
        }

        return bestMatch;
    }

    private readonly record struct MatchDifferences(double Minutes, double CarbGrams)
    {
        public static MatchDifferences Between(ConnectorFoodEntry entry, CarbIntake carbIntake) => new(
            Math.Abs((entry.ConsumedAt - CarbIntakeTime(carbIntake)).TotalMinutes),
            Math.Abs((double)entry.Carbs - carbIntake.Carbs));
    }

    private static bool IsMatch(ConnectorFoodEntry entry, CarbIntake carbIntake, MyFitnessPalMatchingSettings settings)
    {
        var (minutes, carbGrams) = MatchDifferences.Between(entry, carbIntake);

        if (minutes > settings.MatchTimeWindowMinutes)
        {
            return false;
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
        var carbScore = carbGrams == 0 ? 1
            : carbIntake.Carbs > 0 ? 1 - Math.Min(carbGrams / carbIntake.Carbs, 1)
            : 0;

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
        var foodName = entry.Food?.Name ?? entry.MealName;
        var clock = await _tenantClock.ResolveAsync(ct);
        var timeDisplay = FormatTimeDisplay(CarbIntakeTime(carbIntake), clock.Zone ?? TimeZoneInfo.Utc);

        var title = $"Confirm you ate \"{foodName}\" {timeDisplay}";
        var subtitle = $"{entry.MealName} · {entry.Carbs:0}g carbs · via MyFitnessPal";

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
            ["carbIntakeMills"] = carbIntake.Mills,
            ["foodEntryCarbs"] = entry.Carbs,
            [ConsumedAtMillsKey] = entry.ConsumedAt.ToUnixTimeMilliseconds(),
        };

        await _notificationService.CreateNotificationAsync(
            userId,
            InAppNotificationType.MealMatchingSuggestedMatch,
            title,
            subtitle: subtitle,
            sourceId: entry.Id.ToString(),
            actions: actions,
            metadata: metadata,
            cancellationToken: ct);

        _logger.LogInformation(
            "Created meal match notification for food entry {FoodEntryId} and carb intake {CarbIntakeId}",
            entry.Id,
            carbIntake.Id);
    }

    private string FormatTimeDisplay(DateTimeOffset time, TimeZoneInfo zone)
    {
        var localTime = TimeZoneInfo.ConvertTime(time, zone);
        var today = TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).Date;

        if (localTime.Date == today)
        {
            return string.Create(CultureInfo.InvariantCulture, $"at {localTime:h:mmtt}").ToLowerInvariant();
        }
        else if (localTime.Date == today.AddDays(-1))
        {
            return string.Create(CultureInfo.InvariantCulture, $"yesterday at {localTime:h:mmtt}").ToLowerInvariant();
        }
        else
        {
            return string.Create(CultureInfo.InvariantCulture, $"on {localTime:MMM d} at {localTime:h:mmtt}").ToLowerInvariant();
        }
    }
}
