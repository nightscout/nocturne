using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Glucose;

/// <summary>
/// Repository interface for <see cref="CompressionLowSuggestion"/> persistence operations.
/// </summary>
/// <seealso cref="CompressionLowSuggestion"/>
/// <seealso cref="ICompressionLowService"/>
/// <seealso cref="ICompressionLowDetectionService"/>
public interface ICompressionLowRepository
{
    /// <summary>
    /// Get <see cref="CompressionLowSuggestion"/> records with optional filtering.
    /// </summary>
    Task<IEnumerable<CompressionLowSuggestion>> GetSuggestionsAsync(
        CompressionLowStatus? status = null,
        DateOnly? nightOf = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a single <see cref="CompressionLowSuggestion"/> by ID.
    /// </summary>
    /// <returns>The suggestion if found; <c>null</c> otherwise.</returns>
    Task<CompressionLowSuggestion?> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Persist a new <see cref="CompressionLowSuggestion"/>.
    /// </summary>
    /// <returns>The created suggestion with assigned ID.</returns>
    Task<CompressionLowSuggestion> CreateAsync(
        CompressionLowSuggestion suggestion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Persist several new <see cref="CompressionLowSuggestion"/> records in one save.
    /// </summary>
    /// <param name="suggestions">Suggestions to create.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task CreateManyAsync(
        IReadOnlyCollection<CompressionLowSuggestion> suggestions,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the status, review time and span of a reviewed <see cref="CompressionLowSuggestion"/>, in one
    /// statement conditioned on the stored one still being pending, so of two reviews at once one is stored.
    /// </summary>
    /// <returns><c>false</c> when there is no such suggestion or it is no longer pending.</returns>
    Task<bool> TryReviewAsync(
        CompressionLowSuggestion suggestion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the status, review time and span of an accepted <see cref="CompressionLowSuggestion"/> that names no
    /// span yet, for the caller whose review <see cref="TryReviewAsync"/> stored: the span it made since, or the
    /// suggestion back as pending when it could make none.
    /// </summary>
    /// <returns><c>false</c> when there is no such suggestion any more.</returns>
    Task<bool> CompleteAcceptanceAsync(
        CompressionLowSuggestion suggestion,
        CancellationToken cancellationToken = default);

    /// <summary>Stores where a <see cref="CompressionLowSuggestion"/> came from.</summary>
    Task SetDataSourceAsync(Guid id, string dataSource, CancellationToken cancellationToken = default);

    /// <summary>
    /// Count pending suggestions for a specific night.
    /// </summary>
    Task<int> CountPendingForNightAsync(
        DateOnly nightOf,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if non-deleted suggestions already exist for a night.
    /// Only considers Pending and Accepted suggestions, allowing re-detection
    /// after all suggestions for a night have been dismissed or deleted.
    /// </summary>
    Task<bool> ActiveSuggestionsExistForNightAsync(
        DateOnly nightOf,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if a suggestion of any status exists for a night, dismissed ones included.
    /// </summary>
    Task<bool> AnySuggestionExistsForNightAsync(
        DateOnly nightOf,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete a <see cref="CompressionLowSuggestion"/> by ID.
    /// </summary>
    /// <returns><c>true</c> if deleted; <c>false</c> if not found.</returns>
    Task<bool> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default);
}
