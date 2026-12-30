using Nocturne.API.Services.Foods;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Stores food entries sourced from connectors (e.g. MyFitnessPal), raises meal match suggestions for
/// them through <see cref="IMealMatchingService"/>, and deletes the entries the source no longer has, withdrawing their suggestions.
/// </summary>
/// <seealso cref="IConnectorFoodEntryService"/>
public class ConnectorFoodEntryService : IConnectorFoodEntryService
{
    private readonly IConnectorFoodEntryRepository _entries;
    private readonly IMealMatchingService _mealMatchingService;
    private readonly TimeProvider _time;
    private readonly ILogger<ConnectorFoodEntryService> _logger;
    private readonly ServedFoodNames? _foodNames;

    public ConnectorFoodEntryService(
        IConnectorFoodEntryRepository entries,
        IMealMatchingService mealMatchingService,
        TimeProvider timeProvider,
        ILogger<ConnectorFoodEntryService> logger,
        ServedFoodNames? foodNames = null
    )
    {
        _entries = entries ?? throw new ArgumentNullException(nameof(entries));
        _mealMatchingService = mealMatchingService ?? throw new ArgumentNullException(nameof(mealMatchingService));
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _foodNames = foodNames;
    }

    public async Task<IReadOnlyList<ConnectorFoodEntry>> ImportAsync(
        string? userId,
        IEnumerable<ConnectorFoodEntryImport> imports,
        CancellationToken cancellationToken = default
    )
    {
        var importList = imports?.ToList() ?? new List<ConnectorFoodEntryImport>();
        if (importList.Count == 0)
        {
            return Array.Empty<ConnectorFoodEntry>();
        }

        Task<ConnectorFoodEntryUpsert> StoreAsync() => _entries.UpsertAsync(importList, cancellationToken);
        var upsert = await (_foodNames?.AnnouncingFoodsAsync(StoreAsync, cancellationToken) ?? StoreAsync());
        if (upsert.Entries.Count == 0)
        {
            return Array.Empty<ConnectorFoodEntry>();
        }

        // Matching raises notifications, which need a subject. The entries and the suggestion list
        // do not, so a tenant with no resolvable owner still gets both.
        if (upsert.EntriesToMatch.Count > 0 && !string.IsNullOrEmpty(userId))
        {
            try
            {
                await _mealMatchingService.ProcessNewFoodEntriesAsync(userId, upsert.EntriesToMatch, cancellationToken);
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                _logger.LogError(ex, "Failed to process food entries for meal matching");
                // The entries are already stored, so a store failure in matching does not fail the import.
            }
        }

        await WithdrawSuggestionsAsync(userId, upsert.Recorrected, cancellationToken);
        await WithdrawSettledSuggestionsAsync(userId, upsert.Entries, cancellationToken);

        return upsert.Entries;
    }

    /// <summary>
    /// Withdraws the suggestions of the entries that no longer wait for a match. A connector that links its own entries
    /// (<see cref="IMealMatchLinker"/>) leaves them standing, and to accept one does nothing.
    /// </summary>
    private async Task WithdrawSettledSuggestionsAsync(
        string? userId, IReadOnlyList<ConnectorFoodEntry> entries, CancellationToken cancellationToken)
    {
        var settled = entries.Where(e => e.Status != ConnectorFoodEntryStatus.Pending).Select(e => e.Id).ToList();
        if (settled.Count == 0 || string.IsNullOrEmpty(userId))
        {
            return;
        }

        try
        {
            await _mealMatchingService.WithdrawSuggestionsAsync(userId, settled, cancellationToken);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogWarning(ex, "Failed to archive the match notifications of food entries that are matched");
        }
    }

    /// <summary>
    /// Withdraws the suggestion of each entry, a separate record that stays live until withdrawn. One exists only
    /// against a subject, so with none there is nothing to withdraw.
    /// </summary>
    private async Task WithdrawSuggestionsAsync(
        string? userId, IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(userId))
        {
            return;
        }

        foreach (var entryId in entryIds)
        {
            try
            {
                await _mealMatchingService.WithdrawSuggestionAsync(userId, entryId, cancellationToken);
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Failed to archive the match notification of food entry {FoodEntryId}",
                    entryId);
            }
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, StoredFoodEntry>> GetStoredEntriesAsync(
        string connectorSource,
        CancellationToken cancellationToken = default
    ) => _entries.GetStoredEntriesAsync(connectorSource, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, string?>> GetLinkedCarbIntakesAsync(
        string connectorSource,
        IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default
    ) => _entries.GetLinkedCarbIntakesAsync(connectorSource, externalEntryIds, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, string?>> GetTakenIdsAsync(
        string connectorSource,
        IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default
    ) => _entries.GetTakenIdsAsync(connectorSource, externalEntryIds, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<ConnectorFoodEntry>> GetByExternalIdsAsync(
        string connectorSource,
        IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default
    ) => _entries.GetBySourceExternalIdsAsync(connectorSource, externalEntryIds, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> FindMissingAsync(
        string connectorSource,
        DateTimeOffset from,
        DateTimeOffset to,
        IEnumerable<string> presentExternalEntryIds,
        CancellationToken cancellationToken = default
    ) => _entries.FindMissingAsync(
        connectorSource, from, to, presentExternalEntryIds.ToHashSet(StringComparer.Ordinal), cancellationToken);

    /// <inheritdoc />
    public async Task<int> MarkMissingAsDeletedAsync(
        string? userId,
        string connectorSource,
        DateTimeOffset from,
        DateTimeOffset to,
        IEnumerable<string> presentExternalEntryIds,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(connectorSource))
        {
            return 0;
        }

        var source = connectorSource.Trim();
        var present = presentExternalEntryIds?.ToHashSet(StringComparer.Ordinal)
                      ?? new HashSet<string>(StringComparer.Ordinal);

        var removed = await _entries.MarkMissingAsDeletedAsync(
            source, from, to, present, _time.GetUtcNow(), cancellationToken);
        if (removed.Count == 0)
        {
            return 0;
        }

        await WithdrawSuggestionsAsync(userId, removed, cancellationToken);

        _logger.LogInformation(
            "Marked {Count} {ConnectorSource} food entries deleted after they disappeared upstream",
            removed.Count,
            source);

        return removed.Count;
    }

    /// <inheritdoc />
    public async Task<int> MarkDeletedAsync(
        string? userId, string connectorSource, IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default)
    {
        var removed = await _entries.MarkDeletedAsync(
            connectorSource, externalEntryIds, _time.GetUtcNow(), cancellationToken);
        await WithdrawSuggestionsAsync(userId, removed, cancellationToken);
        return removed.Count;
    }

    /// <inheritdoc />
    public async Task<int> PurgeSourceAsync(
        string? userId, string connectorSource, bool keepOut, DateTime? since = null, CancellationToken cancellationToken = default)
    {
        var purge = await _entries.PurgeSourceAsync(connectorSource, keepOut, since, cancellationToken);
        if (purge.Pending.Count > 0 && !string.IsNullOrEmpty(userId))
        {
            try
            {
                await _mealMatchingService.WithdrawSuggestionsAsync(userId, purge.Pending, cancellationToken);
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                _logger.LogWarning(ex, "Failed to archive the match notifications of the deleted food entries");
            }
        }

        return purge.Count;
    }
}
