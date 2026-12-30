using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Connectors;

/// <seealso cref="Treatments.IMealMatchingService"/>
/// <seealso cref="IConnectorFoodEntryRepository"/>
public interface IConnectorFoodEntryService
{
    /// <summary>
    /// Import connector food entries, deduplicating foods and entries as needed. An entry that only a
    /// re-correction moved (<see cref="ConnectorFoodEntryUpsert.Recorrected"/>) raises no match suggestion, and
    /// loses the one raised for its old time.
    /// </summary>
    /// <param name="userId">
    /// Subject the match suggestions are raised for. Null when the caller has no subject to
    /// attribute them to; the entries still import, without suggestions.
    /// </param>
    /// <param name="imports">The food entry imports to process</param>
    /// <param name="cancellationToken">Stops the import.</param>
    Task<IReadOnlyList<ConnectorFoodEntry>> ImportAsync(
        string? userId,
        IEnumerable<ConnectorFoodEntryImport> imports,
        CancellationToken cancellationToken = default
    );

    /// <inheritdoc cref="IConnectorFoodEntryRepository.GetStoredEntriesAsync"/>
    Task<IReadOnlyDictionary<string, StoredFoodEntry>> GetStoredEntriesAsync(
        string connectorSource,
        CancellationToken cancellationToken = default
    );

    /// <inheritdoc cref="IConnectorFoodEntryRepository.GetLinkedCarbIntakesAsync"/>
    Task<IReadOnlyDictionary<string, string?>> GetLinkedCarbIntakesAsync(
        string connectorSource,
        IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default
    );

    /// <inheritdoc cref="IConnectorFoodEntryRepository.GetTakenIdsAsync"/>
    Task<IReadOnlyDictionary<string, string?>> GetTakenIdsAsync(
        string connectorSource,
        IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default
    );

    /// <inheritdoc cref="IConnectorFoodEntryRepository.GetBySourceExternalIdsAsync"/>
    Task<IReadOnlyList<ConnectorFoodEntry>> GetByExternalIdsAsync(
        string connectorSource,
        IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default
    );

    /// <inheritdoc cref="IConnectorFoodEntryRepository.FindMissingAsync"/>
    Task<IReadOnlyList<string>> FindMissingAsync(
        string connectorSource,
        DateTimeOffset from,
        DateTimeOffset to,
        IEnumerable<string> presentExternalEntryIds,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Marks still-pending entries in a window <see cref="ConnectorFoodEntryStatus.Deleted"/> when the
    /// connector no longer reports them, withdrawing their match suggestions.
    /// </summary>
    /// <remarks>
    /// Deleting an entry is how a user corrects a mis-logged meal, and imports are an upsert, so
    /// without this the carbs and the suggestion outlive the entry. The caller must have read its
    /// source exhaustively: absence from a partial read is not evidence of a deletion, and passing an
    /// incomplete list withdraws every entry it omitted.
    /// </remarks>
    /// <param name="userId">
    /// Subject whose match suggestions are withdrawn alongside. Null when the caller has no subject;
    /// the entries are still retired.
    /// </param>
    /// <param name="connectorSource">Only entries from this connector are considered</param>
    /// <param name="from">Start of the window to reconcile, inclusive</param>
    /// <param name="to">End of the window to reconcile, inclusive</param>
    /// <param name="presentExternalEntryIds">Every external entry id the source still reports</param>
    /// <param name="cancellationToken">Stops the write.</param>
    /// <returns>The number of entries marked deleted</returns>
    Task<int> MarkMissingAsDeletedAsync(
        string? userId,
        string connectorSource,
        DateTimeOffset from,
        DateTimeOffset to,
        IEnumerable<string> presentExternalEntryIds,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// As <see cref="MarkMissingAsDeletedAsync"/>, for the entries the connector says were deleted
    /// (<see cref="IConnectorFoodEntryRepository.MarkDeletedAsync"/>). One linked to carbs that are still there stays.
    /// </summary>
    /// <returns>The number of entries marked deleted</returns>
    Task<int> MarkDeletedAsync(
        string? userId,
        string connectorSource,
        IReadOnlyCollection<string> externalEntryIds,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Erases the entries of <paramref name="connectorSource"/>, or those consumed from <paramref name="since"/> on,
    /// (<see cref="IConnectorFoodEntryRepository.PurgeSourceAsync"/>) and withdraws the match suggestions
    /// <paramref name="userId"/> has for them.
    /// </summary>
    /// <returns>How many entries were erased.</returns>
    Task<int> PurgeSourceAsync(
        string? userId, string connectorSource, bool keepOut, DateTime? since = null, CancellationToken cancellationToken = default);
}
